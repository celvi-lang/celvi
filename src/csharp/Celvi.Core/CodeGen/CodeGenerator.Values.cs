using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed unsafe partial class CodeGenerator
{
	private LLVMValueRef EmitFStr(FStrValue v, LLVMBuilderRef builder)
	{
		var texts = v.Text is { } text ? EmitValue(text, builder) : CreateTextsGlobal(v.Texts);
		var values = v.Values is { } array ? EmitValue(array, builder) : LLVMValueRef.CreateConstNull(OpaquePointer);
		var result = builder.BuildInsertValue(MapTypeSymbol(v.Type).Undef, EmitSizeConstant(v.Holes, true), 0, "fstr");
		result = builder.BuildInsertValue(result, texts, 1, "fstr");
		return builder.BuildInsertValue(result, values, 2, "fstr");
	}
	
	private LLVMValueRef CreateTextsGlobal(ImmutableArray<string> texts)
	{
		var lengthType = MapTypeSymbol(NativeSymbols.UIntSize);
		var elements = texts.Select(text => Encoding.UTF8.GetBytes(text)).Select(bytes =>
			_context.GetConstStruct(
				[LLVMValueRef.CreateConstInt(lengthType, (ulong)bytes.Length), GetOrCreateStringGlobal(bytes)], false));
		
		return AddPrivateGlobal(LLVMValueRef.CreateConstArray(MapTypeSymbol(NativeSymbols.Str), [..elements]),
			"fstr.texts");
	}
	
	private LLVMValueRef EmitFStrPart(FStrPartValue v, LLVMBuilderRef builder)
	{
		var template = EmitValue(v.Target, builder);
		var index = EmitValue(v.Index, builder);
		if (checks.Bounds)
		{
			var holes = builder.BuildExtractValue(template, 0, "holes");
			var predicate = v.Part == FStrPart.Piece ? LLVMIntPredicate.LLVMIntUGT : LLVMIntPredicate.LLVMIntUGE;
			PanicIf(builder.BuildICmp(predicate, index, holes), PanicMessages.IndexOutOfBounds, v.SourceLocation,
				builder);
		}
		
		if (v.Part == FStrPart.Value)
		{
			var values = builder.BuildExtractValue(template, 2, "values");
			var valueAddress = builder.BuildInBoundsGEP2(MapTypeSymbol(v.Type), values, new[] { index }, "value.addr");
			return LoadValue(builder, v.Type, valueAddress, "value");
		}
		
		var two = LLVMValueRef.CreateConstInt(index.TypeOf, 2);
		var position = builder.BuildMul(index, two, "position");
		if (v.Part == FStrPart.Spec)
			position = builder.BuildAdd(position, LLVMValueRef.CreateConstInt(index.TypeOf, 1), "position");
		
		var strType = MapTypeSymbol(NativeSymbols.Str);
		var texts = builder.BuildExtractValue(template, 1, "texts");
		var textAddress = builder.BuildInBoundsGEP2(strType, texts, new[] { position }, "text.addr");
		return builder.BuildLoad2(strType, textAddress, "text");
	}
	
	private LLVMValueRef EmitSizeOf(SizeOfValue v)
	{
		var bits = _typePool.SizeTable.GetSize(v.Target).CountBits(_pointerSize * 8);
		return EmitSizeConstant((bits + 7) / 8, true);
	}
	
	private LLVMValueRef EmitFolded(FoldedValue value, LLVMBuilderRef builder)
	{
		EmitFault(value.Fault, builder);
		var (type, constant) = (value.Type, value.Constant);
		if (IsLarge(type) && constant is ZeroConstant)
			return EmitZeroed(builder, type, "folded");
		
		if (!IsLarge(type) && EmitStaticConstant(constant) is var folded && folded.TypeOf == MapTypeSymbol(type))
			return folded;
		
		return LoadValue(builder, type, GetConstantStorage(type, constant), "folded");
	}
	
	private LLVMValueRef GetConstantStorage(TypeSymbol type, Constant constant)
	{
		if (current.ConstantStorage.TryGetValue(constant, out var existing))
			return existing;
		
		var value = EmitStaticConstant(constant);
		var storage = AddPrivateGlobal(value, "constant");
		storage.IsGlobalConstant = constant is not ZeroConstant;
		storage.Alignment = _targetData.ABIAlignmentOfType(MapTypeSymbol(type));
		current.ConstantStorage[constant] = storage;
		return storage;
	}
	
	private LLVMValueRef AddPrivateGlobal(LLVMValueRef initializer, string name)
	{
		var global = current.Module.AddGlobal(initializer.TypeOf, name);
		global.Initializer = initializer;
		global.IsGlobalConstant = true;
		global.Linkage = LLVMLinkage.LLVMPrivateLinkage;
		global.HasUnnamedAddr = true;
		return global;
	}
	
	private LLVMValueRef EmitAlignOf(AlignOfValue v)
	{
		var bits = _typePool.SizeTable.GetSize(v.Target).CountAlignmentBits(_pointerSize * 8);
		return EmitSizeConstant(new BigInteger((bits + 7) / 8), true);
	}
	
	private LLVMValueRef EmitIndexer(IndexerValue v, LLVMBuilderRef builder)
	{
		var (elemPtr, _) = EmitIndexerAddress(v, builder);
		return ReadsThroughUnion(v) && LoadFromUnion(v.Type, elemPtr, "elem", v.SourceLocation, builder) is { } loaded
			? loaded
			: LoadValue(builder, v.Type, elemPtr, "elem");
	}
	
	private (LLVMValueRef Ptr, LLVMTypeRef ElemType) EmitIndexerAddress(IndexerValue v, LLVMBuilderRef builder)
	{
		var elemType = MapTypeSymbol(v.Type);
		
		switch (v.Target.Type)
		{
			case ArrayType a:
			{
				var arrayType = MapTypeSymbol(a);
				var arrayPtr = EmitSpilledAddress(v.Target, "array", builder);
				var index = EmitValue(v.Index, builder);
				var zero = LLVMValueRef.CreateConstInt(_context.Int32Type, 0);
				if (!checks.Bounds)
					return (builder.BuildGEP2(arrayType, arrayPtr, new[] { zero, index }, "elemptr"), elemType);
				
				var length = LLVMValueRef.CreateConstInt(index.TypeOf, (ulong)a.Length);
				PanicIf(builder.BuildICmp(LLVMIntPredicate.LLVMIntUGE, index, length), PanicMessages.IndexOutOfBounds,
					v.SourceLocation, builder);
				
				return (builder.BuildInBoundsGEP2(arrayType, arrayPtr, new[] { zero, index }, "elemptr"), elemType);
			}
			
			case StringType when v.Target.Type == NativeSymbols.Str:
			{
				var (length, data) = EmitStrParts(v.Target, builder);
				var index = EmitValue(v.Index, builder);
				if (!checks.Bounds)
					return (builder.BuildGEP2(_context.Int8Type, data, new[] { index }, "byteptr"), elemType);
				
				PanicIf(builder.BuildICmp(LLVMIntPredicate.LLVMIntUGE, index, length), PanicMessages.IndexOutOfBounds,
					v.SourceLocation, builder);
				
				return (builder.BuildInBoundsGEP2(_context.Int8Type, data, new[] { index }, "byteptr"), elemType);
			}
			
			case StringType:
			{
				var data = EmitValue(v.Target, builder);
				var index = EmitValue(v.Index, builder);
				return (builder.BuildGEP2(_context.Int8Type, data, new[] { index }, "byteptr"), elemType);
			}
			
			default:
				throw new InvalidOperationException();
		}
	}
	
	private (LLVMValueRef Length, LLVMValueRef Data) EmitStrParts(Value str, LLVMBuilderRef builder)
	{
		if (!IsAddressable(str))
		{
			var value = EmitValue(str, builder);
			return (builder.BuildExtractValue(value, 0, "length"), builder.BuildExtractValue(value, 1, "data"));
		}
		
		var strType = MapTypeSymbol(NativeSymbols.Str);
		var address = EmitAddress(str, builder);
		var lengthAddress = builder.BuildStructGEP2(strType, address, 0, "length.addr");
		var dataAddress = builder.BuildStructGEP2(strType, address, 1, "data.addr");
		return (builder.BuildLoad2(strType.StructGetTypeAtIndex(0), lengthAddress, "length"),
			builder.BuildLoad2(strType.StructGetTypeAtIndex(1), dataAddress, "data"));
	}
	
	private LLVMValueRef EmitAccessAddress(AccessValue v, LLVMBuilderRef builder)
	{
		var targetPtr = EmitAddress(v.Target, builder);
		if (v.Target.Type is RecordSymbol { IsUnion: true })
			return targetPtr;
		
		var targetType = MapTypeSymbol(v.Target.Type);
		return builder.BuildStructGEP2(targetType, targetPtr, GetMemberSlot(v), v.Member.Name + ".addr");
	}
	
	private uint GetMemberSlot(AccessValue v) => v.Member is PropertySymbol { Getter: NativeAccessor getter }
		? getter.Intrinsic switch
		{
			NativeMemberIntrinsic.StrByteLength => StrLengthSlot,
			NativeMemberIntrinsic.StrData => StrDataSlot,
			NativeMemberIntrinsic.FStrHoles => FStrHolesSlot,
			_ => throw new InvalidOperationException()
		}
		: (uint)_typePool.GetFieldIndex(v.Target.Type, v.Member);
	
	private bool ReadsThroughUnion(Value value) => value switch
	{
		AccessValue access => access.Target.Type is RecordSymbol { IsUnion: true } ||
		                      ReadsThroughUnion(access.Target),
		IndexerValue indexer => ReadsThroughUnion(indexer.Target),
		_ => false
	};
	
	private LLVMValueRef? LoadFromUnion(TypeSymbol type, LLVMValueRef address, string name, SourceLocation location,
		LLVMBuilderRef builder)
	{
		if (type == NativeSymbols.Bool)
			return LoadUnionBool(address, name, builder);
		
		if (type == NativeSymbols.Char)
			return LoadUnionChar(address, name, location, builder);
		
		if (!HoldsUnionScalars(type))
			return null;
		
		var mapped = MapTypeSymbol(type);
		var copy = BuildTemporarySlot(builder, mapped, name);
		CopyValue(builder, mapped, copy, address);
		NormalizeUnionScalars(type, copy, location, builder);
		return IsLarge(type) ? copy : builder.BuildLoad2(mapped, copy, name);
	}
	
	private LLVMValueRef LoadUnionBool(LLVMValueRef address, string name, LLVMBuilderRef builder) =>
		builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, builder.BuildLoad2(_context.Int8Type, address, name),
			LLVMValueRef.CreateConstNull(_context.Int8Type), name);
	
	private LLVMValueRef LoadUnionChar(LLVMValueRef address, string name, SourceLocation location,
		LLVMBuilderRef builder)
	{
		var value = builder.BuildLoad2(_context.Int32Type, address, name);
		if (checks.Overflow)
			PanicIf(builder.BuildNot(IsScalarValue(value, builder), "invalid"), PanicMessages.InvalidChar, location,
				builder);
		
		return value;
	}
	
	private bool HoldsUnionScalars(TypeSymbol type) => type switch
	{
		var scalar when scalar == NativeSymbols.Bool || scalar == NativeSymbols.Char => true,
		ArrayType array => HoldsUnionScalars(array.ElementType),
		RecordSymbol { IsUnion: false } record => _typePool.GetMembers(record).OfType<FieldSymbol>()
			.Any(field => HoldsUnionScalars(_typePool.GetTypeOfMember(field))),
		_ => false
	};
	
	private void NormalizeUnionScalars(TypeSymbol type, LLVMValueRef address, SourceLocation location,
		LLVMBuilderRef builder)
	{
		if (type == NativeSymbols.Bool)
		{
			var normalized = builder.BuildZExt(LoadUnionBool(address, "bool", builder), _context.Int8Type, "bool");
			builder.BuildStore(normalized, address);
			return;
		}
		
		if (type == NativeSymbols.Char)
		{
			LoadUnionChar(address, "char", location, builder);
			return;
		}
		
		switch (type)
		{
			case RecordSymbol { IsUnion: false } record:
			{
				var fields = _typePool.GetMembers(record).OfType<FieldSymbol>().ToList();
				foreach (var field in fields)
				{
					var fieldType = _typePool.GetTypeOfMember(field);
					if (!HoldsUnionScalars(fieldType))
						continue;
					
					var fieldAddress = builder.BuildStructGEP2(MapTypeSymbol(record), address,
						(uint)_typePool.GetFieldIndex(record, field), field.Name);
					
					NormalizeUnionScalars(fieldType, fieldAddress, location, builder);
				}
				
				break;
			}
			
			case ArrayType array when HoldsUnionScalars(array.ElementType):
				NormalizeUnionElements(array, address, location, builder);
				break;
		}
	}
	
	private void NormalizeUnionElements(ArrayType array, LLVMValueRef address, SourceLocation location,
		LLVMBuilderRef builder)
	{
		if (array.Length.IsZero)
			return;
		
		var function = builder.InsertBlock.Parent;
		var entry = builder.InsertBlock;
		var loop = _context.AppendBasicBlock(function, "normalize");
		var done = _context.AppendBasicBlock(function, "normalized");
		var indexType = MapTypeSymbol(NativeSymbols.UIntSize);
		var zero = LLVMValueRef.CreateConstInt(indexType, 0);
		builder.BuildBr(loop);
		
		builder.PositionAtEnd(loop);
		var index = builder.BuildPhi(indexType, "index");
		var elementAddress = builder.BuildGEP2(MapTypeSymbol(array), address, new[] { zero, index }, "elemptr");
		NormalizeUnionScalars(array.ElementType, elementAddress, location, builder);
		var next = builder.BuildAdd(index, LLVMValueRef.CreateConstInt(indexType, 1), "next");
		builder.BuildCondBr(builder.BuildICmp(LLVMIntPredicate.LLVMIntULT, next,
			LLVMValueRef.CreateConstInt(indexType, (ulong)array.Length), "more"), loop, done);
		
		index.AddIncoming([zero, next], [entry, builder.InsertBlock], 2);
		builder.PositionAtEnd(done);
	}
	
	private LLVMValueRef EmitAccessValue(AccessValue v, LLVMBuilderRef builder)
	{
		// Intrinsic properties
		switch (v.Member)
		{
			case PropertySymbol { Getter: NativeAccessor getter }:
				switch (getter.Intrinsic)
				{
					case NativeMemberIntrinsic.ArrayLength when v.Target.Type is ArrayType arrayType:
						return EmitSizeConstant(arrayType.Length, true);
				}
				
				break;
		}
		
		// If target has an address, GEP + load only the field
		if (IsAddressable(v.Target))
		{
			var fieldAddress = EmitAccessAddress(v, builder);
			return ReadsThroughUnion(v) &&
			       LoadFromUnion(v.Type, fieldAddress, v.Member.Name, v.SourceLocation, builder) is { } loaded
				? loaded
				: LoadValue(builder, v.Type, fieldAddress, v.Member.Name);
		}
		
		var target = EmitValue(v.Target, builder);
		if (v.Target.Type is RecordSymbol { IsUnion: true } union)
		{
			var stored = SpillValue(builder, union, target, "union");
			return LoadFromUnion(v.Type, stored, v.Member.Name, v.SourceLocation, builder) ??
			       LoadValue(builder, v.Type, stored, v.Member.Name);
		}
		
		return ExtractField(builder, v.Target.Type, target, GetMemberSlot(v), v.Type, v.Member.Name);
	}
	
	private LLVMValueRef EmitArrayValue(ArrayValue value, LLVMBuilderRef builder)
	{
		var arrayType = MapTypeSymbol(value.ArrayType);
		if (value.IsConstant)
		{
			var constant = EmitArrayConstant(value, builder);
			if (!IsLarge(value.ArrayType))
				return constant;
			
			return LoadValue(builder, value.ArrayType, AddPrivateGlobal(constant, "array"), "array");
		}
		
		if (IsLarge(value.ArrayType))
		{
			var slot = BuildEntryAlloca(builder, arrayType, "array");
			var elementType = value.ArrayType.ElementType;
			for (var i = 0; i < value.Elements.Length; i++)
			{
				var index = LLVMValueRef.CreateConstInt(_context.Int32Type, (ulong)i);
				StoreValue(builder, elementType, EmitValue(value.Elements[i], builder),
					builder.BuildGEP2(arrayType, slot, new[] { Int32Zero, index }, "element"));
			}
			
			return slot;
		}
		
		var agg = arrayType.Undef;
		for (uint i = 0; i < value.Elements.Length; i++)
			agg = builder.BuildInsertValue(agg, EmitValue(value.Elements[(int)i], builder), i, $"arr{i}");
		
		return agg;
	}
	
	private LLVMValueRef EmitArrayConstant(ArrayValue value, LLVMBuilderRef builder) =>
		LLVMValueRef.CreateConstArray(MapTypeSymbol(value.ArrayType.ElementType),
		[
			..value.Elements.Select(element => element switch
			{
				ArrayValue { IsConstant: true } array => EmitArrayConstant(array, builder),
				ConstantValue { Value: null } => LLVMValueRef.CreateConstNull(MapTypeSymbol(element.Type)),
				_ => EmitValue(element, builder)
			})
		]);
	
	private void EmitAssignment(Value target, Value value, LLVMBuilderRef builder) =>
		StoreValue(builder, target.Type, EmitValue(value, builder), EmitAddress(target, builder));
	
	private LLVMValueRef EmitSpilledAddress(Value value, string name, LLVMBuilderRef builder) => IsAddressable(value)
		? EmitAddress(value, builder)
		: SpillValue(builder, value.Type, EmitValue(value, builder), name);
	
	private LLVMValueRef EmitAddress(Value value, LLVMBuilderRef builder) => value switch
	{
		VariableValue v => _variables[v.Variable.Symbol],
		FoldedValue v => GetConstantStorage(v.Type, v.Constant),
		GlobalValue v => EmitGlobalAddress(v.Global, builder),
		IndexerValue v => EmitIndexerAddress(v, builder).Ptr,
		AccessValue v => EmitAccessAddress(v, builder),
		UnaryOpValue { Op: UnaryOperation.Dereference } v => EmitValue(v.Operand, builder),
		EnumPayloadValue v => EmitEnumPayloadAddress(v, builder),
		_ => throw new InvalidOperationException()
	};
	
	private LLVMValueRef EmitConstant(ConstantValue constant)
	{
		var type = MapTypeSymbol(constant.Type);
		
		if (constant.Value is not { } value)
			return LLVMValueRef.CreateConstNull(type);
		
		if (constant.Type is PrimitiveType primitiveType)
		{
			switch (primitiveType.Kind)
			{
				case PrimitiveTypeKind.Int8:
					return LLVMValueRef.CreateConstInt(type, unchecked((ulong)(sbyte)value), true);
				
				case PrimitiveTypeKind.Int16:
					return LLVMValueRef.CreateConstInt(type, unchecked((ulong)(short)value), true);
				
				case PrimitiveTypeKind.Int32:
					return LLVMValueRef.CreateConstInt(type, unchecked((ulong)(int)value), true);
				
				case PrimitiveTypeKind.Int64:
					return LLVMValueRef.CreateConstInt(type, unchecked((ulong)(long)value), true);
				
				case PrimitiveTypeKind.Int128:
				{
					// Little Endian
					var i128 = (Int128)value;
					Span<ulong> words = stackalloc ulong[2];
					words[0] = unchecked((ulong)i128);
					words[1] = unchecked((ulong)(i128 >> 64));
					return LLVMValueRef.CreateConstIntOfArbitraryPrecision(type, words);
				}
				
				case PrimitiveTypeKind.IntSize:
					return EmitSizeConstant((BigInteger)value, false);
				
				case PrimitiveTypeKind.UInt8:
					return LLVMValueRef.CreateConstInt(type, (byte)value);
				
				case PrimitiveTypeKind.UInt16:
					return LLVMValueRef.CreateConstInt(type, (ushort)value);
				
				case PrimitiveTypeKind.UInt32:
					return LLVMValueRef.CreateConstInt(type, (uint)value);
				
				case PrimitiveTypeKind.UInt64:
					return LLVMValueRef.CreateConstInt(type, (ulong)value);
				
				case PrimitiveTypeKind.UInt128:
				{
					// Little Endian
					var u128 = (UInt128)value;
					Span<ulong> words = stackalloc ulong[2];
					words[0] = (ulong)u128;
					words[1] = (ulong)(u128 >> 64);
					return LLVMValueRef.CreateConstIntOfArbitraryPrecision(type, words);
				}
				
				case PrimitiveTypeKind.UIntSize:
					return EmitSizeConstant((BigInteger)value, true);
				
				case PrimitiveTypeKind.Char:
					return LLVMValueRef.CreateConstInt(type, (uint)value);
				
				case PrimitiveTypeKind.Float32:
				case PrimitiveTypeKind.Float64:
					return constant.FloatBits is { } bits
						? EmitFloatBits(type, bits)
						: LLVMValueRef.CreateConstReal(type, (double)value);
				
				case PrimitiveTypeKind.Str:
				{
					var lengthType = MapTypeSymbol(NativeSymbols.UIntSize);
					var str = (StrValue)value;
					var ptr = GetOrCreateStringGlobal(str.Bytes);
					
					var length = LLVMValueRef.CreateConstInt(lengthType, str.Length);
					return _context.GetConstStruct([length, ptr], false);
				}
				
				case PrimitiveTypeKind.CStr:
					return GetOrCreateStringGlobal((byte[])value);
				
				case PrimitiveTypeKind.Bool:
					return (bool)value ? _true : _false;
			}
		}
		
		throw new InvalidOperationException();
	}
}