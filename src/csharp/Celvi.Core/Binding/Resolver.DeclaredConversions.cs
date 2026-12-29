using System.Numerics;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private const int UserConversionCost = 100;
	private const int HoleCost = 100 * UserConversionCost;
	
	private FunctionConversion? FindUserConversion(IResolvedExpressionNode source, TypeSymbol target,
		bool isExplicit = false)
	{
		var (value, use) = source switch
		{
			ResolvedMutArgumentExpressionNode argument => (AsPlace(argument.Place), ParameterMode.Mut),
			ResolvedOwnExpressionNode owned => (AsPlace(owned.Value), ParameterMode.Value),
			_ => (AsPlace(source), ParameterMode.Value)
		};
		
		return IsInvalid(value)
			? null
			: FindUserConversion(value.Type, value, use, target, isExplicit);
	}
	
	private FunctionConversion? FindUserConversion(TypeSymbol type, IResolvedExpressionNode? value, ParameterMode use,
		TypeSymbol target, bool isExplicit = false)
	{
		if (IsInvalid(type) || IsInvalid(target))
			return null;
		
		var outward = FindOutwardConversions(type, use, target, isExplicit);
		var inward = use == ParameterMode.Mut ? [] : GetInwardConversions(target);
		if (outward.Count == 0 && inward.Count == 0)
			return null;
		
		List<(FunctionInfo Info, int Cost)> candidates =
		[
			..outward.Select(static info => (Info: info, Cost: 0)),
			..inward
				.Where(static info => info.Signature.GetMode(0) != ParameterMode.Mut)
				.Select(info => InferConversion(info, type, value as ResolvedLiteralExpressionNode))
				.OfType<FunctionInfo>()
				.Select(info => (Info: info, Cost: MatchConversionSource(type, value, info)))
				.Where(static candidate => candidate.Cost < int.MaxValue)
		];
		
		if (candidates.Count == 0)
			return null;
		
		var cheapest = candidates.Min(static candidate => candidate.Cost);
		var best = candidates.Where(candidate => candidate.Cost == cheapest).ToList();
		return new FunctionConversion(best[0].Info, isExplicit ? ConversionKind.Explicit : ConversionKind.Implicit,
			UserConversionCost + cheapest)
		{
			IsAmbiguous = best.Count > 1
		};
	}
	
	private TypeSymbol ToConversionSource(FunctionInfo info, TypeSymbol type) =>
		type is PointerType { IsReadOnly: false } pointer &&
		info.Signature.GetDeclaredType(0) is PointerType { IsReadOnly: true }
			? _typePool.GetPointerType(pointer.BaseType, true)
			: type;
	
	private int MatchConversionSource(TypeSymbol type, IResolvedExpressionNode? value, FunctionInfo info)
	{
		var parameter = info.Signature.ParameterTypes[0];
		if (type == parameter)
			return 0;
		
		if (ToConversionSource(info, type) == parameter)
			return 1;
		
		return value?.Type is UntypedType ? FindLiteralCost(value, parameter) : int.MaxValue;
	}
	
	private List<FunctionInfo> FindOutwardConversions(TypeSymbol type, ParameterMode use, TypeSymbol target,
		bool isExplicit) => FindOutwardConversions(type, use, isExplicit,
		result => result == target);
	
	private List<FunctionInfo> FindOutwardConversions(TypeSymbol type, ParameterMode use, bool isExplicit,
		Func<TypeSymbol, bool> produces)
	{
		if (type is UntypedType)
			return [];
		
		IReadOnlyList<MethodSymbol> declared = isExplicit
			? [..GetOperators(type, TokenType.KeywordAs), ..GetOperators(type, TokenType.KeywordNew)]
			: GetOperators(type, TokenType.KeywordAs);
		
		if (declared.Count == 0)
			return [];
		
		var matching = declared
			.Where(method => method.Function.Kind == FunctionKind.Method && CanAccess(type, method.Function))
			.Select(method => GetFunctionInfo(method, type))
			.Where(info => info.Signature.ParameterTypes.Length == 1 && produces(info.Signature.ReturnType))
			.ToList();
		
		ParameterMode[] modes = use == ParameterMode.Mut
			? [ParameterMode.Mut]
			: [ParameterMode.Value, ParameterMode.Imm];
		
		return modes
			.Select(mode => matching.Where(info => info.Signature.GetMode(0) == mode).ToList())
			.FirstOrDefault(static infos => infos.Count > 0) ?? [];
	}
	
	private IEnumerable<ArrayType> FindConvertibleArrays(TypeSymbol target, BigInteger length)
	{
		var conversions = _typePool.MemberBlocks
			.Where(block => block.Target is ArrayType && IsActive(block.Impl))
			.SelectMany(static block => block.Impl.Functions.Select(method => (block.Impl, Method: method)))
			.Where(static entry => entry.Method.Function is
				{ Operator: TokenType.KeywordAs, Kind: FunctionKind.Method });
		
		foreach (var (impl, method) in conversions)
		{
			var signature = _typePool.GetSignature(method.Function).Signature;
			var variables = new OrderedSet<TypeParameterSymbol>(impl.TypeParameters);
			var bindings = new Dictionary<TypeParameterSymbol, TypeSymbol>();
			if (_typePool.TryUnify(signature.ReturnType, target, variables, bindings) &&
			    _typePool.Substitute(signature.GetDeclaredType(0), bindings) is ArrayType source &&
			    (source.LengthParameter is not null || source.Length == length) &&
			    !TypePool.FindTypeParameters(source.ElementType).Intersect(variables).Any() &&
			    _typePool.GetArrayType(source.ElementType, length) is var array &&
			    (FindOutwardConversions(array, ParameterMode.Value, target, false).Count > 0 ||
			     FindWritableViews(array, target).Any()))
				yield return array;
		}
	}
	
	private IReadOnlyList<FunctionInfo> GetInwardConversions(TypeSymbol target)
	{
		if (target is UntypedType or NamedTypeSymbol { IsGenericDefinition: true } ||
		    GetOperators(target, TokenType.KeywordAs) is not { Count: > 0 } declared)
			return [];
		
		return
		[
			..declared
				.Where(method => method.Function.Kind == FunctionKind.Free && CanAccess(target, method.Function))
				.Select(method => GetFunctionInfo(method, target))
				.Where(info => info.Signature.ParameterTypes.Length == 1 && info.Signature.ReturnType == target)
		];
	}
	
	private ResolutionSet AddConversions(ResolutionSet constructors, ConversionCallable[] conversions,
		IResolvedExpressionNode[] args, TypeSymbol? target)
	{
		var declared = Add(conversions.Where(static conversion => conversion.Info.Symbol.Kind != FunctionKind.Free));
		return declared.IsAmbiguous || declared.HasResult && declared[0].Callable is not ConversionCallable
			? declared
			: Add(conversions);
		
		ResolutionSet Add(IEnumerable<ConversionCallable> added) => added.ToArray() is [_, ..] rated
			? Rank([..constructors.All, ..rated.Select(conversion => Rate(conversion, args, target))])
			: constructors;
	}
	
	private ConversionCallable[] FindConversionCallables(IReadOnlyList<IResolvedExpressionNode> args,
		TypeSymbol target)
	{
		if (args is not [var arg] || IsInvalid(arg) || IsInvalid(target))
			return [];
		
		if (target is NamedTypeSymbol { IsGenericDefinition: true } definition)
			return arg is ResolvedMutArgumentExpressionNode
				? []
				:
				[
					..FindOutwardConversions(AsPlace(arg is ResolvedOwnExpressionNode own ? own.Value : arg).Type,
							ParameterMode.Value, true,
							result => result != definition && result.OriginalDefinition == definition)
						.Select(static info => new ConversionCallable(info, info.Signature.ReturnType))
				];
		
		if (arg is ResolvedMutArgumentExpressionNode argument)
			return
			[
				..GetInwardConversions(target)
					.Where(static info => info.Signature.GetMode(0) == ParameterMode.Mut)
					.Select(info => InferConversion(info, AsPlace(argument.Place).Type, null))
					.OfType<FunctionInfo>()
					.Concat(FindWritableViews(AsPlace(argument.Place).Type, target))
					.Select(info => new ConversionCallable(info, target))
			];
		
		var value = AsPlace(arg is ResolvedOwnExpressionNode owned ? owned.Value : arg);
		
		return
		[
			..FindOutwardConversions(value.Type, ParameterMode.Value, target, true)
				.Concat(GetInwardConversions(target)
					.Select(info => InferConversion(info, value.Type, value as ResolvedLiteralExpressionNode))
					.OfType<FunctionInfo>())
				.Select(info => new ConversionCallable(info, target))
		];
	}
	
	private IResolvedExpressionNode ApplyUserConversion(IResolvedExpressionNode source, FunctionConversion conversion,
		IExpressionNode? syntax = null)
	{
		if (conversion.Function.Signature.GetMode(0) == ParameterMode.Mut && AsMutArgument(source) is { } lent)
			source = lent;
		
		if (!conversion.IsAmbiguous)
			return CallConversion(conversion.Function, source, syntax ?? source.Syntax);
		
		var from = AsPlace(source is ResolvedMutArgumentExpressionNode argument ? argument.Place : source).Type;
		return Error(syntax ?? source.Syntax, $"Conversion from '{from.Name}' to '{conversion.To.Name}' is ambiguous",
			conversion.To);
	}
	
	private static bool PassesOwnParameter(IResolvedExpressionNode source, FunctionInfo info) => source switch
	{
		ResolvedOwnExpressionNode owned => PassesOwnParameter(owned.Value, info),
		ResolvedMutArgumentExpressionNode argument => PassesOwnParameter(argument.Place, info),
		ResolvedVarExpressionNode { Symbol: ParameterSymbol parameter } => info.Symbol.Parameters.Contains(parameter),
		_ => false
	};
	
	private IResolvedExpressionNode CallConversion(FunctionInfo info, IResolvedExpressionNode source,
		IExpressionNode syntax)
	{
		if (CurrentResolutionContext.ContainingFunction?.Symbol == info.Symbol && PassesOwnParameter(source, info))
			Diagnostics.Add(new(DiagnosticSeverity.Warning, syntax.SourceLocation,
				$"Conversion '{info.Symbol.DeclaredName}' calls itself") { Lint = Lints.SelfConversion });
		
		TrackFunctionUse(info, syntax);
		if (info.Symbol.Kind == FunctionKind.Free)
		{
			var value = source switch
			{
				{ Type: UntypedType } => MaterializeExpression(source, info.Signature.ParameterTypes[0]),
				ResolvedMutArgumentExpressionNode argument =>
					ApplyMutArgument(argument, info.Signature.ParameterTypes[0]),
				ResolvedOwnExpressionNode => source,
				{ Type: PointerType } => CoerceToType(source, info.Signature.ParameterTypes[0]),
				_ => AsPlace(source)
			};
			
			return new ResolvedFunctionCallExpressionNode(info, [value], syntax) { IsConversion = true };
		}
		
		var receiver = source switch
		{
			ResolvedMutArgumentExpressionNode argument => AsPlace(argument.Place),
			ResolvedOwnExpressionNode => source,
			_ => AsPlace(source)
		};
		
		var call = new ResolvedFunctionCallExpressionNode(info, [CreateReceiver(receiver, info)], syntax)
		{
			IsConversion = true
		};
		
		return call;
	}
	
	private FunctionConversion? FindLendingConversion(IResolvedExpressionNode place, TypeSymbol target)
	{
		var type = AsPlace(place).Type;
		if (IsInvalid(type) || IsInvalid(target) || type is UntypedType)
			return null;
		
		var isOpen = FindOpenPlace(AsPlace(place)) is not null;
		var conversions = GetInwardConversions(target)
			.Where(static info => info.Signature.GetMode(0) == ParameterMode.Mut)
			.Select(info => InferConversion(info, type, null))
			.OfType<FunctionInfo>()
			.Where(info => info.Signature.GetDeclaredType(0) is var source &&
			               (source == type || isOpen && HaveSameLength(source, type)))
			.Concat(FindWritableViews(type, target))
			.ToList();
		
		return conversions.Count == 0
			? null
			: new FunctionConversion(conversions[0], ConversionKind.Implicit, UserConversionCost)
			{
				IsAmbiguous = conversions.Count > 1
			};
	}
	
	private IEnumerable<FunctionInfo> FindWritableViews(TypeSymbol type, TypeSymbol target) =>
		target is NamedTypeSymbol or PointerType
			? GetOperators(type, TokenType.KeywordAs)
				.Where(method => method.Function.Kind == FunctionKind.Method && CanAccess(type, method.Function))
				.Select(method => GetFunctionInfo(method, type))
				.Where(info => info.Signature.ParameterTypes.Length == 1 &&
				               info.Signature.GetMode(0) == ParameterMode.Mut && info.Signature.ReturnType == target)
			: [];
	
	private static bool HaveSameShape(TypeSymbol first, TypeSymbol second) => (first, second) switch
	{
		(ArrayType a, ArrayType b) => HaveSameLength(a, b) && HaveSameShape(a.ElementType, b.ElementType),
		_ => first is not ArrayType && second is not ArrayType
	};
	
	private static bool HaveSameLength(TypeSymbol first, TypeSymbol second) =>
		first is ArrayType { LengthParameter: null } a && second is ArrayType { LengthParameter: null } b &&
		a.Length == b.Length;
	
	private IResolvedExpressionNode[] LendForWritableView(IResolvedExpressionNode[] args, TypeSymbol targetType,
		TypeSymbol? target)
	{
		if (args is not [var only] || only is ResolvedMutArgumentExpressionNode || IsInvalid(only))
			return args;
		
		var place = AsPlace(only);
		if (!IsAddressable(place) || !IsWritablePlace(place) || !FindWritableViews(place.Type, targetType).Any() ||
		    ResolveCallable(FindConversionCallables(args, targetType), args, target).HasResult)
			return args;
		
		return
		[
			new ResolvedMutArgumentExpressionNode(MakeWritable(place), _typePool.GetPointerType(place.Type),
				only.Syntax)
		];
	}
}