using System.Diagnostics.CodeAnalysis;
using Celvi.Core.Collections;
using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private enum Route
	{
		None,
		Direct,
		Place,
		Fallback,
		Convert,
		Call,
		Erase,
		Template,
		Arms,
		Pass
	}
	
	private sealed class Fit(Route route, int cost, Conversion? conversion = null)
	{
		public static Fit None { get; } = new(Route.None, int.MaxValue);
		public static Fit Same { get; } = new(Route.Direct, 0);
		
		public Route Route { get; } = cost == int.MaxValue ? Route.None : route;
		public int Cost { get; } = cost;
		public Conversion? Conversion { get; } = conversion;
		public TypeSymbol? Settled { get; init; }
		public Fit? Inner { get; init; }
		public bool Works => Route != Route.None;
	}
	
	private Fit FindConversion(IResolvedExpressionNode value, TypeSymbol target)
	{
		if (FindOpenAddress(value) is { } address && FindOpenConversion(address, target) is { } open)
			return open;
		
		if (value is ResolvedCaseNameExpressionNode caseName)
			return FindCaseConversion(caseName, target);
		
		if (value.Type == target)
			return Fit.Same;
		
		if (value.Type is UntypedType)
			return FindLiteralConversion(value, target);
		
		if (AsPlace(value) is var place && place != value && !CanConvertToDyn(value.Type, target))
			return FindConversion(place, target) is { Works: true } inner
				? new(Route.Place, inner.Cost + 1, inner.Conversion) { Inner = inner }
				: Fit.None;
		
		if (FindConversion(value.Type, target) is { Works: true } typed)
			return typed;
		
		return IsStored(value) && IsWritablePlace(value) && FindLendingConversion(value, target) is { } lending
			? new(Route.Call, lending.Cost, lending)
			: Fit.None;
	}
	
	private Fit FindConversion(TypeSymbol source, TypeSymbol target)
	{
		if (source == target)
			return Fit.Same;
		
		if (_conversionTable.FindImplicit(source, target) is { } native)
			return new(Route.Convert, native.Cost, native);
		
		if (CanConvertToDyn(source, target))
			return new(Route.Erase, 1);
		
		if (target is FStrType && source == NativeSymbols.Str)
			return new(Route.Template, 1);
		
		return FindUserConversion(source, null, ParameterMode.Value, target) is { } declared
			? new(Route.Call, declared.Cost, declared)
			: Fit.None;
	}
	
	private Fit FindCaseConversion(ResolvedCaseNameExpressionNode caseName, TypeSymbol target)
	{
		if (target is EnumSymbol enumType && ChooseCase(enumType, caseName) != CaseChoice.Symbol)
			return new(Route.Direct, IsViableCase(enumType, caseName) ? 0 : 1) { Settled = target };
		
		return caseName.Symbol is not null &&
		       FindConversion(Ask(() => GetFallback(caseName)).Value, target) is { Works: true } inner
			? new(Route.Fallback, inner.Cost, inner.Conversion) { Inner = inner }
			: Fit.None;
	}
	
	private Fit FindLiteralConversion(IResolvedExpressionNode value, TypeSymbol target)
	{
		if (FindLiteralCost(value, target) is var cost and < int.MaxValue)
			return new(Route.Direct, cost) { Settled = target };
		
		if (target is FStrType && value is ResolvedMetadataExpressionNode { Type: UntypedStringType })
			return new(Route.Template, 2) { Settled = NativeSymbols.Str };
		
		if (GetDefaultType(value) is var type && CanConvertToDyn(type, target))
			return new(Route.Erase, 1) { Settled = type };
		
		if (target is DynType dyn && value is ResolvedLiteralExpressionNode literal &&
		    FindLiteralConformer(literal, dyn) is { } conformer)
			return new(Route.Erase, 2 + FindLiteralCost(literal, conformer)) { Settled = conformer };
		
		if (FindUserConversion(value, target) is { } declared)
			return new(Route.Call, declared.Cost, declared) { Settled = declared.From };
		
		return value is ResolvedMatchExpressionNode match
			? new(Route.Arms, match.Arms.Max(arm => FindConversion(arm.Value, target).Cost))
			: Fit.None;
	}
	
	private int FindLiteralCost(IResolvedExpressionNode value, TypeSymbol target) => value switch
	{
		ResolvedMatchExpressionNode { Type: UntypedType and not NeverType } match => FindResults(match)
			.Where(static result => result is not ResolvedMatchExpressionNode { Type: UntypedType })
			.Max(result => FindLiteralCost(result, target)),
		ResolvedFunctionGroupExpressionNode { Group: var group } => target is FunctionType type &&
		                                                            FindFunction(group, type) is { } function
			? (function.Symbol.IsExternal == type.IsExternal ? 0 : 1) +
			  (FunctionGroupType.Matches(function, type) ? 0 : 1)
			: int.MaxValue,
		ResolvedLiteralExpressionNode literal when !LiteralFits(literal, target) => int.MaxValue,
		ResolvedInterpolatedStringExpressionNode template when target is FStrType fstr &&
		                                                       !HolesConform(template, fstr) => int.MaxValue,
		ResolvedMetadataExpressionNode when target is not (IntegerType or StringType) => int.MaxValue,
		{ Type: UntypedType untyped } => untyped.MaterializationCost(target, MaterializationMode.Overload),
		_ => int.MaxValue
	};
	
	private bool LiteralFits(ResolvedLiteralExpressionNode literal, TypeSymbol target) => (literal.Type, target) switch
	{
		(UntypedIntegerType, IntegerType type) => IntegerValueIn(literal, type) is not null,
		(UntypedIntegerType, FloatType type) => IsExactInFloat(DefaultIntegerValue(literal), type),
		(UntypedFloatType, FloatType type) => FitsInFloat(literal.Value!, type),
		_ => true
	};
	
	private Fit FindArgumentConversion(IResolvedExpressionNode arg, TypeSymbol target, ParameterMode mode)
	{
		if (mode != ParameterMode.Mut)
			return arg is not ResolvedMutArgumentExpressionNode lent ? FindConversion(arg, target)
				: FindLendingConversion(lent.Place, target) is { } lending ? new(Route.Call, lending.Cost, lending)
				: Fit.None;
		
		if (AsMutArgument(arg) is not { Place: var place } argument || GetMutTarget(target, mode) is not { } declared)
			return Fit.None;
		
		if (FindOpenPlace(place) is { } open)
			return new(Route.Pass, MatchOpenPlace(open, declared));
		
		if (IsMutPlaceOf(place, declared))
			return new(Route.Pass, place.Type == declared ? 0 : 1);
		
		return FindUserConversion(argument, declared) is { } conversion
			? new(Route.Call, conversion.Cost, conversion)
			: Fit.None;
	}
	
	private IResolvedExpressionNode Convert(IResolvedExpressionNode value, TypeSymbol target, Fit fit)
	{
		if (fit.Settled is { } type)
			value = MaterializeExpression(value, type);
		
		return fit.Route switch
		{
			Route.Place => Convert(AsPlace(value), target, fit.Inner!),
			Route.Fallback => Convert(MaterializeExpression(value, target), target, fit.Inner!),
			Route.Convert => new ResolvedConversionExpressionNode(value, fit.Conversion!, value.Syntax),
			Route.Call => ApplyUserConversion(value, (FunctionConversion)fit.Conversion!),
			Route.Erase => ConvertToDyn(value, target),
			Route.Template => CreateTextTemplate(value, (FStrType)target),
			Route.Arms => CoerceMatch((ResolvedMatchExpressionNode)value, target),
			Route.Pass => ApplyMutArgument(AsMutArgument(value)!, target),
			_ => value
		};
	}
	
	[return: NotNullIfNotNull(nameof(value))]
	private IResolvedExpressionNode? CoerceToType(IResolvedExpressionNode? value, TypeSymbol target)
	{
		if (value is null || value.Type == target)
			return value;
		
		RecordAddressUse(value, target);
		if (IsInvalid(value) || IsInvalid(target))
			return new ResolvedConversionExpressionNode(value, new IdentityConversion(target), value.Syntax);
		
		return FindConversion(value, target) is { Works: true } fit
			? Convert(value, target, fit)
			: ReportMismatch(value, target);
	}
	
	private IResolvedExpressionNode ReportMismatch(IResolvedExpressionNode value, TypeSymbol target)
	{
		if (value.Type is UntypedType && MaterializeExpression(value, target) is var settled && settled != value)
			return CoerceToType(settled, target);
		
		value = AsPlace(value);
		if (value is ResolvedMatchExpressionNode { Type: UntypedType } match)
			return CoerceMatch(match, target);
		
		if (value is ResolvedFunctionGroupExpressionNode group)
			return ReportFunctionMismatch(group, target);
		
		if (value.Type is ClosureType && target is FunctionType)
			return Retain(value, Error(value.Syntax, $"Cannot convert a lambda with captures to '{target.Name}'",
				target));
		
		if (HoldsDistinctClosures([value.Type, target]))
			return Retain(value, Error(value.Syntax, "Cannot convert between different lambdas", target));
		
		if (TypePool.ContainsInvalid(value.Type) || TypePool.ContainsInvalid(target))
			return new ResolvedInvalidExpressionNode(value.Syntax, target);
		
		if (value is ResolvedLiteralExpressionNode { Type: UntypedIntegerType untyped, Value: BigInteger number } &&
		    target is IntegerType { IsSigned: var isSigned } && !(untyped.IsUnsigned && isSigned))
			return Retain(value, Error(value.Syntax, number == _integerBound
				? IntegerTooLarge
				: $"'{number}' doesn't fit in '{target.Name}'", target));
		
		if (DescribeLiteralMismatch(value, target) is { } literalMismatch)
			return Retain(value, Error(value.Syntax, literalMismatch, target));
		
		var from = DiagnosticReporter.DescribeType(value.Type);
		return Retain(value, Error(value.Syntax, new Diagnostic(DiagnosticSeverity.Error,
			value.Syntax.SourceLocation, $"Cannot convert type '{from}' to '{DiagnosticReporter.DescribeType(target)}'")
		{
			Fixes = FitsByAddress(value, target)
				? [DiagnosticFix.Insert("Add '@'", value.Syntax.SourceLocation, "@")]
				: []
		}, target));
	}
	
	private bool FitsByAddress(IResolvedExpressionNode source, TypeSymbol target)
	{
		if (target is not PointerType pointer || !CanTakeAddress(source, pointer.IsReadOnly))
			return false;
		
		var address = _typePool.GetPointerType(source.Type, pointer.IsReadOnly);
		return address == target || CanConvertToDyn(address, target) || CouldBecome(source, pointer.BaseType) ||
		       CouldStillBecome(source, pointer.BaseType) ||
		       source.Syntax is ArrayExpressionNode array && CanResolveAs(array, pointer.BaseType);
	}
	
	private bool CanTakeAddress(IResolvedExpressionNode place, bool isReadOnly) => HasAddress(place)
		? isReadOnly || IsWritablePlace(place)
		: isReadOnly && IsSimpleTemporary(place);
	
	private static bool IsSimpleTemporary(IResolvedExpressionNode value) =>
		!IsInvalid(value) && value is not ResolvedCaseNameExpressionNode && IsTemporary(value) &&
		value.Syntax is LiteralExpressionNode or ArrayExpressionNode or CallExpressionNode or AccessExpressionNode
			or IndexerExpressionNode or VarExpressionNode;
	
	private DiagnosticFix? AddAddresses(IResolvedExpressionNode[] args, IEnumerable<ICallable> candidates,
		Func<IResolvedExpressionNode[], bool> succeeds)
	{
		foreach (var candidate in candidates)
		{
			var missing = Enumerable.Range(0, Math.Min(args.Length, candidate.ParameterTypes.Length))
				.Where(i => candidate.ParameterTypes[i] is PointerType pointer && args[i].Type is not PointerType &&
				            CanTakeAddress(args[i], pointer.IsReadOnly))
				.ToHashSet();
			
			if (missing.Count > 0 && succeeds([
				    ..args.Select((arg, i) => missing.Contains(i) ? TakeAddress(arg, arg.Syntax) : arg)
			    ]))
				return new("Add '@'",
					missing.Order().Select(i => new TextEdit(args[i].Syntax.SourceLocation.Start, "@")).ToArray());
		}
		
		return null;
	}
	
	private IntegerType? SmallestFittingType(BigInteger value) =>
		new[] { NativeSymbols.Int32, NativeSymbols.Int64, NativeSymbols.Int128 }
			.FirstOrDefault(type => _arithmetic.Fits(value, type));
	
	private static bool IsMixedSignComparison(TokenType op, TypeSymbol left, TypeSymbol right) =>
		op is TokenType.OpLess or TokenType.OpLessEqual or TokenType.OpGreater or TokenType.OpGreaterEqual
			or TokenType.OpEqualEqual or TokenType.OpBangEqual &&
		left is IntegerType { IsSigned: var leftSigned } && right is IntegerType { IsSigned: var rightSigned } &&
		leftSigned != rightSigned;
	
	private static bool IsShiftOrRotate(TokenType op) => op is TokenType.OpLessLess or TokenType.OpLessLessEqual
		or TokenType.OpGreaterGreater or TokenType.OpGreaterGreaterEqual or TokenType.OpLessLessLess
		or TokenType.OpLessLessLessEqual or TokenType.OpGreaterGreaterGreater or TokenType.OpGreaterGreaterGreaterEqual;
	
	private Diagnostic? FindShiftRangeError(TokenType op, TypeSymbol valueType, IResolvedExpressionNode amount)
	{
		var isShift = op is TokenType.OpLessLess or TokenType.OpLessLessEqual or TokenType.OpGreaterGreater
			or TokenType.OpGreaterGreaterEqual;
		
		if (!isShift || _evaluator.Evaluate(amount) is not IntegerConstant { Value: var value })
			return null;
		
		var bits = CountBits(valueType);
		if (value >= 0 && value < bits)
			return null;
		
		return new Diagnostic(DiagnosticSeverity.Error, amount.Syntax.SourceLocation,
			$"Shift amount {value} is out of range for '{valueType.Name}'")
		{
			Hints = [$"'{valueType.Name}' has {bits} bits"]
		};
	}
	
	private (IntegerType Signed, IntegerType Unsigned)? FindLossyMixedSign(TypeSymbol left, TypeSymbol right)
	{
		if (left is not IntegerType a || right is not IntegerType b || a.IsSigned == b.IsSigned)
			return null;
		
		var (signedType, unsignedType) = a.IsSigned ? (a, b) : (b, a);
		return _conversionTable.FindImplicit(unsignedType, signedType) is null ? (signedType, unsignedType) : null;
	}
	
	private IntegerType? FindMixedSignType(IntegerType signedType, IntegerType unsignedType)
	{
		if (signedType.Kind == PrimitiveTypeKind.IntSize || unsignedType.Kind == PrimitiveTypeKind.UIntSize)
			return null;
		
		var bits = Math.Max(CountBits(signedType), CountBits(unsignedType) + 1);
		return NativeSymbols.PureIntegerTypes.FirstOrDefault(type =>
			type.IsSigned && type.Kind != PrimitiveTypeKind.IntSize && CountBits(type) >= bits);
	}
	
	private TypeSymbol? UnifyTypes(IList<IResolvedExpressionNode> values)
	{
		if (values.Count == 0)
			return NativeSymbols.Never;
		
		// Materialize untyped integer values left to right
		for (var i = 0; i < values.Count - 1; i++)
		{
			values[i] = MaterializeWithPeer(values[i], values[i + 1].Type);
			values[i + 1] = MaterializeWithPeer(values[i + 1], values[i].Type);
		}
		
		// Propagate materialized values back right to left
		for (var i = values.Count - 1; i > 0; i--)
		{
			values[i] = MaterializeWithPeer(values[i], values[i - 1].Type);
			values[i - 1] = MaterializeWithPeer(values[i - 1], values[i].Type);
		}
		
		for (var i = 0; i < values.Count; i++)
			values[i] = MaterializeAsDefault(values[i]);
		
		TypeSymbol? commonType = values[0].Type;
		for (var i = 1; i < values.Count && commonType is not null; i++)
			commonType = FindCommonType(commonType, values[i].Type);
		
		return commonType;
	}
	
	private TypeSymbol? FindCommonType(TypeSymbol a, TypeSymbol b)
	{
		if (a == b || b is NeverType)
			return a;
		
		if (a is NeverType)
			return b;
		
		if (AnyInvalid(a, b))
			return NativeSymbols.Invalid;
		
		if (a is FunctionType { Shared: { } shared } && b is FunctionType { Shared: { } other } && shared == other)
			return shared;
		
		if (_conversionTable.FindImplicit(a, b) is not null)
			return b;
		
		if (_conversionTable.FindImplicit(b, a) is not null)
			return a;
		
		return null;
	}
	
	private static IResolvedExpressionNode AsPlace(IResolvedExpressionNode node) =>
		node is ResolvedFunctionCallExpressionNode { PlaceOperator: not null, Type: PointerType }
			? ReadThrough(node)
			: node;
	
	private static ResolvedUnaryOpExpressionNode ReadThrough(IResolvedExpressionNode pointer) =>
		new(pointer, new NativeImpl(TokenType.OpStar, ((PointerType)pointer.Type).BaseType), pointer.Syntax);
	
	private ResolvedImplicitAddressExpressionNode TakeImplicitAddress(IResolvedExpressionNode place) =>
		new(place, _typePool.GetPointerType(place.Type, true), place.Syntax);
	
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
}