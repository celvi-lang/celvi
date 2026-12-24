using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private readonly record struct PendingMove(List<Value> Operands, int Index, int ScopeId);
		
		private readonly OrderedDictionary<RegisterValue, RegisterInstruction> _unplacedRegisters = [];
		private readonly List<PendingMove> _pendingMoves = [];
		
		private void Evaluate(Value value)
		{
			GetOrMakeBlock();
			Append(new ExpressionInstruction(Flatten(value)));
		}
		
		private void Branch(Value condition, BasicBlock trueBlock, BasicBlock falseBlock, SourceLocation location)
		{
			GetOrMakeBlock();
			End(new ConditionalBranchTerminator(Operand(condition), trueBlock, falseBlock, location));
		}
		
		private void End(IBlockTerminator terminator)
		{
			SettleMoves();
			PlaceRegisters(Operands.Of(terminator), terminator.SourceLocation);
			GetOrMakeBlock().SetTerminator(terminator);
			currentBlock = null;
		}
		
		private void Append(IInstruction instruction)
		{
			SettleMoves();
			PlaceRegisters(Operands.Of(instruction), instruction.SourceLocation);
			GetOrMakeBlock().Instructions.Add(instruction);
		}
		
		private void SettleMoves()
		{
			var moves = _pendingMoves.ToList();
			_pendingMoves.Clear();
			foreach (var (operands, index, scopeId) in moves)
			{
				var move = operands[index];
				operands[index] = Consume(StoreTemporary(move, "operand", move.SourceLocation, scopeId));
			}
		}
		
		private void PlaceRegisters(IEnumerable<Value> operations, SourceLocation location)
		{
			PlaceOperands(operations, location);
			while (_unplacedRegisters.Count > 0)
			{
				var register = _unplacedRegisters.GetAt(_unplacedRegisters.Count - 1).Key;
				PlaceOperands([register], register.SourceLocation);
			}
		}
		
		private void PlaceOperands(IEnumerable<Value> operations, SourceLocation location)
		{
			foreach (var register in Operands.FindRegisters(operations))
			{
				if (!_unplacedRegisters.Remove(register, out var instruction))
					continue;
				
				instruction.SourceLocation = location;
				PlaceOperands([register.Definition], location);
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
			
			if (Operands.HasEffects(operation) || _pendingMoves.Any(move =>
				    Operands.FindRoot(((MoveValue)move.Operands[move.Index]).Place) is { } root &&
				    Operands.Mentions(operation, root)))
				SettleMoves();
			
			var instruction = new RegisterInstruction(_function.CreateRegister(operation));
			currentBlock.Instructions.Add(instruction);
			_unplacedRegisters.Add(instruction.Register, instruction);
			return instruction.Register;
		}
		
		private Value Flatten(Value value) => Operands.IsFlat(value) ? value : Rebuild(value);
		
		protected override Value MapOperand(Value operand) => Operand(operand);
		
		protected override Value MapPlace(Value target) => target is AccessValue or IndexerValue or EnumPayloadValue ||
		                                                   IsPlaceValue(target)
			? Flatten(target)
			: Operand(target);
	}
}