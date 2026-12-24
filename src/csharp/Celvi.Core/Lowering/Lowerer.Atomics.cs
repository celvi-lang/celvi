using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedAtomicExpressionNode node) => LowerAtomic(node, false);
		
		private AtomicValue LowerAtomic(ResolvedAtomicExpressionNode node, bool isDiscarded)
		{
			var operands = new[] { node.Pointer, node.Expected, node.Value };
			var values = new Queue<Value>(LowerOperands([..operands.OfType<IResolvedExpressionNode>()]));
			var lowered = operands.Select(operand => operand is null ? null : values.Dequeue()).ToArray();
			
			return new AtomicValue(node.Access, node.Ordering, lowered[0], node.Operation, lowered[1], lowered[2],
				node.Type, node.Syntax.SourceLocation) { IsDiscarded = isDiscarded };
		}
	}
}