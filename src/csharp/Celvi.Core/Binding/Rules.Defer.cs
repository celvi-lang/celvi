using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedDeferStatementNode node)
	{
		var outer = (breakDepth, continueDepth, deferLabels);
		(breakDepth, continueDepth, deferLabels) = (0, 0, []);
		VisitNode(node.Body);
		(breakDepth, continueDepth, deferLabels) = outer;
	}
}