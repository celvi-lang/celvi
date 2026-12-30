using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver : IStatementNodeVisitor<IResolvedStatementNode>,
	IExpressionNodeVisitor<IResolvedExpressionNode>, IDeclarationNodeVisitor<IResolvedDeclarationNode>,
	IBodies
{
	public DiagnosticList Diagnostics { get; } = new();
	
	public ErrorContainment? Containment
	{
		get => _extSignatureTypes.Containment;
		init => _extSignatureTypes.Containment = value;
	}
	
	public ImmutableArray<ImportExpression> ProjectImports { get; init; } = [];
	
	public Action<Token, Symbol>? RecordName
	{
		init => _recordName = value;
	}
	
	private readonly SymbolTable _symbolTable;
	private readonly SignatureCollector _signatures;
	private readonly TypePool _typePool;
	private readonly ConversionTable _conversionTable;
	private readonly OperatorRegistry _operatorRegistry;
	private readonly ConstantEvaluator _evaluator;
	private readonly ConstantArithmetic _arithmetic;
	private readonly TypeInference _inference;
	private readonly ExtSignatureTypes _extSignatureTypes;
	private readonly uint _pointerBitSize;
	private readonly Action<Token, Symbol>? _recordName;
	
	private readonly Stack<ResolutionContext> _resolutionContexts = [];
	private readonly Stack<Expectation> _expectations = [];
	private readonly List<IResolvedExpressionNode> _visited = [];
	private readonly OrderedDictionary<FunctionSymbol, FunctionInfo> _importedFunctions = [];
	private IExpressionNode? storeTarget;
	private IExpressionNode? placeTarget;
	private Diagnostic? nestingError;
	
	private ResolutionContext CurrentResolutionContext => _resolutionContexts.Peek();
	private Scope CurrentScope => CurrentResolutionContext.LocalScope ?? Scope.Empty;
	private Expectation CurrentExpectation => _expectations.TryPeek(out var top) ? top : new(null, false);
	private TypeSymbol? CurrentTargetType => CurrentExpectation is { IsHint: false, Type: var type } ? type : null;
	private TypeSymbol? ExpectedType => CurrentExpectation is { Open.IsEmpty: true, Type: var type } ? type : null;
	
	public Resolver(SymbolTable symbolTable, SignatureCollector signatures, TypePool typePool, uint pointerBitSize)
	{
		_typePool = typePool;
		_constraintLists = new(typePool, Diagnostics);
		_extSignatureTypes = new(typePool);
		_conversionTable = typePool.ConversionTable;
		_inference = new(typePool);
		_operatorRegistry = typePool.OperatorRegistry;
		_pointerBitSize = pointerBitSize;
		_symbolTable = symbolTable;
		_signatures = signatures;
		_evaluator = signatures.Evaluator;
		_arithmetic = _evaluator.Arithmetic;
		_coverage = new PatternCoverage(typePool, _evaluator);
	}
	
	public ResolvedFileNode Resolve(FileNode root) => (ResolvedFileNode)Visit(root);
	
	private IResolvedDeclarationNode VisitNode(IDeclarationNode node)
	{
		var outerNesting = nestingError;
		nestingError = null;
		Containment?.Enter(node);
		var result = ((IDeclarationNodeVisitor<IResolvedDeclarationNode>)this).Visit(node);
		Containment?.Exit();
		nestingError = outerNesting;
		ForgetAnswers();
		return result;
	}
	
	private IResolvedStatementNode VisitNode(IStatementNode node)
	{
		if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
		{
			ReportNesting(node.SourceLocation);
			return new ResolvedInvalidStatementNode(node);
		}
		
		Containment?.Enter(node);
		var visited = _visited.Count;
		var result = ((IStatementNodeVisitor<IResolvedStatementNode>)this).Visit(node);
		if (_recordName is not null && result is ResolvedInvalidStatementNode invalid && _visited.Count > visited)
			result = new ResolvedInvalidStatementNode(invalid.Syntax)
				{ Parts = [..invalid.Parts, .._visited.Skip(visited)] };
		
		_visited.RemoveRange(visited, _visited.Count - visited);
		Containment?.Exit();
		ForgetAnswers();
		return result;
	}
	
	private void ReportNesting(SourceLocation location) =>
		Diagnostics.Add(nestingError ??= new(DiagnosticSeverity.Error, location, "Nesting is too deep"));
	
	private IResolvedExpressionNode VisitNode(IExpressionNode node) => VisitNode(node, null);
	
	private IResolvedExpressionNode VisitNode(IExpressionNode node, TypeSymbol? targetType)
	{
		if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
		{
			ReportNesting(node.SourceLocation);
			return new ResolvedInvalidExpressionNode(node, targetType);
		}
		
		var visited = _visited.Count;
		_expectations.Push(new(targetType, false));
		IResolvedExpressionNode result;
		try
		{
			result = VisitOnce(node);
			if (result.Type == NativeSymbols.Void)
				result = ReportVoidValue(result, targetType);
			else if (FindUnknownResult(node) is { } unknown)
				result = Retain(result, Error(node, unknown, targetType));
			else if (targetType is not null)
				result = CoerceToType(result, targetType);
		}
		finally
		{
			_expectations.Pop();
		}
		
		return KeepVisitedParts(result, visited);
	}
	
	private IResolvedExpressionNode KeepVisitedParts(IResolvedExpressionNode result, int visited)
	{
		if (_recordName is null)
			return result;
		
		if (result is ResolvedInvalidExpressionNode { Parts.IsEmpty: true } invalid && _visited.Count > visited)
			result = invalid.With([.._visited.Skip(visited)]);
		
		_visited.RemoveRange(visited, _visited.Count - visited);
		_visited.Add(result);
		return result;
	}
	
	private IResolvedExpressionNode ResolveExpected(TypeSymbol targetType, Func<IResolvedExpressionNode> resolve)
	{
		_expectations.Push(new(targetType, false));
		try
		{
			return CoerceToType(resolve(), targetType);
		}
		finally
		{
			_expectations.Pop();
		}
	}
	
	private IResolvedExpressionNode VisitDiscarded(IExpressionNode node)
	{
		_expectations.Push(new(null, false));
		var visited = _visited.Count;
		var result = KeepVisitedParts(VisitOnce(node), visited);
		_expectations.Pop();
		return result is ResolvedInterpolatedStringExpressionNode ? MaterializeAsDefault(result) : result;
	}
	
	private ResolvedInvalidExpressionNode ReportVoidValue(IResolvedExpressionNode node, TypeSymbol? type)
	{
		var function = node.Syntax is CallExpressionNode call ? call.Target : node.Syntax;
		var text = function switch
		{
			LambdaExpressionNode => "fun",
			VarExpressionNode or AccessExpressionNode => GetName(function),
			_ => string.Join(' ', function.SourceLocation.GetText().ToString()
				.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		};
		
		return Retain(node, Error(node.Syntax, $"'{text}' doesn't return a value", type));
	}
	
	private TypeSymbol GetMemberType(MemberSymbol member)
	{
		if (member is FieldSymbol { Copy: null } field && Templates.IsForm(field.Node))
			return _signatures.GetFormType(field);
		
		return _typePool.TryGetTypeOfMember(member, out var type) ? type : NativeSymbols.Invalid;
	}
	
	private static ImmutableArray<T> Append<T>(ImmutableArray<T> list, params IEnumerable<T> added) =>
		[..list.IsDefault ? [] : list, ..added];
	
	private static ResolvedInvalidExpressionNode Retain(IResolvedExpressionNode discarded,
		ResolvedInvalidExpressionNode error) => error.With([discarded]);
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, Diagnostic diagnostic) =>
		Error(node, diagnostic, CurrentTargetType);
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, string message, ISyntaxNode? source = null) =>
		Error(node, message, CurrentTargetType, source);
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, string message, SourceLocation location) =>
		Error(node, message, CurrentTargetType, location);
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, DiagnosticText text, SourceLocation location) =>
		Error(node, text.At(location));
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, Diagnostic diagnostic, TypeSymbol? type)
	{
		Diagnostics.Add(diagnostic);
		return new(node, type);
	}
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, string message, TypeSymbol? type,
		ISyntaxNode? source = null) => Error(node, message, type, source?.SourceLocation ?? node.SourceLocation);
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, string message, TypeSymbol? type,
		SourceLocation sourceLocation)
	{
		Diagnostics.Error(sourceLocation, message);
		return new(node, type);
	}
	
	private ResolvedInvalidExpressionNode Error(IExpressionNode node, DiagnosticText text, TypeSymbol? type,
		SourceLocation sourceLocation) => Error(node, text.At(sourceLocation), type);
	
	private bool IsUnfinished(Symbol symbol) => Containment?.IsUnfinished(symbol) == true;
	
	private static bool IsInvalid(TypeSymbol type) => type is InvalidType;
	private static bool AnyInvalid(params TypeSymbol[] types) => types.Any(IsInvalid);
	private static bool IsInvalid(IResolvedExpressionNode expression) => expression.Type is InvalidType;
	private static bool AnyInvalid(params IResolvedExpressionNode[] expressions) => expressions.Any(IsInvalid);
	
	private FunctionInfo GetFunctionInfo(FunctionSymbol function) => _typePool.GetSignature(function);
	
	private FunctionInfo GetFunctionInfo(FunctionSymbol function, TypeSymbol owner,
		ImmutableArray<TypeSymbol> traitArguments = default) => _typePool.InstantiateFunction(GetFunctionInfo(function),
		_typePool.GetWitnessArguments(owner, function, traitArguments, function.DeclaredTypeParameters));
	
	private FunctionInfo GetFunctionInfo(MethodSymbol method, TypeSymbol owner) =>
		GetFunctionInfo(method.Function, owner, method.TraitArguments);
	
	private ErrorContainment.Owner CurrentOwner => Containment?.Current ?? default;
	
	private ErrorContainment.Scope Own(ErrorContainment.Owner owner)
	{
		Containment?.Enter(owner);
		return new(Containment);
	}
	
	private ErrorContainment.Scope Own(Symbol symbol)
	{
		Containment?.Enter(_signatures.GetDeclaration(symbol));
		return new(Containment);
	}
	
	public IResolvedExpressionNode Visit(MissingExpressionNode node) =>
		new ResolvedInvalidExpressionNode(node, CurrentTargetType);
	
	private IResolvedExpressionNode VisitLoose(IExpressionNode part) =>
		CurrentResolutionContext.TryResolveExpressionAsType(part) is null
			? VisitNode(part, null)
			: new ResolvedInvalidExpressionNode(part);
	
	public IResolvedExpressionNode Visit(BrokenExpressionNode node)
	{
		var value = node.Value is null ? null : VisitNode(node.Value, CurrentTargetType);
		IEnumerable<IResolvedExpressionNode> parts = node.Parts.Select(VisitLoose);
		var type = value?.Type is null or UntypedType ? CurrentTargetType : value.Type;
		return new ResolvedInvalidExpressionNode(node, type)
		{
			Parts = value is null ? [..parts] : [value, ..parts],
			Bindings = value is null ? [] : [..GetTrueBindings(value)]
		};
	}
}