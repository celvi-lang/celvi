using Celvi.Core.Binding.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedAssignmentExpressionNode node) => LowerAssignment(node);
		
		private Value LowerAssignment(ResolvedAssignmentExpressionNode node)
		{
			var left = VisitPlace(node.Left);
			var dropsOld = !node.IsOwnStore && _typePool.NeedsDrop(node.Type);
			var right = Consume(VisitNode(node.Right));
			if (currentBlock is null)
				return left;
			
			if (node.Operation is not null || dropsOld || !Operands.IsFlat(left))
			{
				right = Hold(right, "assigned");
				left = Flatten(left);
			}
			
			var value = node.Operation is null
				? Consume(right)
				: LowerBinOp(left, node.Operation, right, node.Syntax.SourceLocation);
			
			if (dropsOld)
				Drop(left, node.Op.SourceLocation, isReassignment: true);
			
			Assign(left, value, node.Op.SourceLocation);
			return left;
		}
		
		private void Assign(Value target, Value value, SourceLocation location)
		{
			GetOrMakeBlock();
			value = Operands.IsFlat(target) ? Flatten(value) : Consume(Hold(value, "assigned"));
			Append(new AssignInstruction(Flatten(target), value, location));
		}
	}
}