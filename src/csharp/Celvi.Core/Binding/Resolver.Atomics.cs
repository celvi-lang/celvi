using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(AtomicExpressionNode node)
	{
		if (node.Place is not { } placeSyntax)
			return node.Ordering == AtomicOrdering.Relaxed
				? Error(node, "Cannot use 'relaxed' on fences", null, node.OrderingLocation!.Value)
				: new ResolvedAtomicExpressionNode(AtomicAccess.Fence, node.Ordering, null, null, null, null,
					NativeSymbols.Void, node);
		
		var outerTarget = placeTarget;
		placeTarget = placeSyntax;
		var visited = VisitNode(placeSyntax, null);
		placeTarget = outerTarget;
		var place = AsPlace(visited.Type is UntypedType ? MaterializeAsDefault(visited) : visited);
		if (IsInvalid(place))
			return RejectAtomic(node, new ResolvedInvalidExpressionNode(node));
		
		var type = place.Type;
		if (!_typePool.IsAtomic(type))
			return RejectAtomic(node, Error(node, $"Cannot access '{type.Name}' values atomically", null, placeSyntax));
		
		var pointer = FindAtomicPointer(place, placeSyntax);
		if (pointer is ResolvedUnaryOpExpressionNode { Operand: var operand } &&
		    KeptAddresses.FindRoot(operand) is ResolvedTemporaryExpressionNode { Value: var copied })
			return RejectAtomic(node, Error(node,
				$"Cannot access {(Rules.IsConstantPlace(copied) ? "constants" : "unstored values")} atomically",
				null, placeSyntax));
		
		var access = node.Op?.Type switch
		{
			null => AtomicAccess.Load,
			TokenType.OpEqual => AtomicAccess.Store,
			TokenType.OpEqualEqual => AtomicAccess.CompareSwap,
			_ => AtomicAccess.Modify
		};
		
		if (FindOrderingError(access, node.Ordering) is { } orderingError)
			return RejectAtomic(node, Error(node, orderingError, null, node.OrderingLocation!.Value));
		
		switch (access)
		{
			case AtomicAccess.Load:
				return new ResolvedAtomicExpressionNode(access, node.Ordering, pointer, null, null, null, type, node);
			
			case AtomicAccess.Store:
				var stored = VisitNode(node.Value!, type);
				return new ResolvedAtomicExpressionNode(access, node.Ordering, pointer, null, null, stored, type, node);
			
			case AtomicAccess.CompareSwap:
				var expected = VisitNode(node.Expected!, type);
				var desired = VisitNode(node.Value!, type);
				return new ResolvedAtomicExpressionNode(access, node.Ordering, pointer, null, expected, desired,
					NativeSymbols.Bool, node);
		}
		
		var op = node.Op!.Value;
		if (FindAtomicOperation(op.Type) is not { } operation)
			return RejectAtomic(node, Error(node, $"Cannot use '{op.Text}' atomically", null, op.SourceLocation));
		
		var owner = type is TypeParameterSymbol ? FindGenericCaller(CurrentResolutionContext) : null;
		var amountType = owner is null ? _typePool.FindAtomicAmountType(operation, type) : type;
		if (amountType is null)
			return RejectAtomic(node, Error(node, $"Cannot use '{op.Text}' atomically on '{type.Name}'", null,
				op.SourceLocation));
		
		if (owner is not null)
			Note(new AtomicRequest(owner,
				new((TypeParameterSymbol)type, operation, op.Text, op.SourceLocation)));
		
		var amount = VisitNode(node.Value!, amountType);
		return new ResolvedAtomicExpressionNode(access, node.Ordering, pointer, operation, null, amount, type, node);
	}
	
	private IResolvedExpressionNode FindAtomicPointer(IResolvedExpressionNode place, IExpressionNode syntax) =>
		place is ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar, Operand: { Type: PointerType } target }
			? target
			: TakeAddress(place, syntax);
	
	private ResolvedInvalidExpressionNode RejectAtomic(AtomicExpressionNode node, ResolvedInvalidExpressionNode error)
	{
		if (node.Expected is { } expected)
			VisitNode(expected, null);
		
		if (node.Value is { } value)
			VisitNode(value, null);
		
		return error;
	}
	
	private static string? FindOrderingError(AtomicAccess access, AtomicOrdering ordering) => (access, ordering) switch
	{
		(AtomicAccess.Load, AtomicOrdering.Release or AtomicOrdering.AcquireRelease) =>
			$"Cannot use '{DescribeOrdering(ordering)}' on atomic loads",
		_ => null
	};
	
	private static string DescribeOrdering(AtomicOrdering ordering) => ordering switch
	{
		AtomicOrdering.Relaxed => TokenType.KeywordRelaxed.Representation,
		AtomicOrdering.Acquire => TokenType.KeywordAcquire.Representation,
		AtomicOrdering.Release => TokenType.KeywordRelease.Representation,
		_ => $"{TokenType.KeywordAcquire.Representation} {TokenType.KeywordRelease.Representation}"
	};
	
	private static BinaryOperation? FindAtomicOperation(TokenType op) => op switch
	{
		TokenType.OpPlusEqual => BinaryOperation.Addition,
		TokenType.OpMinusEqual => BinaryOperation.Subtraction,
		TokenType.OpPlusPercentEqual => BinaryOperation.WrappingAddition,
		TokenType.OpMinusPercentEqual => BinaryOperation.WrappingSubtraction,
		TokenType.OpAmpersandEqual => BinaryOperation.BitwiseAnd,
		TokenType.OpBarEqual => BinaryOperation.BitwiseOr,
		TokenType.OpHatEqual => BinaryOperation.BitwiseXor,
		_ => null
	};
	
	public void ReportAtomicInstances()
	{
		bool changed;
		do
		{
			changed = false;
			foreach (var use in _genericUses)
			{
				foreach (var requirement in _typePool.GetAtomicRequirements(use.Callee).ToList())
				{
					if (FindCallerParameter(use, requirement) is { } parameter)
						changed |= _typePool.AddAtomicRequirement(use.Caller!,
							requirement with { Parameter = parameter });
				}
			}
		} while (changed);
		
		var reported = new HashSet<SourceLocation>();
		foreach (var use in _genericUses)
		{
			foreach (var requirement in _typePool.GetAtomicRequirements(use.Callee))
			{
				if (FindArgument(use, requirement) is not { } argument || argument is InvalidType ||
				    FindCallerParameter(use, requirement) is not null ||
				    _typePool.FindAtomicAmountType(requirement.Operation, argument) == argument ||
				    !reported.Add(use.Location))
					continue;
				
				using var frame = Own(use.ErrorOwner);
				Diagnostics.Add(new(DiagnosticSeverity.Error, use.Location,
					$"Cannot use '{requirement.Operator}' atomically on '{argument.Name}'")
				{
					Hints = [DescribeUse(use.Location, requirement.Location)]
				});
			}
		}
	}
	
	private static TypeSymbol? FindArgument(GenericUse use, AtomicRequirement requirement)
	{
		var index = use.Callee.TypeParameters.IndexOf(requirement.Parameter);
		return index >= 0 && index < use.TypeArguments.Length ? use.TypeArguments[index] : null;
	}
	
	private static TypeParameterSymbol? FindCallerParameter(GenericUse use, AtomicRequirement requirement) =>
		FindArgument(use, requirement) is TypeParameterSymbol parameter &&
		use.Caller?.TypeParameters.Contains(parameter) == true
			? parameter
			: null;
	
	private static string DescribeUse(SourceLocation call, SourceLocation use) => use.Source == call.Source
		? $"Used on line {use.GetLineColumn().Line}"
		: $"Used in '{Path.GetFileName(use.Source.FilePath)}' on line {use.GetLineColumn().Line}";
}