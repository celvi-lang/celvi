using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Instantiation;
using Celvi.Core.Interpretation;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	public const int MaxBytes = 16 << 20;
	public const string TooLarge = "Constant exceeds 16 MiB";
	
	private readonly HashSet<(SourceLocation, string)> _reportedFaults = [];
	private readonly HashSet<FunctionSymbol> _foldingFunctions = [];
	private readonly HashSet<FunctionSymbol> _functionValues = [];
	
	private Interpreter Interpreter => field ??= new(this, typePool, getGlobalValue, Report);
	
	public Func<FunctionSymbol, ConstantBody?>? ResolveBody { get; set; }
	public Action<Diagnostic>? ReportFault { get; init; }
	
	public IReadOnlySet<FunctionSymbol> FunctionValues => _functionValues;
	
	internal FunctionConstant ReferenceFunction(FunctionInfo function, TypeSymbol type)
	{
		_functionValues.Add(function.Symbol);
		return new FunctionConstant(function, type);
	}
	
	public Constant? EvaluateRequired(IResolvedExpressionNode node)
	{
		var (value, error) = Run(node);
		if (error is null)
			return value;
		
		ReportOnce(error);
		return InvalidConstant.Instance;
	}
	
	private (Constant? Value, Diagnostic? Error) Run(IResolvedExpressionNode node)
	{
		var location = node.Syntax.SourceLocation;
		if (!MustRun(node))
			return (Settle(Evaluate(node), location), null);
		
		var scope = new CopyScope(substitution ?? new Dictionary<TypeParameterSymbol, TypeSymbol>(), activeItems,
			siblings) { MayBeOpen = true };
		
		var (value, error) = Interpreter.EvaluateExpression(node, scope, bindings);
		return error is not null && FindConstantError(node) is not null
			? (null, null)
			: (Settle(value, location), error);
	}
	
	private bool MustRun(IResolvedExpressionNode node) => node switch
	{
		ResolvedFunctionCallExpressionNode n => !TypePool.FoldsAsConstant(n.Function.Symbol),
		ResolvedMatchExpressionNode or ResolvedQuestionExpressionNode or ResolvedNewExpressionNode => true,
		ResolvedConstructorCallExpressionNode n => !n.Arguments.IsEmpty || !typePool.IsDefaultConstructor(n.Function),
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpAt } => true,
		ResolvedIsExpressionNode { Pattern.HasBindings: true } => true,
		ResolvedChainedExpressionNode n when n.Links.Any(static link => link.Function is not null) => true,
		ResolvedOwnExpressionNode n => MustRun(n.Value),
		_ => GetOperands(node).Any(MustRun)
	};
	
	public Constant? FoldFunction(FunctionSymbol function)
	{
		if (typePool.TryGetFoldedFunction(function, out var folded))
		{
			typePool.Reads?.Recall((AnswerKind.FoldedFunction, function));
			return folded;
		}
		
		if (!_foldingFunctions.Add(function))
			return null;
		
		try
		{
			var value = typePool.Track((AnswerKind.FoldedFunction, function), () =>
				ResolveBody?.Invoke(function) is { } body
					? Settle(Interpreter.EvaluateFunction(body.Node.FunctionInfo, function.Definition),
						function.Definition)
					: null);
			
			typePool.RegisterFoldedFunction(function, value);
			return value;
		}
		finally
		{
			_foldingFunctions.Remove(function);
		}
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
		IntegerConstant or FloatConstant when value.Type is not UntypedType => CountBits(value.Type) / 8,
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
			ReportFault?.Invoke(diagnostic);
	}
	
	private void Report(EvaluationFault fault, FunctionInfo function, SourceLocation callSite)
	{
		if (fault.IsChecked)
			return;
		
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
		
		ReportOnce(new Diagnostic(DiagnosticSeverity.Error, callSite, message) { Hints = hints });
	}
	
	private static string DescribeFaultLocation(SourceLocation location, SourceLocation callSite)
	{
		var (line, _) = location.GetLineColumn();
		return location.Source == callSite.Source ? $"On line {line}" : $"In '{location.Source.Name}' on line {line}";
	}
	
	public void Isolate(Action evaluate) => Isolate(() =>
	{
		evaluate();
		return true;
	});
	
	public T Isolate<T>(Func<T> evaluate)
	{
		var outer = (substitution, stopsEarly, wrapsChecked, bindings, patternBindings, activeItems, pairedLoops);
		(substitution, stopsEarly, wrapsChecked) = (null, false, false);
		(bindings, patternBindings, activeItems, pairedLoops) = ([], [], [], []);
		try
		{
			return evaluate();
		}
		finally
		{
			(substitution, stopsEarly, wrapsChecked, bindings, patternBindings, activeItems, pairedLoops) = outer;
		}
	}
}