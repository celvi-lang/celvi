using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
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
	
	private EnumSymbol? FindOpenCaseEnum(IExpressionNode node, int index, IReadOnlyList<CallShape> shapes,
		IReadOnlyList<TypeSymbol?> expected)
	{
		if (node is not CallExpressionNode { Target: VarExpressionNode callee } ||
		    CurrentResolutionContext.Resolve(callee.Identifier.Text) is not null)
			return null;
		
		var definitions = shapes
			.Select((shape, i) => expected[i] is null && index < shape.Parameters.Count &&
			                      shape.Parameters[index] is EnumSymbol { IsGenericInstance: true } enumType &&
			                      HasCase(enumType, callee.Identifier.Text) &&
			                      TypePool.FindTypeParameters(enumType).Any(shape.Open.Contains)
				? (EnumSymbol)enumType.OriginalDefinition
				: null)
			.ToOrderedSet();
		
		return definitions is [{ } definition] ? definition : null;
	}
	
	private TypeSymbol? ExpectArrayLiteral(CallShape shape, IReadOnlyList<IResolvedExpressionNode?> values, int index,
		IExpressionNode node)
	{
		if (node is not ArrayExpressionNode literal || index >= shape.Parameters.Count ||
		    shape.Modes[index] == ParameterMode.Mut)
			return null;
		
		return _typePool.Substitute(shape.Parameters[index], GetKnownArguments(shape, values)) is ArrayType
		{
			LengthParameter: { } length, ElementType: var element
		} && shape.Open.Contains(length) && !TypePool.FindTypeParameters(element).Any(shape.Open.Contains)
			? _typePool.GetArrayType(element, literal.Values.Length)
			: null;
	}
	
	private FunctionType? ExpectMatchedFunction(CallShape shape, IReadOnlyList<IResolvedExpressionNode?> values,
		int index, IExpressionNode node) =>
		node is MatchExpressionNode && ExpectLambda(shape, values, index, new([], null)) is { } function &&
		IsKnown(function, shape.Open)
			? function
			: null;
	
	private LambdaArgument? FindLambda(IExpressionNode node) => node switch
	{
		LambdaExpressionNode lambda => new(lambda, lambda, CurrentResolutionContext),
		MatchExpressionNode match => match.Arms
			.Where(static arm => arm.Value is not null)
			.Select(arm => InArm(arm, () => FindLambda(arm.Value!)))
			.FirstOrDefault(static lambda => lambda is not null) is { } held
			? held with { Node = match }
			: null,
		_ => FindOpenLocal(node)?.Lambda is { } held ? held with { Node = node } : null
	};
	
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
	
	private IResolvedExpressionNode VisitLambdaArgument(LambdaArgument lambda, int index,
		IReadOnlyList<CallShape> shapes, IReadOnlyList<IResolvedExpressionNode?> values)
	{
		var node = lambda.Syntax;
		var settled = values.Select((value, i) => i == index ? null : value).ToList();
		var annotations = ResolveAnnotations(lambda);
		if (annotations.Types.Any(static type => type is InvalidType) || annotations.ReturnType is InvalidType)
		{
			if (lambda.Node == node)
				ReportAnnotations(node);
			
			return new ResolvedInvalidExpressionNode(node);
		}
		
		var expected = shapes
			.Select(shape => (Shape: shape, Type: ExpectLambda(shape, settled, index, annotations)))
			.Where(static entry => entry.Type is not null)
			.GroupBy(static entry => entry.Type!)
			.Select(static group => new LambdaTarget(group.Key,
				[..group.SelectMany(static entry => entry.Shape.Open).ToOrderedSet()]))
			.ToList();
		
		if (expected.Count == 0 && shapes.Any(shape => index < shape.Parameters.Count &&
		                                               shape.Parameters[index] is InvalidType))
			return ResolveFor(NativeSymbols.Invalid, []);
		
		var fitting = expected.Where(entry => Fits(annotations, entry.Type, entry.Open)).ToList();
		var target = fitting is [var single] ? single : expected is [var only] ? only : null;
		return target is null && expected.Count > 1
			? new ResolvedFunctionGroupExpressionNode(new FunctionGroupType("fun", [], "fun"), node)
			: ResolveFor(target?.Type, target?.Open ?? []);
		
		IResolvedExpressionNode ResolveFor(TypeSymbol? type, ImmutableArray<TypeParameterSymbol> open) =>
			lambda.Node == node
				? ResolveIn(lambda.Context, () => ResolveLambda(node, type, open: open))
				: VisitArgument(lambda.Node, ParameterTypesAt(shapes, index), new(type, true)
				{
					Open = type is null || IsKnown(type, open) ? [] : open
				});
	}
	
	private FunctionType? ExpectLambda(CallShape shape, IReadOnlyList<IResolvedExpressionNode?> values, int index,
		LambdaAnnotations annotations)
	{
		if (index >= shape.Parameters.Count || shape.Modes[index] == ParameterMode.Mut ||
		    GetExpectedFunction(shape.Parameters[index], shape) is not FunctionType parameter)
			return null;
		
		if (!TypePool.FindTypeParameters(parameter).Any(shape.Open.Contains))
			return parameter;
		
		var inputs = CreateInferenceInputs(shape, values).Concat(CreateAnnotationInputs(parameter, annotations));
		var known = _inference.InferKnown(shape.Open, inputs, shape.ReturnType, ExpectedType, fixLiterals: true,
			owner: shape.Outer);
		
		return _typePool.Substitute(parameter, CreateKnownMap(shape.Open, known)) as FunctionType;
	}
	
	private TypeSymbol GetExpectedFunction(TypeSymbol parameter, CallShape shape) => parameter switch
	{
		TypeParameterSymbol bounded when FindFunctionBound(bounded, shape) is { } bound =>
			bound,
		_ => parameter
	};
	
	private FunctionType? FindFunctionBound(TypeParameterSymbol parameter, CallShape shape) =>
		_typePool.GetFunctionBounds(parameter) is [var bound]
			? _typePool.Substitute(bound, shape.Outer) as FunctionType
			: _typePool.GetParameterBounds(parameter)
				.Select(trait => shape.Outer.GetValueOrDefault(trait))
				.OfType<FunctionType>()
				.FirstOrDefault();
	
	private LambdaAnnotations ResolveAnnotations(LambdaArgument lambda) =>
		ResolveIn(lambda.Context, () => ResolveAnnotations(lambda.Syntax));
	
	private LambdaAnnotations ResolveAnnotations(LambdaExpressionNode node)
	{
		var context = CurrentResolutionContext;
		return Ask(() => new LambdaAnnotations(
			[..node.Parameters.Select(parameter => parameter.Type is { } type ? context.ResolveType(type) : null)],
			node.ReturnType is { } returnType ? context.ResolveReturnType(returnType) : null)).Value;
	}
	
	private void ReportAnnotations(LambdaExpressionNode node)
	{
		var context = CurrentResolutionContext;
		foreach (var parameter in node.Parameters)
		{
			if (parameter.Type is { } type)
				context.ResolveType(type);
		}
		
		if (node.ReturnType is { } returnType)
			context.ResolveReturnType(returnType);
	}
	
	private IEnumerable<InferenceInput> CreateAnnotationInputs(FunctionType parameter, LambdaAnnotations annotations)
	{
		if (parameter.ParameterTypes.Length != annotations.Types.Length)
			yield break;
		
		for (var i = 0; i < annotations.Types.Length; i++)
		{
			if (annotations.Types[i] is not { } type || type is InvalidType)
				continue;
			
			yield return new(parameter.ParameterTypes[i], type) { IsExact = true };
		}
		
		if (annotations.ReturnType is { } returnType and not InvalidType)
			yield return new(parameter.ReturnType, returnType) { IsExact = true };
	}
	
	private sealed record LambdaTarget(FunctionType Type, ImmutableArray<TypeParameterSymbol> Open);
	
	private bool Fits(LambdaAnnotations annotations, FunctionType type,
		IReadOnlyCollection<TypeParameterSymbol> open) =>
		type.ParameterTypes.Length == annotations.Types.Length &&
		annotations.Types.Select((annotated, i) =>
				annotated is null || !IsKnown(type.ParameterTypes[i], open) || annotated == type.ParameterTypes[i])
			.All(static fits => fits) &&
		(annotations.ReturnType is null || !IsKnown(type.ReturnType, open) ||
		 annotations.ReturnType == type.ReturnType);
	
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
		FunctionInfo? info = candidate switch
		{
			FunctionCallable callable => callable.Info,
			ReceiverCallable callable => callable.Info,
			_ => null
		};
		
		var open = info is { } declared ? GetOpenTypeParameters(declared) : [];
		if (info is not { } function || open.IsEmpty || typeArguments is not { } explicitArguments ||
		    explicitArguments.Types.Length > open.Length ||
		    explicitArguments.Types.Length < TypePool.CountRequiredArguments(open))
			return CreateShape(candidate, open);
		
		if (explicitArguments.Types.Length < open.Length)
			return CreateWrittenShape(candidate, open, explicitArguments.Types);
		
		var instantiated = InstantiateDeclared(function, explicitArguments.Types);
		return CreateShape(candidate is FunctionCallable
			? new FunctionCallable(instantiated, Repack(candidate, instantiated))
			: new ReceiverCallable(instantiated, instantiated.Signature.ReturnType,
				Repack(candidate, instantiated)), []);
	}
	
	private static CallShape CreateWrittenShape(ICallable candidate, ImmutableArray<TypeParameterSymbol> open,
		ImmutableArray<TypeSymbol> written) =>
		CreateShape(candidate, open) with { Written = TypePool.CreateMap(open, written) };
	
	private static CallShape CreateShape(ICallable candidate, ImmutableArray<TypeParameterSymbol> open) => new(
		candidate.ParameterTypes, open, candidate.ReturnType,
		[..candidate.ParameterTypes.Select((_, i) => candidate.GetMode(i))])
	{
		Outer = candidate switch
		{
			FunctionCallable callable => GetOuterArguments(callable.Info),
			ReceiverCallable callable => GetOuterArguments(callable.Info),
			_ => []
		}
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
			
			return FindUnknownResult(node) is { } unknown ? Retain(result, Error(node, unknown, null)) : result;
		}
		finally
		{
			_expectations.Pop();
		}
	}
	
	private IResolvedExpressionNode VisitOperand(IExpressionNode node, IEnumerable<ICallable> candidates, int index,
		TypeSymbol? peer = null)
	{
		List<TypeSymbol> expected = [..ParameterTypesAt(candidates, index), ..peer is null ? [] : new[] { peer }];
		if (VisitCaseName(node, expected) is { } caseName)
			return caseName;
		
		return FindGenericCaseEnum(node) is { } definition && expected.OfType<EnumSymbol>()
			.Where(type => type.OriginalDefinition == definition)
			.ToOrderedSet() is [var target]
			? VisitNode(node, target)
			: VisitNode(node, null);
	}
	
	private IResolvedExpressionNode VisitPeerOperand(IExpressionNode node, Func<IResolvedExpressionNode> visit,
		TypeSymbol peer)
	{
		if (node is not CallExpressionNode || peer is UntypedType or InvalidType or NeverType)
			return visit();
		
		var tried = Ask(visit);
		if (tried.Value is not ResolvedInvalidExpressionNode { NeedsTargetType: true })
			return Use(tried);
		
		var hinted = Ask(() => VisitHinted(node, peer));
		return Use(IsInvalid(hinted.Value) ? tried : hinted);
	}
}