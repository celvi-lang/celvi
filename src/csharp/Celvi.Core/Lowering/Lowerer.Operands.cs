using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private enum Passing
		{
			Read,
			Place,
			Consume
		}
		
		private List<Value> LowerOperands(IReadOnlyList<IResolvedExpressionNode> operands,
			Func<int, Passing>? passing = null, bool isPlaceOperator = false, Func<Value, Value>? read = null)
		{
			var values = new List<Value>(operands.Count);
			for (var i = 0; i < operands.Count; i++)
			{
				var mode = passing?.Invoke(i) ?? Passing.Read;
				var value = mode switch
				{
					Passing.Place => LowerAddress(operands[i]),
					Passing.Consume => Consume(VisitNode(operands[i])),
					_ => VisitNode(operands[i])
				};
				
				var isPending = mode == Passing.Place || operands[i] is ResolvedMutArgumentExpressionNode ||
				                i == 0 && isPlaceOperator && IsPlaceValue(value);
				
				values.Add(isPending ? value : Operand(read?.Invoke(value) ?? value));
				if (values[i] is not MoveValue move || MovesTemporary(move))
					continue;
				
				if (isPlaceOperator)
					values[i] = Consume(StoreTemporary(move, "operand"));
				else
					_pendingMoves.Add(new(values, i, CurrentScopeId));
			}
			
			for (var i = 0; i < values.Count && !isPlaceOperator; i++)
				values[i] = Operand(values[i]);
			
			_pendingMoves.RemoveAll(move => move.Operands == values);
			return values;
		}
		
		private static Passing GetPassing(ParameterMode mode) =>
			TypePool.PassesByPointer(mode) ? Passing.Place
			: mode == ParameterMode.Value ? Passing.Consume
			: Passing.Read;
		
		public Value Visit(ResolvedOwnExpressionNode node) => new MoveValue(VisitPlace(node.Value));
		
		private Value Consume(Value value) =>
			!_typePool.IsCopy(value.Type) && IsPlaceValue(value)
				? new MoveValue(value)
				: value;
		
		private static bool IsPlaceValue(Value value) => value switch
		{
			VariableValue or GlobalValue or UnaryOpValue { Op: UnaryOperation.Dereference } => true,
			AccessValue { Member: FieldSymbol } v => IsPlaceValue(v.Target),
			IndexerValue { Target.Type: StringType } => true,
			IndexerValue v => IsPlaceValue(v.Target),
			EnumPayloadValue v => IsPlaceValue(v.Target),
			_ => false
		};
	}
}