using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedTrapExpressionNode node)
		{
			End(new UnreachableTerminator(node.Syntax.SourceLocation) { Traps = true });
			return new UndefValue(node.Type);
		}
	}
}