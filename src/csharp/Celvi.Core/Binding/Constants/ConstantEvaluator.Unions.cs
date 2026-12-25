using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	private Constant? BuildUnion(TypeSymbol type, Constant value) => value is ZeroConstant
		? new ZeroConstant(type)
		: ToBytes(value) is { } bytes
			? new UnionConstant(type, bytes)
			: null;
	
	private Constant? ReadUnion(UnionConstant union, TypeSymbol type)
	{
		if (CreateBytes(type) is not { } bytes)
			return null;
		
		union.Bytes.AsSpan(0, Math.Min(bytes.Length, union.Bytes.Length)).CopyTo(bytes);
		return Read(type, bytes);
	}
	
	private UnionConstant? WriteUnion(Constant current, TypeSymbol part, ImmutableArray<PlaceStep> path, Constant value)
	{
		var start = BigInteger.Zero;
		foreach (var step in path)
		{
			if (step is not ElementStep { Position: var index } || part is not ArrayType { ElementType: var element } ||
			    CountBytes(element) is not { } size)
				return null;
			
			start += index * size;
			part = element;
		}
		
		if (ToBytes(value) is not { } written || start + written.Length > MaxBytes)
			return null;
		
		var kept = current is UnionConstant union ? union.Bytes : [];
		var bytes = new byte[Math.Max((int)start + written.Length, kept.Length)];
		Interpreter.StepOver(bytes.Length);
		kept.CopyTo(bytes);
		written.CopyTo(bytes, (int)start);
		return new UnionConstant(current.Type, [..bytes]);
	}
	
	private byte[]? ToBytes(Constant value) =>
		CreateBytes(value.Type) is { } bytes && Write(value, bytes) ? bytes : null;
	
	private byte[]? CreateBytes(TypeSymbol type)
	{
		if (CountBytes(type) is not { } size)
			return null;
		
		Interpreter.StepOver(size);
		return size <= MaxBytes ? new byte[(int)size] : null;
	}
	
	private BigInteger? CountBytes(TypeSymbol type) => type switch
	{
		IntegerStorageType or FloatType or PrimitiveType { Kind: PrimitiveTypeKind.Bool } =>
			Arithmetic.CountBits(type) / 8,
		ArrayType { Length.Sign: >= 0 } array => CountBytes(array.ElementType) * array.Length,
		_ => null
	};
	
	private bool Write(Constant value, Span<byte> target)
	{
		switch (value)
		{
			case ZeroConstant:
				return true;
			
			case IntegerConstant integer:
				return ConstantArithmetic.Modulo(integer.Value, BigInteger.One << (target.Length * 8))
					.TryWriteBytes(target, out _, true);
			
			case BoolConstant flag:
				target[0] = flag.Value ? (byte)1 : (byte)0;
				return true;
			
			case FloatConstant { Type: var type } number when type == NativeSymbols.Float32:
				BinaryPrimitives.WriteUInt32LittleEndian(target,
					(uint)(number.Bits ?? BitConverter.SingleToUInt32Bits((float)number.Value)));
				
				return true;
			
			case FloatConstant number:
				BinaryPrimitives.WriteUInt64LittleEndian(target,
					number.Bits ?? BitConverter.DoubleToUInt64Bits(number.Value));
				
				return true;
			
			case ArrayConstant { Elements: var items }:
				for (var i = 0; i < items.Length; i++)
				{
					var element = target.Length / items.Length;
					if (!Write(items[i], target.Slice(i * element, element)))
						return false;
				}
				
				return true;
			
			default:
				return false;
		}
	}
	
	private Constant? Read(TypeSymbol type, ReadOnlySpan<byte> bytes)
	{
		switch (type)
		{
			case IntegerStorageType integer:
				var value = new BigInteger(bytes, !integer.IsSigned);
				return Arithmetic.Fits(value, integer) ? new IntegerConstant(type, value) : null;
			
			case PrimitiveType { Kind: PrimitiveTypeKind.Bool }:
				return bytes[0] switch
				{
					0 => BoolConstant.False,
					1 => BoolConstant.True,
					_ => null
				};
			
			case FloatType when type == NativeSymbols.Float32:
				var single = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
				return new FloatConstant(type, BitConverter.UInt32BitsToSingle(single)) { Bits = single };
			
			case FloatType:
				var wide = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
				return new FloatConstant(type, BitConverter.UInt64BitsToDouble(wide)) { Bits = wide };
			
			case ArrayType array:
				var elements = new List<Constant>();
				for (var i = 0; i < (int)array.Length; i++)
				{
					var element = bytes.Length / (int)array.Length;
					if (Read(array.ElementType, bytes.Slice(i * element, element)) is not { } item)
						return null;
					
					elements.Add(item);
				}
				
				return new ArrayConstant(array, elements);
			
			default:
				return null;
		}
	}
}