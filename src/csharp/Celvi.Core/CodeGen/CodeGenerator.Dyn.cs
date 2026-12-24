using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed partial class CodeGenerator
{
	private LLVMValueRef EmitDynCall(FunctionInfo info, DynType dyn, CallValue v, LLVMBuilderRef builder)
	{
		var args = v.Arguments.Select((argument, i) => i == 0 && CopiesReceiver(info)
			? EmitAddress(argument, builder)
			: EmitValue(argument, builder)).ToArray();
		
		var trait = _typePool.GetTraitType(info.Symbol.Trait!, TypePool.GetTraitArguments(info));
		var table = EmitDynPath(dyn.Instance!, trait, builder.BuildExtractValue(args[0], 1, "table"), builder);
		args[0] = builder.BuildExtractValue(args[0], 0, "object");
		var slot = (uint)(_typePool.GetDynSlot(trait, info.Symbol) + DynTableHeader.Length);
		var entry = builder.BuildStructGEP2(GetDynTableType(trait), table, slot, "entry");
		var method = builder.BuildLoad2(OpaquePointer, entry, "method");
		var parameterTypes = MapParameterTypes(info, type => type is DynType ? OpaquePointer : MapValueType(type));
		parameterTypes[0] = OpaquePointer;
		var functionType = CreateInternalFunctionType(info.Signature.ReturnType, [], parameterTypes);
		return BuildInternalCall(builder, functionType, method, info.Signature.ReturnType, [], args);
	}
	
	private LLVMValueRef EmitDynPath(TraitType from, TraitType to, LLVMValueRef table, LLVMBuilderRef builder)
	{
		var owner = from;
		foreach (var next in _typePool.FindDynPath(from, to)!.Value)
		{
			var members = _typePool.GetDynMembers(owner).Length;
			var slot = (uint)(DynTableHeader.Length + members + _typePool.GetDynRequirements(owner).IndexOf(next));
			var entry = builder.BuildStructGEP2(GetDynTableType(owner), table, slot, "entry");
			table = builder.BuildLoad2(OpaquePointer, entry, "table");
			owner = next;
		}
		
		return table;
	}
	
	private LLVMTypeRef[] DynTableHeader =>
	[
		_context.GetIntType(128), OpaquePointer, MapTypeSymbol(NativeSymbols.UIntSize),
		MapTypeSymbol(NativeSymbols.UIntSize)
	];
	
	private LLVMTypeRef GetDynTableType(TraitType trait)
	{
		var entries = _typePool.GetDynMembers(trait).Length + _typePool.GetDynRequirements(trait).Length +
		              _typePool.GetDynCalls(trait).Length;
		
		return _context.GetStructType([..DynTableHeader, ..Enumerable.Repeat(OpaquePointer, entries)], false);
	}
	
	private void EmitDynDrop(LLVMValueRef pointer, LLVMBuilderRef builder)
	{
		var table = builder.BuildExtractValue(pointer, 1, "table");
		var entry = builder.BuildStructGEP2(_context.GetStructType(DynTableHeader, false), table, 1, "entry");
		var glue = builder.BuildLoad2(OpaquePointer, entry, "drop");
		builder.BuildCall2(DropGlueType, glue, [builder.BuildExtractValue(pointer, 0, "object")]);
	}
	
	private LLVMValueRef EmitDynLayout(DynLayoutConversion conversion, ConversionValue v, LLVMBuilderRef builder)
	{
		var table = builder.BuildExtractValue(EmitValue(v.Source, builder), 1, "table");
		var header = _context.GetStructType(DynTableHeader, false);
		var entry = builder.BuildStructGEP2(header, table, conversion.IsAlignment ? 3u : 2u, "entry");
		return builder.BuildLoad2(MapTypeSymbol(NativeSymbols.UIntSize), entry, "layout");
	}
	
	private LLVMValueRef GetObjectDropGlue(TypeSymbol objectType) => _typePool.NeedsDrop(objectType)
		? GetDropGlue(objectType)
		: GetThunk("drop$", DropGlueType, ["drop$"], SourceLocation.None,
			static (_, builder) => builder.BuildRetVoid());
	
	private static DynType GetDynTarget(TypeSymbol type) => (DynType)((PointerType)type).BaseType;
	
	private LLVMTypeRef FunctionDynTableType => _context.GetStructType([..DynTableHeader, OpaquePointer], false);
	
	private LLVMValueRef GetDynCallEntry(FunctionType function, TypeSymbol objectType) => objectType switch
	{
		ClosureType closure => GetCallEntry(closure, function),
		FunctionType stored => GetStoredCallThunk(function, stored),
		_ => throw new InvalidOperationException()
	};
	
	private uint GetDynCallSlot(TraitType trait, FunctionType function)
	{
		var calls = _typePool.GetDynCalls(trait);
		var index = calls.IndexOf(function);
		if (index < 0)
			throw new InvalidOperationException($"'{trait.Name}' has no call slot for '{function.Name}'");
		
		return (uint)(DynTableHeader.Length + _typePool.GetDynMembers(trait).Length +
		              _typePool.GetDynRequirements(trait).Length + index);
	}
	
	private LLVMValueRef GetDynTable(TypeSymbol target, TypeSymbol objectType)
	{
		var name = Mangling.MangleInstantiation($"?dyn[{Mangling.MangleTypeName(target, _modules)}]", [objectType],
			_modules);
		
		var existing = current.Module.GetNamedGlobal(name);
		if (existing.Handle != nint.Zero)
			return existing;
		
		var contents = current.Contents.DynTables[(target, objectType)];
		LLVMValueRef[] entries =
		[
			..contents.Members.Select(GetDynEntry),
			..contents.Requirements.Select(required => required is null
				? LLVMValueRef.CreateConstNull(OpaquePointer)
				: GetDynTable(required, objectType)),
			..contents.Calls.Select(function => GetDynCallEntry(function, objectType))
		];
		
		var size = _typePool.SizeTable.GetSize(objectType);
		var table = current.Module.AddGlobal(target is TraitType trait ? GetDynTableType(trait) : FunctionDynTableType,
			name);
		
		table.Initializer = _context.GetConstStruct(
		[
			EmitTypeId(objectType), GetObjectDropGlue(objectType),
			EmitSizeConstant((size.CountBits(_pointerSize * 8) + 7) / 8, true),
			EmitSizeConstant(new BigInteger((size.CountAlignmentBits(_pointerSize * 8) + 7) / 8), true),
			..entries
		], false);
		
		table.IsGlobalConstant = true;
		table.Linkage = LLVMLinkage.LLVMInternalLinkage;
		return table;
	}
	
	private static bool CopiesReceiver(FunctionInfo member) =>
		member.Signature.ParameterTypes.Length > 0 && member.Signature.GetMode(0) == ParameterMode.Value;
	
	private LLVMValueRef GetDynEntry(FunctionInfo member)
	{
		var function = GetFunctionValue(member);
		if (!CopiesReceiver(member))
			return function;
		
		var name = $"dyn${function.Name}";
		var returnType = member.Signature.ReturnType;
		var parameterTypes = MapParameterTypes(member);
		parameterTypes[0] = OpaquePointer;
		return GetThunk(name, CreateInternalFunctionType(returnType, [], parameterTypes), [name], SourceLocation.None,
			(thunk, builder) =>
			{
				var args = parameterTypes.Select((_, i) => thunk.GetParam((uint)i)).ToList();
				args[0] = LoadValue(builder, member.Signature.ParameterTypes[0], args[0], "self");
				EmitThunkReturn(thunk, returnType, returnType,
					BuildCall(current.Functions[member], member.Signature, args, builder), builder);
			});
	}
	
	private LLVMValueRef EmitTypeId(TypeSymbol type)
	{
		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Mangling.MangleTypeName(type, _modules)));
		return LLVMValueRef.CreateConstIntOfArbitraryPrecision(_context.GetIntType(128),
			[BinaryPrimitives.ReadUInt64LittleEndian(hash), BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(8))]);
	}
	
	private LLVMValueRef EmitDynConversion(DynConversion conversion, ConversionValue v, LLVMBuilderRef builder)
	{
		var pointer = EmitValue(v.Source, builder);
		var value = builder.BuildInsertValue(LLVMValueRef.CreateConstNull(FatPointerType), pointer, 0, "dyn");
		var type = GetDynTarget(conversion.To);
		var table = GetDynTable(type.Function ?? (TypeSymbol)type.Instance!, conversion.ObjectType);
		return builder.BuildInsertValue(value, table, 1, "dyn");
	}
	
	private LLVMValueRef EmitDynUpcast(DynUpcastConversion conversion, ConversionValue v, LLVMBuilderRef builder)
	{
		var value = EmitValue(v.Source, builder);
		var from = GetDynTarget(conversion.From).Instance!;
		var to = GetDynTarget(conversion.To).Instance!;
		var table = EmitDynPath(from, to, builder.BuildExtractValue(value, 1, "table"), builder);
		return builder.BuildInsertValue(value, table, 1, "dyn");
	}
	
	private LLVMValueRef EmitDynTest(DynTestConversion conversion, ConversionValue v, LLVMBuilderRef builder)
	{
		var table = builder.BuildExtractValue(EmitValue(v.Source, builder), 1, "table");
		var id = builder.BuildLoad2(_context.GetIntType(128), table, "type");
		return builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, id, EmitTypeId(conversion.Tested), "is");
	}
}