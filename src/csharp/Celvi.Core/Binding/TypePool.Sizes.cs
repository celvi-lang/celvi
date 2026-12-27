using System.Numerics;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	public ISize GetSize(TypeSymbol type) =>
		FindSize(type) ?? throw new KeyNotFoundException($"'{type.Name}' has no size");
	
	public ISize? FindSize(TypeSymbol type) => _sizes.Ask(type);
	
	public ISize? FindSmallestSize(TypeSymbol type) => _smallestSizes.Ask(type);
	
	private ISize? MeasureSize(TypeSymbol type, bool isSmallest) => type switch
	{
		_ when IsEndless(isSmallest ? AnswerKind.SmallestSize : AnswerKind.Size, type) => null,
		InvalidType or UntypedIntegerType or UntypedFloatType => StorageSize.Const(0),
		PrimitiveType primitive => GetPrimitiveSize(primitive.Kind),
		PointerType pointer => IsFatPointer(pointer) ? FatPointerSize : StorageSize.Ptr,
		FunctionType { IsExternal: true, Lambda: null } => StorageSize.Ptr,
		FunctionType => StorageSize.Sum(StorageSize.Ptr, StorageSize.Ptr),
		FStrType => StorageSize.Sum(StorageSize.Ptr, StorageSize.Ptr, StorageSize.Ptr),
		ClosureType closure => MeasureParts(closure.CaptureTypes, isSmallest),
		ArrayType { LengthParameter: not null } => isSmallest ? StorageSize.Const(0) : null,
		ArrayType array => MeasurePart(array.ElementType, isSmallest) is { } element
			? StorageSize.Product(element, array.Length)
			: null,
		NamedTypeSymbol named when IsExpanding(named) => ReportOwnSize(named),
		RecordSymbol record => MeasureRecord(record, isSmallest),
		EnumSymbol enumType => MeasureEnum(enumType, isSmallest),
		TypeParameterSymbol when isSmallest => StorageSize.Const(1),
		_ => null
	};
	
	private static ISize? GetPrimitiveSize(PrimitiveTypeKind kind) => kind switch
	{
		PrimitiveTypeKind.Void => StorageSize.Const(0),
		PrimitiveTypeKind.Int8 or PrimitiveTypeKind.UInt8 or PrimitiveTypeKind.Bool => StorageSize.Const(1),
		PrimitiveTypeKind.Int16 or PrimitiveTypeKind.UInt16 => StorageSize.Const(2),
		PrimitiveTypeKind.Int32 or PrimitiveTypeKind.UInt32 or PrimitiveTypeKind.Float32 or PrimitiveTypeKind.Char =>
			StorageSize.Const(4),
		PrimitiveTypeKind.Int64 or PrimitiveTypeKind.UInt64 or PrimitiveTypeKind.Float64 => StorageSize.Const(8),
		PrimitiveTypeKind.Int128 or PrimitiveTypeKind.UInt128 => StorageSize.Const(16),
		PrimitiveTypeKind.IntSize or PrimitiveTypeKind.UIntSize or PrimitiveTypeKind.CStr => StorageSize.Ptr,
		PrimitiveTypeKind.Str => StorageSize.Sum(StorageSize.Ptr, StorageSize.Ptr),
		_ => null
	};
	
	private ISize? ReportOwnSize(NamedTypeSymbol type)
	{
		_instanceMembers.Ask(type);
		return null;
	}
	
	private ISize? MeasureRecord(RecordSymbol record, bool isSmallest)
	{
		Open.ReliesOn(AnswerKind.Members, record);
		var fields = GetMembers(record).OfType<FieldSymbol>().Select(GetTypeOfMember).ToList();
		return record.IsUnion && fields.Count > 0
			? FindPartSizes(fields, isSmallest) is { } sizes ? StorageSize.Max(sizes) : null
			: MeasureParts(fields, isSmallest);
	}
	
	private ISize? MeasureEnum(EnumSymbol enumType, bool isSmallest)
	{
		Open.ReliesOn(AnswerKind.Members, enumType);
		if (enumType.IsMatch)
			return MeasurePart(GetMatchedType(enumType), isSmallest);
		
		if (!enumType.HasPayload)
			return GetSize(GetTagType(enumType));
		
		GetFields(enumType);
		var payloads = enumType.Cases
			.Select(enumCase => MeasureParts(enumCase.Fields.Select(GetPayloadType), isSmallest))
			.ToList();
		
		return payloads.Contains(null)
			? null
			: StorageSize.Sum(GetSize(GetTagType(enumType)), StorageSize.Max(payloads.OfType<ISize>()));
	}
	
	private ISize? MeasureParts(IEnumerable<TypeSymbol> parts, bool isSmallest) =>
		FindPartSizes(parts, isSmallest) is { } sizes ? StorageSize.Sum(sizes) : null;
	
	private List<ISize>? FindPartSizes(IEnumerable<TypeSymbol> parts, bool isSmallest)
	{
		var sizes = new List<ISize>();
		foreach (var part in parts)
		{
			if (MeasurePart(part, isSmallest) is not { } size)
				return null;
			
			sizes.Add(size);
		}
		
		return sizes;
	}
	
	private ISize? MeasurePart(TypeSymbol part, bool isSmallest)
	{
		if (part is InvalidType)
			return null;
		
		return isSmallest ? FindSmallestSize(part) : FindSize(part);
	}
	
	public bool IsTooLarge(TypeSymbol type, uint pointerBits) =>
		!ContainsTypeParameters(type) && (type is ArrayType { Length: var length } && length > ulong.MaxValue ||
		                                  CountBytes(type, pointerBits) >= BigInteger.One << ((int)pointerBits - 1));
	
	public bool ExceedsStaticStorage(TypeSymbol type, uint pointerBits) =>
		!ContainsTypeParameters(type) && CountBytes(type, pointerBits) >= _maxStaticStorageBytes;
	
	private BigInteger? CountBytes(TypeSymbol type, uint pointerBits) =>
		FindSize(type) is { } size ? (size.CountBits(pointerBits) + 7) / 8 : null;
	
	private static readonly BigInteger _maxStaticStorageBytes = BigInteger.One << 31;
}