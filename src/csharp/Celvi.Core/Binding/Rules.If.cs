using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedIfStatementNode node)
	{
		VisitNode(node.Condition);
		VisitNode(node.Then);
		
		if (node.Else is { } @else)
			VisitNode(@else);
	}
}