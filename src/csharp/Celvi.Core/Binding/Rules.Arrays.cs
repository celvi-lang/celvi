using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedArrayExpressionNode node) => VisitConsumed(node.Values);
	
	public void Visit(ResolvedArrayBuildExpressionNode node)
	{
		VisitNode(node.Make);
		VisitNode(node.Length);
	}
}