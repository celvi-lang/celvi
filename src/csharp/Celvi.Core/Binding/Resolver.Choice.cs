using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private sealed record CallableResolution
	(
		ICallable Callable,
		CallableCost Cost,
		Fit[] Arguments
	);
	
	private const int VoidResultRank = 2;
	
	private readonly record struct CallableCost
	(
		int ResultRank,
		int DiscardCount,
		int ConversionCost,
		int Distance,
		int MaterializationCost,
		int ResultCost,
		int GenericRank
	) : IComparable<CallableCost>
	{
		private (bool, int, int, int, int, int, int, int) Order => (ResultRank == VoidResultRank, DiscardCount,
			ConversionCost, MaterializationCost, Distance, ResultRank, ResultCost, GenericRank);
		
		public int CompareTo(CallableCost other) => Order.CompareTo(other.Order);
	}
	
	private readonly struct ResolutionSet(IEnumerable<CallableResolution> resolutions)
	{
		public static ResolutionSet None => default;
		public int Count => _resolutions.IsDefault ? 0 : _resolutions.Length;
		public bool IsAmbiguous => Count > 1;
		public bool HasResult => Count > 0;
		public CallableResolution this[int index] => _resolutions[index];
		public IEnumerable<CallableResolution> All => _resolutions.IsDefault ? [] : _resolutions;
		
		private readonly ImmutableArray<CallableResolution> _resolutions = [..resolutions];
	}
	
	private delegate CallableResolution? CandidateTest(int candidate, IResolvedExpressionNode[] arguments);
	
	private readonly record struct Choice(IResolvedExpressionNode[] Arguments, ResolutionSet Set);
	
	private sealed record Attempt
	(
		int Candidate,
		Answer<IResolvedExpressionNode>[] Arguments,
		Answer<CallableResolution?> Rating,
		int Distance
	)
	{
		public CallableResolution Resolution => Rating.Value!;
		
		public bool HasErrors => Arguments.Any(static argument => argument.HasErrors);
		public (bool, int, CallableCost) Cost => (HasErrors, Distance, Resolution.Cost);
	}
	
	private Choice Choose(ImmutableArray<IExpressionNode> nodes, IReadOnlyList<CallShape> shapes, CandidateTest test,
		IResolvedExpressionNode? first = null)
	{
		var settled = VisitSettled(nodes, shapes, first);
		var isCertain = !settled.Contains(null) || shapes.Count < 2 && shapes.All(static shape => shape.Open.IsEmpty);
		var own = isCertain ? GatherArguments(nodes, shapes, settled) : AskArguments(nodes, shapes, settled);
		var ownValues = GetValues(own);
		List<Attempt> attempts = AnyInvalid(ownValues)
			? []
			: [..shapes.Select((_, i) => Try(i, own)).OfType<Attempt>()];
		
		if (!isCertain && (attempts.All(static attempt => attempt.HasErrors) ||
		                   shapes.Count > 1 && ownValues.Any(IsOpenCase)) &&
		    shapes.SelectMany(TryExpected).ToArray() is [_, ..] expected)
			attempts = [..attempts.Where(static attempt => !attempt.HasErrors), ..expected];
		
		var best = FindCheapest(attempts, static attempt => attempt.Cost)
			.FirstOfEach(static attempt => attempt.Candidate)
			.ToList();
		
		if (best is not [var only])
			return Finish(own, new(best.Select(static attempt => attempt.Resolution)));
		
		Use(only.Rating);
		return Finish(only.Arguments, new([only.Resolution]));
		
		IEnumerable<Attempt> TryExpected(CallShape shape, int candidate)
		{
			var known = GetEvidence(nodes, own);
			var inOrder = AskArguments(nodes, [shape], settled, known);
			var separate = settled.Count(static value => value is null) == 1
				? inOrder
				: AskArguments(nodes, [shape], settled, known, new Dictionary<TypeParameterSymbol, TypeSymbol>());
			
			return FindConflicts(shape, GetValues(separate))
				.Select(chosen => AskArguments(nodes, [shape], settled, known, chosen))
				.Prepend(separate)
				.Prepend(inOrder)
				.ToOrderedSet()
				.Where(arguments => Enumerable.Range(0, nodes.Length).All(i => IsUsable(arguments[i], i)))
				.Select(arguments => Try(candidate, arguments))
				.OfType<Attempt>();
		}
		
		Attempt? Try(int candidate, Answer<IResolvedExpressionNode>[] arguments)
		{
			var values = GetValues(arguments);
			var fit = Ask(() => test(candidate, values));
			if (fit.Value?.Callable.ParameterTypes is not { } parameters)
				return null;
			
			Answer<IResolvedExpressionNode>[] typed =
			[
				..arguments.Select((argument, i) =>
					IsOpenCase(argument.Value) && i < parameters.Length && parameters[i] is EnumSymbol type
						? Ask(() => MaterializeExpression(Use(argument), type))
						: argument)
			];
			
			if (typed.Any(static argument => argument.HasErrors))
				return new(candidate, typed, fit, 0);
			
			var typedValues = GetValues(typed);
			return new(candidate, typed, fit, nodes
				.Select((node, i) => settled[i] is null && typed[i].Value != own[i].Value
					? Ask(() => FindDistance(node, ownValues[i], typedValues, shapes[candidate], i)).Value
					: 0)
				.Aggregate(0, AddCosts));
		}
		
		bool IsUsable(Answer<IResolvedExpressionNode> argument, int index) => !IsInvalid(argument.Value) &&
		                                                                      (!argument.HasErrors ||
		                                                                       argument.Value is not
			                                                                       ResolvedInvalidExpressionNode &&
		                                                                       FindLambda(nodes[index]) is not null);
		
		static bool IsOpenCase(IResolvedExpressionNode value) => value is ResolvedCaseNameExpressionNode;
	}
	
	private Choice Finish(IEnumerable<Answer<IResolvedExpressionNode>> arguments, ResolutionSet set)
	{
		IResolvedExpressionNode[] values = [..arguments.Select(Use)];
		if (_callArguments.Count > 0)
			_callArguments[^1] = values;
		
		return new(values, set);
	}
	
	private IResolvedExpressionNode[] VisitArguments(ImmutableArray<IExpressionNode> nodes,
		IReadOnlyList<CallShape> shapes, IResolvedExpressionNode? first = null) =>
		Finish(GatherArguments(nodes, shapes, VisitSettled(nodes, shapes, first)), ResolutionSet.None).Arguments;
	
	private IResolvedExpressionNode?[] VisitSettled(ImmutableArray<IExpressionNode> nodes,
		IReadOnlyList<CallShape> shapes, IResolvedExpressionNode? first) =>
	[
		..nodes.Select((node, i) => i == 0 && first is not null ? first
			: IsDeferred(node) ? null
			: VisitArgument(node, ParameterTypesAt(shapes, i)))
	];
	
	private Answer<IResolvedExpressionNode>[] AskArguments(ImmutableArray<IExpressionNode> nodes,
		IReadOnlyList<CallShape> shapes, IResolvedExpressionNode?[] settled, IResolvedExpressionNode?[]? known = null,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? chosen = null) =>
		Ask(() => GatherArguments(nodes, shapes, settled, known, chosen)).Value;
	
	private Answer<IResolvedExpressionNode>[] GatherArguments(ImmutableArray<IExpressionNode> nodes,
		IReadOnlyList<CallShape> shapes, IResolvedExpressionNode?[] settled, IResolvedExpressionNode?[]? known = null,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? chosen = null)
	{
		var values = settled.ToArray();
		var answers = new Answer<IResolvedExpressionNode>[nodes.Length];
		for (var i = 0; i < nodes.Length; i++)
		{
			var index = i;
			answers[i] = settled[i] is { } value
				? new(value, Findings.None)
				: Gather(() => FindLambda(nodes[index]) is { } lambda
					? VisitLambdaArgument(lambda, index, shapes,
						[..values.Select((earlier, j) => earlier ?? known?[j])])
					: VisitDeferred(nodes[index], index, shapes, chosen is null ? values : settled, chosen));
			
			values[i] = GetEvidence(nodes[i], answers[i]);
		}
		
		return answers;
	}
	
	private IResolvedExpressionNode? GetEvidence(IExpressionNode node, Answer<IResolvedExpressionNode> answer) =>
		answer.HasErrors && FindLambda(node) is not null ? null : answer.Value;
	
	private IResolvedExpressionNode?[] GetEvidence(ImmutableArray<IExpressionNode> nodes,
		Answer<IResolvedExpressionNode>[] answers) =>
		[..answers.Select((answer, i) => GetEvidence(nodes[i], answer))];
	
	private static IResolvedExpressionNode[] GetValues(Answer<IResolvedExpressionNode>[] answers) =>
		[..answers.Select(static answer => answer.Value)];
	
	private List<Dictionary<TypeParameterSymbol, TypeSymbol>> FindConflicts(CallShape shape,
		IReadOnlyList<IResolvedExpressionNode> values)
	{
		var result = _inference.Infer(shape.Open, CreateInferenceInputs(shape, values), shape.ReturnType, ExpectedType,
			shape.Outer);
		
		return result.Conflicted is { } parameter
			?
			[
				..result.Candidates.Select(type => new Dictionary<TypeParameterSymbol, TypeSymbol>
					{ [parameter] = type })
			]
			: [];
	}
	
	private ResolutionSet ResolveCallable(IEnumerable<ICallable> candidates,
		IReadOnlyList<IResolvedExpressionNode> args, TypeSymbol? target = null)
	{
		// Rating can add operators to the list the candidates come from
		var current = candidates.ToList();
		return Rank(current.Select(candidate => Rate(candidate, args, target)));
	}
	
	private static ResolutionSet Rank(IEnumerable<CallableResolution?> options) =>
		new(FindCheapest(options.OfType<CallableResolution>(), static option => option.Cost));
	
	private static List<T> FindCheapest<T, TCost>(IEnumerable<T> options, Func<T, TCost> getCost)
		where TCost : struct, IComparable<TCost>
	{
		var cheapest = new List<T>();
		var lowest = default(TCost);
		foreach (var option in options)
		{
			var cost = getCost(option);
			var order = cheapest.Count == 0 ? -1 : cost.CompareTo(lowest);
			if (order < 0)
			{
				cheapest.Clear();
				lowest = cost;
			}
			
			if (order <= 0)
				cheapest.Add(option);
		}
		
		return cheapest;
	}
	
	private CallableResolution? Rate(ICallable candidate, IReadOnlyList<IResolvedExpressionNode> args,
		TypeSymbol? target = null)
	{
		var parameterCount = candidate.ParameterTypes.Length;
		if ((candidate.IsVariadic ? args.Count < parameterCount : args.Count != parameterCount) ||
		    !candidate.Accepts(args))
			return null;
		
		var conversionCost = candidate.StandInCount;
		var discardCount = candidate.DiscardCount;
		var distance = 0;
		var materializationCost = 0;
		var fits = new Fit[parameterCount];
		for (var i = 0; i < parameterCount; i++)
		{
			var fit = fits[i] = FindArgumentConversion(args[i], candidate.ParameterTypes[i], candidate.GetMode(i));
			if (!fit.Works || fit.Conversion is { } conversion && candidate is ConversionCallable { Info: var info } &&
			    ToConversionSource(info, conversion.From) != conversion.To)
				return null;
			
			if (args[i].Type is UntypedType)
				materializationCost += fit.Cost;
			else
			{
				conversionCost += fit.Cost;
				distance += fit.Conversion?.Distance ?? 0;
			}
			
			if (Discards(args[i], candidate.ParameterTypes[i]))
				discardCount++;
		}
		
		var resultRank = 0;
		var resultCost = 0;
		if (candidate.ReturnType == NativeSymbols.Void)
			resultRank = target is null || target == NativeSymbols.Void ? 0 : VoidResultRank;
		else if (target is not null && candidate.ReturnType != target &&
		         candidate.ReturnType is not (NeverType or InvalidType))
		{
			resultRank = 1;
			resultCost = FindConversion(candidate.ReturnType, target).Cost;
			if (resultCost == int.MaxValue)
				return null;
		}
		
		return new(candidate, new(resultRank, discardCount, conversionCost, distance, materializationCost, resultCost,
			candidate.IsGeneric ? 1 : 0), fits);
	}
	
	private static bool Discards(IResolvedExpressionNode argument, TypeSymbol parameter) =>
		parameter is FunctionType target && argument.Type switch
		{
			FunctionGroupType group => group.Discards(target),
			FunctionType function => FunctionType.DiscardsResult(function, target),
			_ => false
		};
	
	private int FindDistance(IExpressionNode node, IResolvedExpressionNode own, IResolvedExpressionNode[] values,
		CallShape shape, int index)
	{
		if (FindLambda(node) is { } lambda)
			return FindLambdaDistance(lambda, values, shape, index);
		
		var type = values[index].Type;
		if (own is not ResolvedCaseNameExpressionNode)
			return LiteralDistance(own.Type, type);
		
		return type is EnumSymbol { IsGenericInstance: true, OriginalDefinition: EnumSymbol definition } &&
		       node is CallExpressionNode { Target: VarExpressionNode { Identifier: var name } } call &&
		       VisitInferredEnumCase(name, definition.Name, name.SourceLocation, definition, call,
			       node) is var natural &&
		       !IsInvalid(natural)
			? LiteralDistance(natural.Type, type)
			: 0;
	}
	
	private int FindLambdaDistance(LambdaArgument lambda, IResolvedExpressionNode[] values, CallShape shape, int index)
	{
		if (lambda.Syntax is not { ExpressionBody: not null, ReturnType: null } ||
		    ExpectLambda(shape, values, index, ResolveAnnotations(lambda)) is not { } target)
			return 0;
		
		var natural = Ask(() => ResolveIn(lambda.Context, () =>
			ResolveLambda(lambda.Syntax, target, false, true, shape.Open)).Type);
		
		return !natural.HasErrors && natural.Value is FunctionGroupType { Functions: [var function] }
			? LiteralDistance(function.Signature.ReturnType, target.ReturnType)
			: 0;
	}
	
	private static int LiteralDistance(TypeSymbol natural, TypeSymbol chosen) => (natural, chosen) switch
	{
		_ when natural == chosen => 0,
		(NamedTypeSymbol n, NamedTypeSymbol c) when n.Definition == c.Definition =>
			n.TypeArguments.Zip(c.TypeArguments, LiteralDistance).Aggregate(0, AddCosts),
		(ArrayType n, ArrayType c) when n.Length == c.Length && n.LengthParameter == c.LengthParameter =>
			LiteralDistance(n.ElementType, c.ElementType),
		_ => FindLiteralType(natural)?.MaterializationCost(chosen, MaterializationMode.Overload) ?? int.MaxValue
	};
	
	private static UntypedType? FindLiteralType(TypeSymbol type) => type switch
	{
		IntegerType => UntypedIntegerType.Instance,
		FloatType => UntypedFloatType.Instance,
		StringType => UntypedStringType.Instance,
		PointerType => UntypedNullType.Instance,
		_ => null
	};
	
	private static int AddCosts(int first, int second) =>
		first == int.MaxValue || second == int.MaxValue ? int.MaxValue : first + second;
}