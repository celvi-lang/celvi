using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedMatchStatementNode node)
	{
		VisitMatched(node.Value, node.IsMut);
		foreach (var arm in node.Arms)
		{
			VisitPatterns(arm.Patterns, arm.Guard);
			VisitNode(arm.Body);
		}
	}
	
	public void Visit(ResolvedMatchExpressionNode node)
	{
		VisitMatched(node.Value, node.IsMut);
		foreach (var arm in node.Arms)
		{
			VisitPatterns(arm.Patterns, arm.Guard);
			VisitConsumed(arm.Value);
		}
	}
	
	public void Visit(ResolvedIsExpressionNode node)
	{
		VisitMatched(node.Value, node.IsMut);
		VisitPattern(node.Pattern);
	}
	
	private void VisitMatched(IResolvedExpressionNode value, bool isMut)
	{
		if (isMut)
			CheckMutPlace(value);
		
		ReportRedundantOwn(value);
		VisitNode(value);
	}
	
	private void VisitPatterns(IEnumerable<ResolvedPattern> patterns, IResolvedExpressionNode? guard)
	{
		foreach (var pattern in patterns)
			VisitPattern(pattern);
		
		if (guard is not null)
			VisitNode(guard);
	}
	
	private void VisitPattern(ResolvedPattern pattern)
	{
		if (pattern.Test is { } test)
			VisitNode(test);
		
		foreach (var element in pattern.Elements.OfType<ResolvedPattern>())
			VisitPattern(element);
	}
}