using Celvi.Core.Binding;
using Celvi.Core.Symbols;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed partial class CodeGenerator
{
	private LLVMTypeRef OpaquePointer => LLVMTypeRef.CreatePointer(_context.Int8Type, 0u);
	private LLVMTypeRef DropGlueType => LLVMTypeRef.CreateFunction(_context.VoidType, [OpaquePointer]);
	
	private LLVMTypeRef TrapType => LLVMTypeRef.CreateFunction(_context.VoidType, []);
	
	private LLVMTypeRef FatPointerType => _context.GetStructType([OpaquePointer, OpaquePointer], false);
	
	private LLVMTypeRef MapPassedPointer(TypeSymbol declared) =>
		declared is DynType ? FatPointerType : OpaquePointer;
	
	private LLVMTypeRef MapParameterType(TypeSymbol type, ParameterMode mode) =>
		TypePool.PassesByPointer(mode) ? MapPassedPointer(type) : MapValueType(type);
	
	private LLVMTypeRef[] MapParameterTypes(FunctionInfo function) => MapParameterTypes(function, MapValueType);
	
	private LLVMTypeRef[] MapParameterTypes(FunctionInfo function, Func<TypeSymbol, LLVMTypeRef> mapValue)
	{
		var declared = function.DeclaredSignature;
		return
		[
			..function.Symbol.Captures.IsEmpty ? [] : new[] { OpaquePointer },
			..function.Signature.ParameterTypes.Select((type, i) =>
				TypePool.PassesByPointer(function, i)
					? MapPassedPointer(declared.ParameterTypes[i])
					: mapValue(type))
		];
	}
	
	private LLVMTypeRef MapTypeSymbol(TypeSymbol? symbol)
	{
		if (symbol is null)
			return _context.VoidType;
		
		if (current.Types.TryGetValue(symbol, out var type))
			return type;
		
		return current.Types[symbol] = symbol switch
		{
			ArrayType array => LLVMTypeRef.CreateArray2(MapTypeSymbol(array.ElementType), (ulong)array.Length),
			FunctionType { IsExternal: false } => FatPointerType,
			FunctionType => OpaquePointer,
			ClosureType closure => _context.GetStructType([..closure.CaptureTypes.Select(MapTypeSymbol)], false),
			PointerType => TypePool.IsFatPointer(symbol) ? FatPointerType : OpaquePointer,
			FStrType => _context.GetStructType([MapTypeSymbol(NativeSymbols.UIntSize), OpaquePointer, OpaquePointer],
				false),
			DynType => throw new InvalidOperationException($"'{symbol.Name}' has no size"),
			TypeParameterSymbol => throw new InvalidOperationException(
				$"Type parameter '{symbol.Name}' has no type argument"),
			EnumSymbol { IsMatch: true } match => MapTypeSymbol(_typePool.GetMatchedType(match)),
			EnumSymbol enumType => CreateEnumType(enumType),
			_ => CreateRecordType(symbol)
		};
	}
	
	private LLVMTypeRef CreateRecordType(TypeSymbol type)
	{
		var created = _context.CreateNamedStruct(type.Name);
		LLVMTypeRef[] fields =
		[
			.._typePool.GetMembers(type).OfType<FieldSymbol>().Select(_typePool.GetTypeOfMember).Select(MapTypeSymbol)
		];
		
		created.StructSetBody(type is RecordSymbol { IsUnion: true } && fields.Length > 0
			? [CreateSharedStorage(fields)]
			: fields, false);
		
		return created;
	}
	
	private LLVMTypeRef CreateEnumType(EnumSymbol enumType)
	{
		var created = _context.CreateNamedStruct(enumType.Name);
		var tagType = MapTypeSymbol(_typePool.GetTagType(enumType));
		LLVMTypeRef[] payloads =
		[
			..enumType.Cases.Where(static enumCase => enumCase.Fields.Length > 0)
				.Select(enumCase => GetPayloadType(enumType, enumCase))
		];
		
		created.StructSetBody(payloads.Length == 0 ? [tagType] : [tagType, CreateSharedStorage(payloads)], false);
		return created;
	}
	
	private LLVMTypeRef CreateSharedStorage(LLVMTypeRef[] types)
	{
		var alignment = types.Max(type => _targetData.ABIAlignmentOfType(type));
		var size = types.Max(type => _targetData.ABISizeOfType(type));
		var count = (uint)((size + alignment - 1) / alignment);
		return LLVMTypeRef.CreateArray(_context.GetIntType(alignment * 8), count);
	}
	
	private LLVMTypeRef GetPayloadType(EnumSymbol enumType, EnumCaseSymbol enumCase) => _context.GetStructType(
		[.._typePool.GetPayloadTypes(enumType, enumCase).Select(MapTypeSymbol)], false);
}