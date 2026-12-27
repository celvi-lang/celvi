using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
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
	
	private IResolvedExpressionNode PromoteVariadicArgument(IResolvedExpressionNode arg)
	{
		if (arg.Type is UntypedStringType or InterpolatedStringType)
			arg = MaterializeExpression(arg, NativeSymbols.CStr);
		
		if (arg.Type is UntypedType)
			arg = MaterializeAsDefault(arg);
		
		arg = AsPlace(arg);
		switch (arg.Type)
		{
			case NeverType:
				return arg;
			
			case PrimitiveType { Kind: PrimitiveTypeKind.Bool }:
				return new ResolvedConversionExpressionNode(arg, _boolPromotion, arg.Syntax);
			
			case IntegerStorageType type when CountBits(type) < 32:
				return new ResolvedConversionExpressionNode(arg,
					_conversionTable.FindExplicit(type, NativeSymbols.Int32)!,
					arg.Syntax);
			
			case IntegerStorageType type when CountBits(type) <= 64:
				return arg;
			
			case FloatType { Kind: PrimitiveTypeKind.Float32 } type:
				return new ResolvedConversionExpressionNode(arg,
					_conversionTable.FindImplicit(type, NativeSymbols.Float64)!,
					arg.Syntax);
			
			case FloatType { Kind: PrimitiveTypeKind.Float64 }:
				return arg;
			
			case PointerType:
			case PrimitiveType { Kind: PrimitiveTypeKind.CStr }:
			case FunctionType { IsExternal: true }:
				return arg;
			
			case EnumSymbol { IsExternal: true, HasPayload: false } enumType when
				_conversionTable.FindExplicit(enumType, _typePool.GetTagType(enumType)) is { } toTag:
				return PromoteVariadicArgument(new ResolvedConversionExpressionNode(arg, toTag, arg.Syntax));
			
			case EnumSymbol { IsMatch: true } enumType when _typePool.GetMatchedType(enumType) is PointerType matched &&
			                                                _conversionTable.FindExplicit(enumType, matched) is
				                                                { } unwrap:
				return new ResolvedConversionExpressionNode(arg, unwrap, arg.Syntax);
			
			case var type when TypePool.ContainsInvalid(type):
				return arg;
			
			default:
				return Retain(arg, Error(arg.Syntax, $"Cannot pass '{arg.Type.Name}' values to variadic functions",
					NativeSymbols.Invalid));
		}
	}
	
	private uint CountBits(TypeSymbol type) => _arithmetic.CountBits(type);
	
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
	
	private Fit? FindOpenConversion(OpenAddress address, TypeSymbol target)
	{
		var (open, isReadOnly) = address;
		if (target is PointerType pointer)
			return isReadOnly && !pointer.IsReadOnly
				? Fit.None
				: new(Route.Direct, MatchOpenAddress(open, pointer.BaseType));
		
		return FindAddressedArray(open, target) is { } array
			? new(Route.Direct, MatchOpenPlace(open, array) is var cost and < int.MaxValue
				? cost + UserConversionCost
				: int.MaxValue)
			: null;
	}
	
	private OpenAddress? FindOpenAddress(IResolvedExpressionNode arg) => arg switch
	{
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpAt, Type: PointerType pointer } address =>
			FindOpenPlace(address.Operand) is { } open ? new(open, pointer.IsReadOnly) : null,
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { Captured: null } local } =>
			survey?.FindAddress(local),
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { Captured: not null } captured }
		} => survey?.FindAddress(GetCapturedLocal(captured)),
		ResolvedBinaryOpExpressionNode { Operation: PointerOffsetImpl } offset => FindOpenAddress(offset.Left),
		_ => null
	};
	
	private static LocalVariableSymbol GetCapturedLocal(LocalVariableSymbol local)
	{
		while (local.Captured is LocalVariableSymbol captured)
			local = captured;
		
		return local;
	}
	
	private void RecordAddressUse(IResolvedExpressionNode address, TypeSymbol target)
	{
		if (FindOpenAddress(address) is not var (open, _))
			return;
		
		if (target is PointerType { BaseType: var pointee })
		{
			if (pointee != NativeSymbols.Void &&
			    (open.Value is null || open.Lambda is not null || HaveSameShape(open.Value.Type, pointee)))
				RecordPlaceUse(open, FindOpenConformer(open, pointee) ?? pointee);
		}
		else if (FindAddressedArray(open, target) is { } array)
			RecordPlaceUse(open, array);
	}
	
	private ArrayType? FindAddressedArray(OpenLocal open, TypeSymbol target)
	{
		if (open.Value is not { Type: ArrayType { LengthParameter: null } value })
			return null;
		
		var arrays = GetInwardConversions(target)
			.Where(static info => info.Signature.GetMode(0) == ParameterMode.Value)
			.Where(static info => info.Signature.ParameterTypes[0] is PointerType { IsReadOnly: true })
			.Select(static info => ((PointerType)info.Signature.ParameterTypes[0]).BaseType)
			.OfType<ArrayType>()
			.Where(source => source.LengthParameter is not null || source.Length == value.Length)
			.Select(source => _typePool.GetArrayType(source.ElementType, value.Length))
			.ToOrderedSet();
		
		return arrays is [var only] ? only : null;
	}
	
	private int MatchOpenAddress(OpenLocal open, TypeSymbol pointee) =>
		FindOpenConformer(open, pointee) is { } conformer && MatchOpenPlace(open, conformer) is var cost &&
		cost < int.MaxValue
			? cost + 1
			: MatchOpenPlace(open, pointee);
	
	private TypeSymbol? FindOpenConformer(OpenLocal open, TypeSymbol pointee) =>
		pointee is DynType dyn && open.Value is ResolvedLiteralExpressionNode { Type: UntypedType } literal
			? FindLiteralConformer(literal, dyn)
			: null;
	
	private int MatchOpenPlace(OpenLocal open, TypeSymbol target) => open.Value switch
	{
		null => 0,
		_ when open.Lambda is not null => CanResolveAs(open, target) ? 0 : int.MaxValue,
		{ Type: ArrayType type } when type == target => 0,
		{ Type: ArrayType } when target is ArrayType => CanResolveAs(open, target) ? 1 : int.MaxValue,
		var value when !CouldBecome(value, target) => int.MaxValue,
		ResolvedCaseNameExpressionNode or { Type: FunctionGroupType } => 0,
		{ Type: UntypedType untyped } => untyped.MaterializationCost(target, MaterializationMode.Overload),
		_ => 0
	};
	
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
}