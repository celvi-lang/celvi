using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedInterpolatedStringExpressionNode node)
	{
		foreach (var value in node.Values)
			VisitNode(value);
	}
	
	public void Visit(ResolvedFStrExpressionNode node)
	{
		if (node.Text is { } text)
			VisitNode(text);
		
		foreach (var value in node.Values)
			VisitNode(value);
	}
	
	public void Visit(ResolvedFStrPartExpressionNode node)
	{
		VisitNode(node.Target);
		VisitNode(node.Index);
	}
}