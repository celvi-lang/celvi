using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(ArrayExpressionNode node)
	{
		var elementType = ExpectedType switch
		{
			ArrayType array => array.ElementType,
			InvalidType invalid => invalid,
			{ } expected => FindConvertedElementType(expected, node.Values.Length),
			null => null
		};
		
		var visited = new IResolvedExpressionNode?[node.Values.Length];
		for (var i = 0; i < node.Values.Length; i++)
		{
			if (elementType is not null || !IsBareCase(node.Values[i]))
				visited[i] = VisitNode(node.Values[i], elementType);
		}
		
		var peers = visited.OfType<IResolvedExpressionNode>().Select(static value => value.Type).ToList();
		var isOpenRow = survey is not null && node.Values is [_, ..] && visited.All(static value => value is null) &&
		                node.Values.All(IsCaseNameSyntax);
		
		MarkCaseRow(node, isOpenRow);
		if (isOpenRow)
			return new ResolvedArrayExpressionNode(_typePool.GetArrayType(CaseNameType.Instance, node.Values.Length),
				[..node.Values.Select(value => CreateCaseName(GetCaseToken(value)!.Value, value))], node);
		
		var values = node.Values
			.Select((expression, i) => visited[i] ?? VisitCaseName(expression, peers) ??
				VisitNode(expression, FindPeer(expression, peers)))
			.ToList();
		
		if (elementType is null && values.Count == 0)
			Diagnostics.Error(node.SourceLocation, "Cannot infer the type of '[]'");
		else if (elementType is null)
		{
			elementType = UnifyTypes(values) ?? UnifyRows(node, values);
			if (elementType is null && !values.Any(static value => value.Type is InvalidType))
				Diagnostics.Error(node.SourceLocation,
					HoldsDistinctClosures(values.Select(static v => v.Type))
						? "The elements of this array are different lambdas"
						: $"The elements of this array have incompatible types: {JoinTypeNames(values)}");
		}
		
		elementType ??= NativeSymbols.Invalid;
		for (var i = 0; i < values.Count; i++)
			values[i] = CoerceToType(values[i], elementType);
		
		if (elementType is DynType dyn)
			return Error(node, $"Cannot use '{dyn.Name}' by value", type: null);
		
		var type = _typePool.GetArrayType(elementType, node.Values.Length);
		return new ResolvedArrayExpressionNode(type, values, node);
	}
	
	private bool IsBareCase(IExpressionNode node) => node switch
	{
		ArrayExpressionNode { Values: [_, ..] values } => values.All(IsBareCase),
		MatchExpressionNode { Arms: [_, ..] arms } => arms.All(IsBareArm),
		_ => IsCaseNameSyntax(node)
	};
	
	private TypeSymbol? FindPeer(IExpressionNode node, List<TypeSymbol> peers) => node switch
	{
		ArrayExpressionNode { Values.Length: var length } => peers.OfType<ArrayType>()
			.FirstOrDefault(peer => peer.LengthParameter is null && peer.Length == length),
		MatchExpressionNode { Arms: [{ Value: { } value }, ..] } => FindPeer(value, peers),
		_ => GetCaseToken(node) is { } name ? peers.FirstOrDefault(peer => HasCase(peer, name.Text)) : null
	};
	
	private TypeSymbol? UnifyRows(ArrayExpressionNode node, List<IResolvedExpressionNode> values)
	{
		if (!node.Values.All(static value => value is ArrayExpressionNode))
			return null;
		
		TypeSymbol? common = values[0].Type;
		for (var i = 1; i < values.Count && common is not null; i++)
			common = FindCommonRowType(common, values[i].Type);
		
		if (common is null)
			return null;
		
		for (var i = 0; i < values.Count; i++)
		{
			if (values[i].Type != common)
				values[i] = VisitNode(node.Values[i], common);
		}
		
		return common;
	}
	
	private TypeSymbol? FindCommonRowType(TypeSymbol a, TypeSymbol b) =>
		a is ArrayType { LengthParameter: null } left && b is ArrayType { LengthParameter: null } right
			? left.Length == right.Length && FindCommonRowType(left.ElementType, right.ElementType) is { } element
				? _typePool.GetArrayType(element, left.Length)
				: null
			: FindCommonType(a, b);
	
	private TypeSymbol? FindConvertedElementType(TypeSymbol target, int length)
	{
		var elementTypes = GetInwardConversions(target)
			.Where(static info => info.Signature.GetMode(0) != ParameterMode.Mut)
			.Where(info => info.Signature.GetDeclaredType(0) is ArrayType source &&
			               (source.LengthParameter is not null || source.Length == length) &&
			               !TypePool.FindTypeParameters(source.ElementType)
				               .Intersect(GetOpenTypeParameters(info))
				               .Any())
			.Select(static info => ((ArrayType)info.Signature.GetDeclaredType(0)).ElementType)
			.Concat(FindConvertibleArrays(target, length).Select(static array => array.ElementType))
			.ToOrderedSet();
		
		return elementTypes is [var only] ? only : null;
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
	
	private IResolvedExpressionNode? ResolveArrayBuild(CallExpressionNode node, ArrayType array, IExpressionNode maker)
	{
		var function = _typePool.GetFunctionType(false, [NativeSymbols.UIntSize], array.ElementType);
		
		IResolvedExpressionNode value;
		if (maker is LambdaExpressionNode lambda)
			value = ResolveLambda(lambda, function);
		else
		{
			var tried = Ask(() => VisitNode(maker, null));
			if (tried.Value.Type is not (FunctionType or FunctionGroupType or ClosureType))
				return null;
			
			value = Use(tried);
		}
		
		var make = value.Type is ClosureType && _typePool.IsCallableAs(value.Type, function)
			? ResolveCallTarget(value)
			: CoerceToType(value, function);
		
		if (IsInvalid(make))
			return new ResolvedInvalidExpressionNode(node, array);
		
		return new ResolvedArrayBuildExpressionNode(array, make, ResolveLength(array, node), function, node);
	}
	
	private IResolvedExpressionNode ResolveLength(ArrayType array, IExpressionNode syntax)
	{
		if (array.LengthParameter is not { } parameter)
			return MaterializeLiteral(syntax, NativeSymbols.UIntSize, array.Length);
		
		var length = new ResolvedValueParameterExpressionNode(parameter, syntax);
		return length.Type == NativeSymbols.UIntSize || IsInvalid(length)
			? length
			: new ResolvedConversionExpressionNode(length,
				_conversionTable.FindExplicit(length.Type, NativeSymbols.UIntSize)!, syntax);
	}
}