using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Interpretation;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	private (Constant? Value, Diagnostic? Error) Run(IResolvedExpressionNode node)
	{
		var location = node.Syntax.SourceLocation;
		if (!MustRun(node))
			return (Settle(Evaluate(node), location), null);
		
		var (value, error, _) = Interpret(node);
		return error is not null && FindConstantError(node) is not null
			? (null, null)
			: (Settle(value, location), error);
	}
	
	private Outcome Interpret(IResolvedExpressionNode node) => Start(interpreter => interpreter.EvaluateExpression(node,
		new(scope.Types ?? new Dictionary<TypeParameterSymbol, TypeSymbol>(), scope.Items, scope.Siblings)
		{
			MayBeOpen = true
		}, scope.Bindings, Wraps));
	
	private T Start<T>(Func<Interpreter, T> evaluate)
	{
		var asker = running;
		running = new(this, typePool, Report, asker);
		try
		{
			return evaluate(running);
		}
		finally
		{
			running = asker;
		}
	}
	
	private bool MustRun(IResolvedExpressionNode node) => node switch
	{
		ResolvedFunctionCallExpressionNode n => !TypePool.FoldsAsConstant(n.Function.Symbol),
		ResolvedMatchExpressionNode or ResolvedQuestionExpressionNode or ResolvedNewExpressionNode => true,
		ResolvedConstructorCallExpressionNode n => !n.Arguments.IsEmpty || !n.Function.Symbol.IsDefaultConstructor,
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpAt } => true,
		ResolvedIsExpressionNode { Pattern.HasBindings: true } => true,
		ResolvedChainedExpressionNode n when n.Links.Any(static link => link.Function is not null) => true,
		ResolvedOwnExpressionNode n => MustRun(n.Value),
		_ => GetOperands(node).Any(MustRun)
	};
	
	internal FunctionConstant ReferenceFunction(FunctionInfo function, TypeSymbol type)
	{
		_functionValues.Add(function.Symbol);
		return new FunctionConstant(function, type);
	}
	
	private Constant? Settle(Constant? value, SourceLocation location)
	{
		if (value is null)
			return null;
		
		if (CountStoredBytes(value) <= MaxBytes)
			return HoldsReference(value) ? null : value;
		
		ReportOnce(new Diagnostic(DiagnosticSeverity.Error, location, TooLarge));
		return InvalidConstant.Instance;
	}
	
	private BigInteger CountStoredBytes(Constant value) => value switch
	{
		RecordConstant record => CountStoredBytes(record.Fields),
		EnumConstant enumValue => CountStoredBytes(enumValue.Payload),
		ArrayConstant array => array.Parts.Aggregate(BigInteger.Zero,
			(total, part) => total + part.Count * CountStoredBytes(part.Value)),
		UnionConstant union => union.Bytes.Length,
		IntegerConstant or FloatConstant when value.Type is not UntypedType => Arithmetic.CountBits(value.Type) / 8,
		_ => BigInteger.One
	};
	
	private BigInteger CountStoredBytes(ImmutableArray<Constant> values) =>
		values.Aggregate(BigInteger.Zero, (total, value) => total + CountStoredBytes(value));
	
	private static bool HoldsReference(Constant value) => value switch
	{
		ReferenceConstant reference => !reference.IsStatic,
		RecordConstant record => record.Fields.Any(HoldsReference),
		ArrayConstant array => array.Parts.Any(static part => HoldsReference(part.Value)),
		EnumConstant enumValue => enumValue.Payload.Any(HoldsReference),
		_ => false
	};
	
	private void ReportOnce(Diagnostic diagnostic)
	{
		if (_reportedFaults.Add((diagnostic.SourceLocation, diagnostic.Message)))
			diagnostics.Add(diagnostic);
	}
	
	private StaticFault Report(EvaluationFault fault, FunctionInfo function, SourceLocation callSite)
	{
		var name = fault.Function ?? function.Symbol.Name;
		var message = fault.Kind switch
		{
			FaultKind.Steps => $"Evaluating '{function.Symbol.Name}' takes too many steps",
			FaultKind.Depth => $"Evaluating '{function.Symbol.Name}' recurses too deeply",
			FaultKind.Unsupported => $"Cannot evaluate '{name}' at compile time",
			_ when fault.Message.Length == 0 => $"Panic in '{name}'",
			_ => $"Panic in '{name}': {fault.Message}"
		};
		
		var hints = fault.Detail is { } detail
			? [detail]
			: fault.Kind is FaultKind.Steps or FaultKind.Depth || fault.Location == SourceLocation.None
				? ImmutableArray<string>.Empty
				: [DescribeFaultLocation(fault.Location, callSite)];
		
		if (!fault.IsChecked && !Wraps)
			ReportOnce(new Diagnostic(DiagnosticSeverity.Error, callSite, message) { Hints = hints });
		
		var (reason, location) = fault.Message.Length == 0 ? (message, callSite) : (fault.Message, fault.Location);
		return new(reason, location) { IsReported = true };
	}
	
	public static string DescribeFault(StaticFault fault, SourceLocation callSite) =>
		$"{DescribeFaultLocation(fault.Location, callSite)}: {fault.Message}";
	
	private static string DescribeFaultLocation(SourceLocation location, SourceLocation callSite)
	{
		var (line, _) = location.GetLineColumn();
		return location.Source == callSite.Source ? $"On line {line}" : $"In '{location.Source.Name}' on line {line}";
	}
}