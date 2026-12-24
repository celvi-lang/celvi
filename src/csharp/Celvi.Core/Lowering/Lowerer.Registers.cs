using Celvi.Core.Binding;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private readonly Dictionary<RegisterValue, RegisterInstruction> _unplacedRegisters = [];
		private int nextRegister;
		
		private void Declare(LocalVariableSymbol symbol, Value value, SourceLocation location, int scopeId = 0)
		{
			GetOrMakeBlock();
			Append(new LocalVarInstruction(symbol, Flatten(value), location, scopeId));
			TrackDrop(symbol, scopeId);
		}
		
		private void TrackDrop(LocalVariableSymbol symbol, int scopeId)
		{
			if (_typePool.NeedsDrop(symbol.Type) && _scopeExits.TryGetValue(scopeId, out var exits))
				exits.Add(new(new VariableInfo(symbol, symbol.Type), null));
		}
		
		private void Assign(Value target, Value value, SourceLocation location)
		{
			GetOrMakeBlock();
			value = Operands.IsFlat(target) ? Flatten(value) : Operand(value);
			Append(new ExpressionInstruction(new AssignValue(target.Type, Flatten(target), value, location)));
		}
		
		private void Evaluate(Value value)
		{
			GetOrMakeBlock();
			Append(new ExpressionInstruction(Flatten(value)));
		}
		
		private void Drop(Value place, SourceLocation location, bool isReassignment = false, bool leavesEmpty = false)
		{
			GetOrMakeBlock();
			Append(new DropInstruction(Flatten(place), location, isReassignment: isReassignment)
			{
				LeavesEmpty = leavesEmpty
			});
		}
		
		private void Branch(Value condition, BasicBlock trueBlock, BasicBlock falseBlock, SourceLocation location)
		{
			GetOrMakeBlock();
			End(new ConditionalBranchTerminator(Operand(condition), trueBlock, falseBlock, location));
		}
		
		private void End(IBlockTerminator terminator)
		{
			PlaceRegisters(terminator.SourceLocation);
			GetOrMakeBlock().SetTerminator(terminator);
			currentBlock = null;
		}
		
		private void Append(IInstruction instruction)
		{
			PlaceRegisters(instruction.SourceLocation);
			GetOrMakeBlock().Instructions.Add(instruction);
		}
		
		private void PlaceRegisters(SourceLocation location)
		{
			foreach (var register in _unplacedRegisters.Values)
				register.SourceLocation = location;
			
			_unplacedRegisters.Clear();
		}
		
		private void PlaceRegisters(Value value, SourceLocation location)
		{
			foreach (var register in Operands.FindRegisters([value]))
			{
				if (!_unplacedRegisters.Remove(register, out var instruction))
					continue;
				
				instruction.SourceLocation = location;
				PlaceRegisters(register.Definition, location);
			}
		}
		
		private Value Operand(Value value)
		{
			var operation = Flatten(value);
			if (Operands.IsOperand(operation))
				return operation;
			
			return _typePool.NeedsDrop(operation.Type) && !IsPlaceValue(operation)
				? Consume(StoreTemporary(operation, "operand"))
				: Emit(operation);
		}
		
		private Value Emit(Value operation)
		{
			if (currentBlock is null)
				return new UndefValue(operation.Type);
			
			var instruction = new RegisterInstruction(new RegisterValue(nextRegister++, operation));
			currentBlock.Instructions.Add(instruction);
			_unplacedRegisters.Add(instruction.Register, instruction);
			return instruction.Register;
		}
		
		private Value Flatten(Value value) => Operands.IsFlat(value)
			? value
			: Operands.Rebuild(value, FlattenBase, Operand);
		
		private Value FlattenBase(Value target) => target is AccessValue or IndexerValue or EnumPayloadValue ||
		                                           IsPlaceValue(target)
			? Flatten(target)
			: Operand(target);
	}
}