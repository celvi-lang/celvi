using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantArithmetic
{
	public Constant? Convert(Constant value, Conversion conversion) => (conversion, value) switch
	{
		(IdentityConversion, _) => value,
		(IntegerConversion c, IntegerConstant integer) => ConvertInteger(integer.Value, (IntegerStorageType)c.To),
		(FloatConversion { To: FloatType to }, FloatConstant number) => ToFloat(to, number.Value),
		(FloatConversion { To: FloatType to }, IntegerConstant integer) =>
			new FloatConstant(to, RoundToFloat(integer.Value, to)),
		(FloatConversion { To: IntegerType to }, FloatConstant number) => wraps || FitsTruncated(number.Value, to)
			? new IntegerConstant(to, Saturate(number.Value, to))
			: null,
		(NativeConversion { To: PointerType or StringType } c, NullConstant or IntegerConstant { Value.IsZero: true })
			=> new NullConstant(c.To),
		(NativeConversion { To: IntegerType } c, NullConstant) => new IntegerConstant(c.To, BigInteger.Zero),
		(NativeConversion { To: IntegerType } c, BoolConstant flag) =>
			new IntegerConstant(c.To, flag.Value ? BigInteger.One : BigInteger.Zero),
		(FreeConversion c, NullConstant) => new NullConstant(c.To),
		({ To: PointerType to }, ReferenceConstant pointer) => ConvertPointer(pointer, to),
		(FreeConversion { From: FunctionType } c, FunctionConstant function) =>
			new FunctionConstant(function.Function, c.To),
		(EnumConversion { To: IntegerType to }, _) when GetTag(value) is { } tag => ConvertInteger(tag, to),
		(EnumConversion { To: EnumSymbol { IsExternal: true } enumType }, IntegerConstant integer) =>
			ConvertInteger(integer.Value, typePool.GetTagType(enumType)) is { Value: var tag }
				? (Constant?)FindTaggedCase(enumType, tag) ?? new EnumTagConstant(enumType, tag)
				: null,
		(EnumConversion { To: EnumSymbol enumType }, IntegerConstant integer) =>
			FindTaggedCase(enumType, integer.Value),
		(MatchConversion { To: EnumSymbol enumType }, _) => ToMatchEnum(enumType, value),
		(MatchConversion { From: EnumSymbol enumType } c, _) => FromMatchEnum(enumType, c.To, value),
		_ => null
	};
	
	private IntegerConstant? ConvertInteger(BigInteger value, IntegerStorageType type) =>
		ToInteger(type, Check(value, type));
	
	private static ReferenceConstant? ConvertPointer(ReferenceConstant pointer, PointerType type) =>
		(pointer.Type as PointerType)?.BaseType switch
		{
			var from when from == type.BaseType => new(type, pointer.Place),
			ArrayType { ElementType: var element } when element == type.BaseType =>
				new(type, pointer.Place.Then(new ElementStep(BigInteger.Zero))),
			_ => null
		};
	
	private static double RoundToFloat(BigInteger value, FloatType type)
	{
		var precision = type == NativeSymbols.Float32 ? 24 : 53;
		var magnitude = BigInteger.Abs(value);
		var excess = Math.Max((int)magnitude.GetBitLength() - precision, 0);
		var kept = magnitude >> excess;
		var doubled = (magnitude - (kept << excess)) * 2;
		var unit = BigInteger.One << excess;
		if (doubled > unit || doubled == unit && !kept.IsEven)
			kept += 1;
		
		var result = Math.ScaleB((double)kept, excess);
		return ToFloat(type, value.Sign < 0 ? -result : result).Value;
	}
	
	private BigInteger Saturate(double value, IntegerType type)
	{
		if (double.IsNaN(value))
			return BigInteger.Zero;
		
		var (min, max) = GetLimits(type);
		if (double.IsInfinity(value))
			return value > 0 ? max : min;
		
		return BigInteger.Clamp(new BigInteger(value), min, max);
	}
	
	private EnumConstant? FindTaggedCase(EnumSymbol enumType, BigInteger tag) =>
		typePool.FindCase(enumType, tag) is { } enumCase ? new EnumConstant(enumType, enumCase, []) : null;
	
	private Constant? ToMatchEnum(EnumSymbol enumType, Constant value) => FindHolder(enumType, value) switch
	{
		null => null,
		{ Fields.IsEmpty: false } enumCase => new EnumConstant(enumType, enumCase, [value]),
		_ => GetMatchValue(value) is { } listed ? new EnumTagConstant(enumType, listed) : null
	};
	
	private Constant? FromMatchEnum(EnumSymbol enumType, TypeSymbol matchedType, Constant value) => value switch
	{
		EnumConstant { Payload: [var payload] } => payload,
		EnumConstant constant => typePool.GetMatchValues(enumType, constant.Case) is [var first, ..]
			? ToMatched(matchedType, first)
			: null,
		EnumTagConstant constant => ToMatched(matchedType, constant.Tag),
		ZeroConstant => Constant.Zero(matchedType),
		_ => null
	};
	
	private static Constant ToMatched(TypeSymbol type, BigInteger value) => type switch
	{
		IntegerStorageType => new IntegerConstant(type, value),
		_ when type == NativeSymbols.Bool => BoolConstant.From(!value.IsZero),
		_ => new NullConstant(type)
	};
	
	public EnumConstant? BuildCase(TypeSymbol type, EnumCaseSymbol enumCase, ImmutableArray<Constant> payload) =>
		type is EnumSymbol { IsMatch: true } enumType && payload is [var value] && !CanHold(enumType, enumCase, value)
			? null
			: new(type, enumCase, payload);
	
	public bool CanHold(EnumSymbol enumType, EnumCaseSymbol enumCase, Constant value) =>
		FindHolder(enumType, value)?.Index == enumCase.Index;
	
	private EnumCaseSymbol? FindHolder(EnumSymbol enumType, Constant value) => GetMatchValue(value) is { } listed
		? typePool.FindCase(enumType, listed)
		: TypePool.GetElseCase(enumType);
	
	public BigInteger? GetTag(Constant constant) => constant switch
	{
		EnumConstant { Type: EnumSymbol enumType } value => typePool.GetCaseValue(enumType, value.Case),
		EnumTagConstant { Type: EnumSymbol { IsMatch: true } enumType } value =>
			typePool.FindCase(enumType, value.Tag)?.Index,
		EnumTagConstant value => value.Tag,
		ZeroConstant { Type: EnumSymbol { IsMatch: true } enumType } =>
			typePool.FindCase(enumType, BigInteger.Zero)?.Index,
		ZeroConstant { Type: EnumSymbol } => BigInteger.Zero,
		_ => null
	};
	
	public static BigInteger? GetMatchValue(Constant constant) => constant switch
	{
		IntegerConstant integer => integer.Value,
		BoolConstant flag => flag.Value ? BigInteger.One : BigInteger.Zero,
		NullConstant or ZeroConstant => BigInteger.Zero,
		_ => null
	};
}