using System.Numerics;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed partial class CodeGenerator
{
	private void EmitDrop(Value value, LLVMBuilderRef builder)
	{
		if (value.Type is DynType)
		{
			EmitDynDrop(EmitAddress(value, builder), builder);
			return;
		}
		
		EmitDropCall(value.Type, EmitSpilledAddress(value, "dropped", builder), builder);
	}
	
	private void EmitDropCall(TypeSymbol type, LLVMValueRef address, LLVMBuilderRef builder)
	{
		if (_typePool.NeedsDrop(type))
			builder.BuildCall2(DropGlueType, GetDropGlue(type), [address]);
	}
	
	private LLVMValueRef GetDropGlue(TypeSymbol type) =>
		current.Functions[_program.DropFunctions[type].Info].FunctionValue;
	
	private void EmitElementDrops(DropElementsInstruction instruction, LLVMBuilderRef builder)
	{
		var array = (ArrayType)instruction.Array.Type;
		var address = EmitSpilledAddress(instruction.Array, "dropped", builder);
		var flags = instruction.Flags is { } flagArray
			? ((ArrayType)flagArray.Type, EmitAddress(flagArray, builder))
			: ((ArrayType, LLVMValueRef)?)null;
		
		EmitElementDrops(array, address, instruction.Start, instruction.Count!.Value, builder, flags);
	}
	
	private void EmitElementDrops(ArrayType array, LLVMValueRef address, BigInteger start, BigInteger count,
		LLVMBuilderRef builder, (ArrayType Type, LLVMValueRef Address)? flags = null)
	{
		if (count.IsZero || !_typePool.NeedsDrop(array.ElementType))
			return;
		
		var function = builder.InsertBlock.Parent;
		var entry = builder.InsertBlock;
		var loop = _context.AppendBasicBlock(function, "loop");
		var done = _context.AppendBasicBlock(function, "done");
		var indexType = MapTypeSymbol(NativeSymbols.UIntSize);
		builder.BuildBr(loop);
		
		builder.PositionAtEnd(loop);
		var index = builder.BuildPhi(indexType, "index");
		var element = builder.BuildSub(index, LLVMValueRef.CreateConstInt(indexType, 1), "element");
		var zero = LLVMValueRef.CreateConstInt(indexType, 0);
		var first = LLVMValueRef.CreateConstInt(indexType, (ulong)start);
		var elementAddress = builder.BuildGEP2(MapTypeSymbol(array), address, new[] { zero, element }, "elemptr");
		if (flags is var (flagType, flagAddress))
		{
			var flagPointer =
				builder.BuildGEP2(MapTypeSymbol(flagType), flagAddress, new[] { zero, element }, "flagptr");
			
			var dropElement = _context.AppendBasicBlock(function, "drop_element");
			var nextElement = _context.AppendBasicBlock(function, "next_element");
			builder.BuildCondBr(builder.BuildLoad2(_context.Int1Type, flagPointer, "flag"), dropElement, nextElement);
			builder.PositionAtEnd(dropElement);
			EmitDropCall(array.ElementType, elementAddress, builder);
			builder.BuildBr(nextElement);
			builder.PositionAtEnd(nextElement);
		}
		else
		{
			EmitDropCall(array.ElementType, elementAddress, builder);
		}
		
		builder.BuildCondBr(builder.BuildICmp(LLVMIntPredicate.LLVMIntNE, element, first), loop, done);
		index.AddIncoming([LLVMValueRef.CreateConstInt(indexType, (ulong)(start + count)), element],
			[entry, builder.InsertBlock], 2);
		
		builder.PositionAtEnd(done);
	}
}