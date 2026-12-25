using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Interpretation;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
(
	TypePool typePool,
	uint pointerBitSize,
	Func<GlobalSymbol, GlobalInfo?> findGlobal
)
{
	public const int MaxBytes = 16 << 20;
	public const string TooLarge = "Constant exceeds 16 MiB";
	
	private readonly ConstantArithmetic _wrappingArithmetic = new(typePool, pointerBitSize, true);
	private readonly Dictionary<IResolvedExpressionNode, Constant?> _cache = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<(SourceLocation, string)> _reportedFaults = [];
	private readonly HashSet<FunctionSymbol> _foldingFunctions = [];
	private readonly HashSet<FunctionSymbol> _functionValues = [];
	
	private FoldingScope scope = FoldingScope.Empty;
	
	public ConstantArithmetic Arithmetic { get; } = new(typePool, pointerBitSize);
	
	internal bool Wraps => scope.Wraps;
	internal ConstantArithmetic ActiveArithmetic => Wraps ? _wrappingArithmetic : Arithmetic;
	
	private Interpreter Interpreter => field ??= new(this, typePool, findGlobal, Report);
	
	public Func<FunctionSymbol, ConstantBody?>? ResolveBody { get; set; }
	public Action<Diagnostic>? ReportFault { get; init; }
	
	public IReadOnlySet<FunctionSymbol> FunctionValues => _functionValues;
	
	public Constant? Evaluate(IResolvedExpressionNode node)
	{
		var outer = scope;
		try
		{
			return Fold(node);
		}
		finally
		{
			scope = outer;
		}
	}
	
	public Constant? EvaluateWithoutDrops(IResolvedExpressionNode node) =>
		Evaluate(node) is { } value && !BuildsDroppedValue(node) ? value : null;
	
	private bool BuildsDroppedValue(IResolvedExpressionNode node) =>
		node is ResolvedRecordExpressionNode or ResolvedArrayExpressionNode or ResolvedEnumCaseExpressionNode
			or ResolvedConstructorCallExpressionNode &&
		typePool.NeedsDrop(node.Type) || GetOperands(node).Any(BuildsDroppedValue) ||
		node is ResolvedMatchExpressionNode match && match.Arms.Any(arm => BuildsDroppedValue(arm.Value));
	
	public Constant? EvaluateRequired(IResolvedExpressionNode node)
	{
		var (value, error) = Run(node);
		if (error is null)
			return value;
		
		ReportOnce(error);
		return InvalidConstant.Instance;
	}
	
	public Constant? EvaluateInstance(IResolvedExpressionNode node,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) =>
		Within(scope with { Types = map }, () => Run(node).Value);
	
	public StaticFault? FindInstanceFault(IResolvedExpressionNode node,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) => FindFault(node, map) is { } fault
		? fault with { Wrapped = EvaluateWrapped(node, map) }
		: null;
	
	internal StaticFault? FindFault(IResolvedExpressionNode node,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) =>
		Within(scope with { Types = map }, () => Interpret(node).Fault);
	
	private Constant? EvaluateWrapped(IResolvedExpressionNode node,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) =>
		Within(scope with { Types = map, Wraps = true }, () => Run(node).Value) is { } value and not InvalidConstant
			? value
			: null;
	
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
	
	public BigInteger? MeasureLayout(TypeSymbol type, bool isAlignment)
	{
		if (typePool.SizeTable.TryGetSize(type) is not { } size)
			return null;
		
		var bits = isAlignment ? size.CountAlignmentBits(pointerBitSize) : size.CountBits(pointerBitSize);
		return (bits + 7) / 8;
	}
	
	public BigInteger? FindSmallestByteSize(TypeSymbol type) =>
		typePool.SizeTable.FindSmallestSize(type) is { } size ? (size.CountBits(pointerBitSize) + 7) / 8 : null;
	
	public bool HasNoSize(TypeSymbol type) => !TypePool.ContainsTypeParameters(type) &&
	                                          typePool.SizeTable.TryGetSize(type) is { } size &&
	                                          size.CountBits(pointerBitSize).IsZero;
	
	public T InCopy<T>(TemplateBinding? copy, Func<T> evaluate)
	{
		if (copy is not { IsEmpty: false })
			return evaluate();
		
		var types = scope.Types?.ToDictionary() ?? [];
		foreach (var (parameter, type) in copy.Substitution)
			types[parameter] = type;
		
		var items = scope.Items.ToDictionary();
		foreach (var (loop, item) in copy.Items)
			items.TryAdd(loop, item);
		
		var siblings = copy.Siblings?.Invoke() ?? scope.Siblings;
		return Within(scope with { Types = types, Items = items, Siblings = siblings }, () =>
		{
			foreach (var (condition, _) in copy.Conditions.Where(static condition => condition.Holds))
				Fold(condition);
			
			return evaluate();
		});
	}
	
	public T Isolate<T>(Func<T> evaluate, bool wraps = false) =>
		Within(new() { Siblings = scope.Siblings, Wraps = wraps }, evaluate);
	
	private T Within<T>(FoldingScope inner, Func<T> evaluate)
	{
		var outer = scope;
		scope = inner;
		try
		{
			return evaluate();
		}
		finally
		{
			scope = outer;
		}
	}
}