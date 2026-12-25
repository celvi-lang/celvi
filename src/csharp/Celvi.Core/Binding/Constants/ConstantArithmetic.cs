using System.Numerics;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantArithmetic(TypePool typePool, uint pointerBitSize, bool wraps = false)
{
	public const uint MaxScalarValue = 0x10FFFF;
	public const uint FirstSurrogate = 0xD800;
	public const uint LastSurrogate = 0xDFFF;
	
	private readonly Dictionary<IntegerStorageType, (BigInteger Min, BigInteger Max)> _limits = [];
	
	public Constant? Apply(UnaryOperation operation, Constant operand, TypeSymbol type) => (operation, operand) switch
	{
		(UnaryOperation.Identity, _) => operand,
		(UnaryOperation.LogicalNot, BoolConstant flag) => BoolConstant.From(!flag.Value),
		(UnaryOperation.Negation, FloatConstant number) => ToFloat(type, -number.Value),
		(_, IntegerConstant integer) => ToInteger(type, Compute(operation, integer.Value, type as IntegerStorageType)),
		_ => null
	};
	
	public Constant? Apply(BinaryOperation operation, Constant left, Constant right, TypeSymbol type) =>
		(left, right) switch
		{
			(IntegerConstant a, IntegerConstant b) => (Constant?)Compare(operation, a.Value.CompareTo(b.Value)) ??
			                                          ToInteger(type, Compute(operation, a.Value, b.Value,
				                                          type as IntegerStorageType)),
			(FloatConstant a, FloatConstant b) => Compute(operation, a.Value, b.Value) is { } number
				? ToFloat(type, number)
				: Compare(operation, FindOrder(a.Value, b.Value)),
			(BoolConstant a, BoolConstant b) => Apply(operation, a.Value, b.Value),
			(ReferenceConstant a, ReferenceConstant b) => CompareIdentity(operation, a.Place.IsSame(b.Place)),
			(NullConstant, NullConstant) => CompareIdentity(operation, true),
			(ReferenceConstant, NullConstant) or (NullConstant, ReferenceConstant) => CompareIdentity(operation, false),
			_ when GetTag(left) is { } a && GetTag(right) is { } b => CompareIdentity(operation, a == b),
			_ => null
		};
	
	public BigInteger? Compute(UnaryOperation operation, BigInteger operand, IntegerStorageType? type) =>
		operation switch
		{
			UnaryOperation.Identity => operand,
			UnaryOperation.Negation => Check(-operand, type),
			UnaryOperation.BitwiseNot => Wrap(~operand, type),
			_ => null
		};
	
	public BigInteger? Compute(BinaryOperation operation, BigInteger left, BigInteger right,
		IntegerStorageType? type) => operation switch
	{
		BinaryOperation.Addition => Check(left + right, type),
		BinaryOperation.Subtraction => Check(left - right, type),
		BinaryOperation.Multiplication => Check(left * right, type),
		BinaryOperation.Division when !right.IsZero => Check(BigInteger.Divide(left, right), type),
		BinaryOperation.Modulo when !right.IsZero => BigInteger.Remainder(left, right),
		BinaryOperation.WrappingAddition => Wrap(left + right, type),
		BinaryOperation.WrappingSubtraction => Wrap(left - right, type),
		BinaryOperation.WrappingMultiplication => Wrap(left * right, type),
		BinaryOperation.BitwiseAnd => left & right,
		BinaryOperation.BitwiseOr => left | right,
		BinaryOperation.BitwiseXor => left ^ right,
		BinaryOperation.ShiftLeft when type is not null => Wrap(left << LimitShift(right, type), type),
		BinaryOperation.ShiftRight when type is not null => left >> LimitShift(right, type),
		BinaryOperation.RotateLeft when type is not null => RotateLeft(left, right, type),
		BinaryOperation.RotateRight when type is not null => RotateLeft(left, -right, type),
		_ => null
	};
	
	public static double? Compute(BinaryOperation operation, double left, double right) => operation switch
	{
		BinaryOperation.Addition => left + right,
		BinaryOperation.Subtraction => left - right,
		BinaryOperation.Multiplication => left * right,
		BinaryOperation.Division => left / right,
		BinaryOperation.Modulo => left % right,
		_ => null
	};
	
	private static BoolConstant? Apply(BinaryOperation operation, bool left, bool right) => operation switch
	{
		BinaryOperation.Equal => BoolConstant.From(left == right),
		BinaryOperation.NotEqual or BinaryOperation.BitwiseXor => BoolConstant.From(left != right),
		BinaryOperation.BitwiseAnd or BinaryOperation.LogicalAnd => BoolConstant.From(left && right),
		BinaryOperation.BitwiseOr or BinaryOperation.LogicalOr => BoolConstant.From(left || right),
		_ => null
	};
	
	private static int? FindOrder(double left, double right) =>
		double.IsNaN(left) || double.IsNaN(right) ? null : left.CompareTo(right);
	
	private static BoolConstant? Compare(BinaryOperation operation, int? order) => operation switch
	{
		BinaryOperation.Equal => BoolConstant.From(order == 0),
		BinaryOperation.NotEqual => BoolConstant.From(order != 0),
		BinaryOperation.Greater => BoolConstant.From(order > 0),
		BinaryOperation.GreaterEqual => BoolConstant.From(order >= 0),
		BinaryOperation.Less => BoolConstant.From(order < 0),
		BinaryOperation.LessEqual => BoolConstant.From(order <= 0),
		_ => null
	};
	
	private static BoolConstant? CompareIdentity(BinaryOperation operation, bool isSame) => operation switch
	{
		BinaryOperation.Equal => BoolConstant.From(isSame),
		BinaryOperation.NotEqual => BoolConstant.From(!isSame),
		_ => null
	};
	
	private int LimitShift(BigInteger amount, IntegerStorageType type) =>
		amount.Sign < 0 ? (int)CountBits(type) : (int)BigInteger.Min(amount, CountBits(type));
	
	private BigInteger RotateLeft(BigInteger value, BigInteger amount, IntegerStorageType type)
	{
		var bits = (int)CountBits(type);
		var pattern = Modulo(value, BigInteger.One << bits);
		var distance = (int)Modulo(amount, bits);
		return Wrap((pattern << distance) | (pattern >> (bits - distance)), type);
	}
	
	private BigInteger? Check(BigInteger value, IntegerStorageType? type)
	{
		if (type is null || Fits(value, type))
			return value;
		
		return wraps ? Wrap(value, type) : null;
	}
	
	public bool Fits(BigInteger value, IntegerStorageType type)
	{
		if (type is CharType)
			return IsScalarValue(value);
		
		var (min, max) = GetLimits(type);
		return value >= min && value <= max;
	}
	
	public bool FitsTruncated(double value, IntegerStorageType type) =>
		double.IsFinite(value) && Fits(new BigInteger(value), type);
	
	public static bool IsScalarValue(BigInteger value) =>
		value >= 0 && value <= MaxScalarValue && (value < FirstSurrogate || value > LastSurrogate);
	
	public BigInteger Wrap(BigInteger value, IntegerStorageType? type)
	{
		if (type is null)
			return value;
		
		var modulus = BigInteger.One << (int)CountBits(type);
		var result = Modulo(value, modulus);
		return type.IsSigned && result >= modulus >> 1 ? result - modulus : result;
	}
	
	public static BigInteger Modulo(BigInteger value, BigInteger modulus)
	{
		var result = BigInteger.Remainder(value, modulus);
		return result.Sign < 0 ? result + modulus : result;
	}
	
	public (BigInteger Min, BigInteger Max) GetLimits(IntegerStorageType type)
	{
		if (_limits.TryGetValue(type, out var limits))
			return limits;
		
		var bits = (int)CountBits(type);
		var half = BigInteger.One << (bits - 1);
		return _limits[type] = type.IsSigned ? (-half, half - 1) : (BigInteger.Zero, 2 * half - 1);
	}
	
	public uint CountBits(TypeSymbol type) => (uint)typePool.SizeTable.GetSize(type).CountBits(pointerBitSize);
	
	private static IntegerConstant? ToInteger(TypeSymbol type, BigInteger? value) =>
		value is { } number ? new(type, number) : null;
	
	private static FloatConstant ToFloat(TypeSymbol type, double value) =>
		new(type, type == NativeSymbols.Float32 ? (float)value : value);
}