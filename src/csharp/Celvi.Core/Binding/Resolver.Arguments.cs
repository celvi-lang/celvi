using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private sealed record CallShape
	(
		IReadOnlyList<TypeSymbol> Parameters,
		ImmutableArray<TypeParameterSymbol> Open,
		TypeSymbol? ReturnType,
		ImmutableArray<ParameterMode> Modes
	)
	{
		public IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> Outer { get; init; } =
			new Dictionary<TypeParameterSymbol, TypeSymbol>();
		
		public IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> Written { get; init; } =
			new Dictionary<TypeParameterSymbol, TypeSymbol>();
	}
	
	private IResolvedExpressionNode VisitDeferred(IExpressionNode node, int index, IReadOnlyList<CallShape> shapes,
		IReadOnlyList<IResolvedExpressionNode?> values, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? chosen)
	{
		TypeSymbol?[] expected =
		[
			..shapes.Select(shape => ExpectedAt(shape, values, index, chosen) ??
			                         ExpectArrayLiteral(shape, values, index, node) ??
			                         ExpectMatchedFunction(shape, values, index, node))
		];
		
		if (FindOpenCaseEnum(node, index, shapes, expected) is { } definition)
		{
			var call = (CallExpressionNode)node;
			var callee = ((VarExpressionNode)call.Target).Identifier;
			return VisitInferredEnumCase(callee, definition.Name, callee.SourceLocation, definition, call, node);
		}
		
		var types = shapes
			.Select((shape, i) => expected[i] ?? (index < shape.Parameters.Count ? shape.Parameters[index] : null))
			.OfType<TypeSymbol>();
		
		var hint = expected.ToOrderedSet() is [var shared] ? shared : null;
		return VisitArgument(node, types, new(hint, true));
	}
	
	private FunctionType? ExpectMatchedFunction(CallShape shape, IReadOnlyList<IResolvedExpressionNode?> values,
		int index, IExpressionNode node) =>
		node is MatchExpressionNode && ExpectLambda(shape, values, index, new([], null)) is { } function &&
		IsKnown(function, shape.Open)
			? function
			: null;
	
	private TypeSymbol? ExpectedAt(CallShape shape, IReadOnlyList<IResolvedExpressionNode?> values, int index,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? chosen = null)
	{
		if (index >= shape.Parameters.Count || shape.Modes[index] == ParameterMode.Mut)
			return null;
		
		var parameter = shape.Parameters[index];
		var open = TypePool.FindTypeParameters(parameter).Where(shape.Open.Contains).ToList();
		if (open.Count == 0)
			return parameter;
		
		var map = GetKnownArguments(shape, values, chosen);
		return open.All(map.ContainsKey) ? _typePool.Substitute(parameter, map) : null;
	}
	
	private Dictionary<TypeParameterSymbol, TypeSymbol> GetKnownArguments(CallShape shape,
		IReadOnlyList<IResolvedExpressionNode?> values,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? chosen = null)
	{
		var known = _inference.InferKnown(shape.Open, CreateInferenceInputs(shape, values), shape.ReturnType,
			ExpectedType, chosen, owner: shape.Outer);
		
		return CreateKnownMap(shape.Open, known);
	}
	
	private static Dictionary<TypeParameterSymbol, TypeSymbol> CreateKnownMap(ImmutableArray<TypeParameterSymbol> open,
		ImmutableArray<TypeSymbol?> known) => open
		.Select((type, i) => (Parameter: type, Type: known[i]))
		.Where(static entry => entry.Type is not null)
		.ToDictionary(static entry => entry.Parameter, static entry => entry.Type!);
	
	private List<InferenceInput> CreateInferenceInputs(CallShape shape, IReadOnlyList<IResolvedExpressionNode?> values)
	{
		var inputs = values
			.Take(shape.Parameters.Count)
			.Select((value, i) => value is null
				? null
				: CreateInferenceInput(_typePool.Substitute(shape.Parameters[i], shape.Written), shape.Modes[i], value))
			.OfType<InferenceInput>()
			.Concat(shape.Open
				.Where(shape.Written.ContainsKey)
				.Select(parameter => new InferenceInput(parameter, shape.Written[parameter]) { IsExact = true }))
			.ToList();
		
		inputs.AddRange(FindBoundFunctions(shape, values, inputs));
		return inputs;
	}
	
	private bool IsDeferred(IExpressionNode node) => node switch
	{
		CallExpressionNode or ArrayExpressionNode or LambdaExpressionNode => true,
		MatchExpressionNode match => match.Arms.Any(arm =>
			arm.Value is { } value && (IsDeferred(value) || IsOpenFunction(value))),
		AccessExpressionNode => FindGenericCaseEnum(node) is not null,
		VarExpressionNode name when CurrentResolutionContext.Resolve(name.Identifier.Text) is null => true,
		_ => FindOpenLocal(node) is { NeedsTarget: true }
	};
	
	private static IEnumerable<TypeSymbol> ParameterTypesAt(IEnumerable<CallShape> shapes, int index) => shapes
		.Where(shape => index < shape.Parameters.Count)
		.Select(shape => shape.Parameters[index]);
	
	private CallShape GetCallShape(ICallable candidate, TypeArgumentList? typeArguments)
	{
		var open = GetInfo(candidate) is { } declared ? GetOpenTypeParameters(declared) : [];
		if (candidate is not FunctionCallable callable || open.IsEmpty || typeArguments is not { Types: var types } ||
		    types.Length > open.Length || types.Length < TypePool.CountRequiredArguments(open))
			return CreateShape(candidate, open);
		
		if (types.Length < open.Length)
			return CreateWrittenShape(candidate, open, types);
		
		var instantiated = InstantiateDeclared(callable.Info, types);
		return CreateShape(new FunctionCallable(instantiated, callable.HasReceiver, Repack(candidate, instantiated)),
			[]);
	}
	
	private static CallShape CreateWrittenShape(ICallable candidate, ImmutableArray<TypeParameterSymbol> open,
		ImmutableArray<TypeSymbol> written) =>
		CreateShape(candidate, open) with { Written = TypePool.CreateMap(open, written) };
	
	private static CallShape CreateShape(ICallable candidate, ImmutableArray<TypeParameterSymbol> open) => new(
		candidate.ParameterTypes, open, candidate.ReturnType,
		[..candidate.ParameterTypes.Select((_, i) => candidate.GetMode(i))])
	{
		Outer = GetInfo(candidate) is { } info ? GetOuterArguments(info) : []
	};
	
	private static Dictionary<TypeParameterSymbol, TypeSymbol> GetOuterArguments(FunctionInfo info)
	{
		var outer = new Dictionary<TypeParameterSymbol, TypeSymbol>();
		if (info.TypeArguments.IsDefaultOrEmpty)
			return outer;
		
		var count = info.Symbol.TypeParameters.Length - info.Symbol.DeclaredTypeParameters.Length;
		for (var i = 0; i < count && i < info.TypeArguments.Length; i++)
			outer[info.Symbol.TypeParameters[i]] = info.TypeArguments[i];
		
		return outer;
	}
	
	private static CallShape CreateShape(ImmutableArray<TypeSymbol> parameters, NamedTypeSymbol definition) =>
		new(parameters, definition.TypeParameters, definition, [..parameters.Select(static _ => ParameterMode.Value)]);
	
	private CallableResolution? RateInferred(CallShape shape, IResolvedExpressionNode[] args)
	{
		var result = _inference.Infer(shape.Open, CreateInferenceInputs(shape, args), shape.ReturnType, ExpectedType,
			shape.Outer);
		
		if (!result.Succeeded ||
		    ReportConstraintViolation(shape.Open, result.Arguments, _ => SourceLocation.None) is not null)
			return null;
		
		var map = TypePool.CreateMap(shape.Open, result.Arguments);
		return Rate(new FieldsCallable([..shape.Parameters.Select(type => _typePool.Substitute(type, map))],
			shape.ReturnType!), args);
	}
	
	private IResolvedExpressionNode VisitExpected(IExpressionNode node, Expectation expectation) =>
		expectation is { IsHint: true, Type: not null }
			? VisitHinted(node, expectation)
			: VisitNode(node, expectation.Type);
	
	private IResolvedExpressionNode VisitHinted(IExpressionNode node, TypeSymbol hint) =>
		VisitHinted(node, new Expectation(hint, true));
	
	private IResolvedExpressionNode VisitHinted(IExpressionNode node, Expectation expectation)
	{
		_expectations.Push(expectation);
		try
		{
			var result = VisitOnce(node);
			if (result.Type == NativeSymbols.Void)
				return ReportVoidValue(result, null);
			
			return FindUnknownResult(node) is { } unknown ? Retain(result, Error(node, unknown, type: null)) : result;
		}
		finally
		{
			_expectations.Pop();
		}
	}
	
	private IResolvedExpressionNode VisitArgument(IExpressionNode node, IEnumerable<TypeSymbol> expected,
		Expectation expectation = default)
	{
		var types = expected.ToList();
		if (node is VarExpressionNode name)
			ProbeName(name.Identifier, expectation.Type ?? (types.ToOrderedSet() is [var only] ? only : null),
				types);
		else
			ProbeResults(node, types);
		
		return VisitCaseName(node, types) ?? ReportMisspelledCase(node, types) ?? VisitExpected(node, expectation);
	}
	
	private IResolvedExpressionNode CreateReceiver(IResolvedExpressionNode receiver, FunctionInfo method,
		PlaceOperator? place = null) => method.Signature.GetMode(0) switch
	{
		ParameterMode.Mut => new ResolvedMutArgumentExpressionNode(MakeWritable(StoreTemporary(receiver)),
			_typePool.GetPointerType(receiver.Type), receiver.Syntax)
		{
			OnlyMutOperator = place is { } op &&
			                  FindPlaceOperator(receiver.Type, op.GetOperator(), ParameterMode.Value) is null
				? op.GetName()
				: null
		},
		ParameterMode.Imm => StoreTemporary(receiver),
		_ => receiver
	};
	
	private List<IResolvedExpressionNode> ApplyArgumentResolution(IReadOnlyList<IResolvedExpressionNode> args,
		CallableResolution resolution)
	{
		var result = new List<IResolvedExpressionNode>(args.Count);
		for (var i = 0; i < args.Count; i++)
		{
			if (i >= resolution.Arguments.Length)
			{
				result.Add(PromoteVariadicArgument(args[i]));
				continue;
			}
			
			var target = resolution.Callable.ParameterTypes[i];
			if (resolution.Callable is not OperationImpl)
				RecordAddressUse(args[i], target);
			
			result.Add(Convert(args[i], target, resolution.Arguments[i]));
		}
		
		return result;
	}
	
	private IResolvedExpressionNode ApplyMutArgument(ResolvedMutArgumentExpressionNode argument, TypeSymbol target)
	{
		var declared = target is PointerType { BaseType: var baseType } ? baseType : argument.Place.Type;
		
		if (FindOpenPlace(argument.Place) is { } open)
			RecordPlaceUse(open, declared);
		
		var place = argument.Place.Type == declared ? argument.Place : AsPlace(argument.Place);
		if (declared is DynType && place.Type != declared && !IsInvalid(place))
			return Erase(new ResolvedMutArgumentExpressionNode(place, _typePool.GetPointerType(place.Type),
				argument.Syntax), target);
		
		return place == argument.Place
			? argument
			: new ResolvedMutArgumentExpressionNode(place, _typePool.GetPointerType(place.Type), argument.Syntax);
	}
	
	private ResolvedMutArgumentExpressionNode? AsMutArgument(IResolvedExpressionNode arg)
	{
		if (arg is ResolvedMutArgumentExpressionNode || IsInvalid(arg))
			return arg as ResolvedMutArgumentExpressionNode;
		
		var place = AsPlace(arg);
		return IsAddressable(place) && IsWritablePlace(place)
			? new ResolvedMutArgumentExpressionNode(MakeWritable(place), _typePool.GetPointerType(place.Type),
				arg.Syntax)
			: null;
	}
	
	private static TypeSymbol GetArgumentType(IResolvedExpressionNode arg) =>
		arg is ResolvedMutArgumentExpressionNode argument ? argument.Place.Type : arg.Type;
	
	private static string DescribeWrittenType(IResolvedExpressionNode value) => value switch
	{
		ResolvedLiteralExpressionNode { UntypedSource: { } source } => source.Name,
		_ => DiagnosticReporter.DescribeType(GetArgumentType(value))
	};
}