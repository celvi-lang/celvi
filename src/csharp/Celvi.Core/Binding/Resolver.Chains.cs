using System.Collections.Immutable;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(ChainedExpressionNode node) => ResolveChainLinks(node, node.Ops,
		node.OperandLocations, VisitChainOperands(node.Operands, new IResolvedExpressionNode?[node.Operands.Length]));
	
	private List<IResolvedExpressionNode> VisitChainOperands(ImmutableArray<IExpressionNode> operands,
		IResolvedExpressionNode?[] visited)
	{
		// We push null to allow sub-expressions to resolve naturally; then, we attempt to implicit cast to actual type
		for (var i = 0; i < operands.Length; i++)
			visited[i] ??= IsCaseNameSyntax(operands[i]) ? null : AsPlace(VisitNode(operands[i], null));
		
		var peers = visited.OfType<IResolvedExpressionNode>().Select(static operand => operand.Type).ToList();
		return
		[
			..operands.Select((operand, i) =>
				visited[i] ?? VisitCaseName(operand, peers) ?? AsPlace(VisitNode(operand, null)))
		];
	}
	
	private IResolvedExpressionNode ResolveChainLinks(IExpressionNode node, ImmutableArray<Token> ops,
		ImmutableArray<SourceLocation> operandLocations, List<IResolvedExpressionNode> operands)
	{
		if (AnyInvalid([..operands]))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var comparisons = new List<Comparison>(ops.Length);
		for (var i = 0; i < ops.Length; i++)
		{
			var op = ops[i];
			var args = new[] { operands[i], operands[i + 1] };
			var (source, range) = operandLocations[i];
			var location = new SourceLocation(source, range.Join(operandLocations[i + 1].Range));
			if (IsMixedSignComparison(op.Type, args[0].Type, args[1].Type))
			{
				comparisons.Add(new(new NativeImpl(op.Type, NativeSymbols.Bool, args[0].Type, args[1].Type),
					[Fit.Same, Fit.Same]));
				
				continue;
			}
			
			var (declared, visible) = FindOperators(op, args[0], args[1]);
			if (declared.Count > 0 && visible.Length == 0)
				return Error(node, ReportHiddenMember(op.SourceLocation, op.Text, declared));
			
			var resolutionSet = ResolveCallable(visible, args);
			if (!resolutionSet.HasResult)
				resolutionSet = ResolveBuiltInLink(op, args);
			
			if (resolutionSet.IsAmbiguous)
				return Error(node, DescribeAmbiguousOperation(op, args[0], args[1]), location);
			
			if (!resolutionSet.HasResult)
				return Error(node,
					DiagnosticReporter.ReportBinaryOpMismatch(_operatorRegistry, args[0], op, args[1], location));
			
			var resolution = resolutionSet[0];
			if (resolution.Callable.ReturnType != NativeSymbols.Bool)
				return Error(node,
					$"Cannot chain '{op.Text}' results of type '{resolution.Callable.ReturnType.Name}'", location);
			
			var comparison = new Comparison(resolution.Callable, resolution.Arguments);
			for (var j = 0; j < 2; j++)
			{
				if (comparison.Function is not null)
					RecordAddressUse(args[j], comparison.Callable.ParameterTypes[j]);
				
				operands[i + j] = SettleOperand(args[j], comparison, j);
			}
			
			if (FindSharedMove(operands, i, comparison) is { } shared)
				return Error(node, "Cannot move operands shared by two comparisons", shared.Syntax.SourceLocation);
			
			if (comparison.Function is { } used)
				TrackFunctionUse(used, node);
			
			comparisons.Add(comparison);
		}
		
		return LinkComparisons(node, comparisons, operands);
	}
	
	private ResolvedChainedExpressionNode LinkComparisons(IExpressionNode node, List<Comparison> comparisons,
		List<IResolvedExpressionNode> operands)
	{
		ImmutableArray<ResolvedHeldExpressionNode> held =
		[
			..operands.Select((operand, i) => new ResolvedHeldExpressionNode(operand)
			{
				IsLent = i > 0 && comparisons[i - 1].Lends(1) || i < comparisons.Count && comparisons[i].Lends(0)
			})
		];
		
		var links = ImmutableArray.CreateBuilder<IResolvedExpressionNode>(comparisons.Count);
		ResolvedHeldExpressionNode? shared = null;
		for (var i = 0; i < comparisons.Count; i++)
		{
			var comparison = comparisons[i];
			var left = shared ?? Convert(held[i], comparison.Callable.ParameterTypes[0], comparison.Fits[0]);
			var right = Convert(held[i + 1], comparison.Callable.ParameterTypes[1], comparison.Fits[1]);
			shared = i + 1 < comparisons.Count && SharesConversion(comparison, comparisons[i + 1])
				? new ResolvedHeldExpressionNode(right)
				: null;
			
			links.Add(comparison.Function is { } function
				? new ResolvedFunctionCallExpressionNode(function, [left, shared ?? right], node)
				: new ResolvedBinaryOpExpressionNode(left, shared ?? right, (OperationImpl)comparison.Callable, node));
		}
		
		return new ResolvedChainedExpressionNode(NativeSymbols.Bool, held, links.MoveToImmutable(), node);
	}
	
	private bool SharesConversion(Comparison comparison, Comparison next) =>
		(comparison.Fits[1], next.Fits[0]) is ({ Route: not Route.Direct } fit, var other) &&
		fit.Route == other.Route && IsSameConversion(fit.Conversion, other.Conversion) &&
		comparison.Callable.ParameterTypes[1] is var type && type == next.Callable.ParameterTypes[0] &&
		(_typePool.IsCopy(type) || comparison.PassesByPointer(1) && next.PassesByPointer(0));
	
	private ResolutionSet ResolveBuiltInLink(Token op, IResolvedExpressionNode[] args) =>
		ResolveCallable(_operatorRegistry.GetBinaryCandidates(op.Type), args, NativeSymbols.Bool);
	
	private IResolvedExpressionNode SettleOperand(IResolvedExpressionNode operand, Comparison comparison, int index)
	{
		if (comparison.Lends(index))
			return MakeWritable(operand);
		
		if (operand.Type is not UntypedType)
			return operand;
		
		var target = comparison.Callable.ParameterTypes[index];
		var fit = comparison.Fits[index];
		if (fit.Route == Route.Arms)
		{
			comparison.Fits[index] = Fit.Same;
			return Convert(operand, target, fit);
		}
		
		var settled = MaterializeExpression(operand, fit.Settled ?? target);
		return settled.Type is UntypedType ? MaterializeAsDefault(settled) : settled;
	}
	
	private IResolvedExpressionNode? FindSharedMove(List<IResolvedExpressionNode> operands, int link,
		Comparison comparison)
	{
		for (var j = 0; j < 2; j++)
		{
			var index = link + j;
			var moves = comparison.Function?.Signature.GetMode(j) == ParameterMode.Value ||
			            comparison.GetConversionMode(j) == ParameterMode.Value;
			
			if (index > 0 && index < operands.Count - 1 && moves && !_typePool.IsCopy(operands[index].Type))
				return operands[index];
		}
		
		return null;
	}
	
	private sealed record Comparison(ICallable Callable, Fit[] Fits)
	{
		public FunctionInfo? Function => (Callable as FunctionCallable)?.Info;
		
		public ParameterMode? GetConversionMode(int index) =>
			(Fits[index].Conversion as FunctionConversion)?.Function.Signature.GetMode(0);
		
		public bool Lends(int index) => GetConversionMode(index) == ParameterMode.Mut;
		
		public bool PassesByPointer(int index) =>
			Function is { } function && TypePool.PassesByPointer(function.DeclaredSignature.GetMode(index));
	}
}