using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedWhileStatementNode node)
	{
		VisitNode(node.Condition);
		VisitLoopBody(node.Body, node.Label);
	}
	
	public void Visit(ResolvedDoWhileStatementNode node)
	{
		VisitNode(node.Condition);
		VisitLoopBody(node.Body, node.Label);
	}
	
	public void Visit(ResolvedLoopStatementNode node) => VisitLoopBody(node.Body, node.Label);
	
	public void Visit(ResolvedRangeForStatementNode node)
	{
		VisitNode(node.Start);
		VisitNode(node.End);
		if (node.Source is { } source)
			VisitNode(source.Value);
		
		if (node.Element is { } element)
			VisitNode(element.Value);
		
		VisitLoopBody(node.Body, node.Label);
	}
	
	public void Visit(ResolvedCursorForStatementNode node)
	{
		VisitConsumed(node.Cursor.Value);
		VisitNode(node.Step);
		if (node.Element is { } element)
			VisitNode(element.Value);
		
		VisitLoopBody(node.Body, node.Label);
	}
	
	private void VisitLoopBody(IResolvedStatementNode body, LabelSymbol? label)
	{
		if (label is not null)
			deferLabels?.Add(label);
		
		continueDepth++;
		breakDepth++;
		VisitNode(body);
		breakDepth--;
		continueDepth--;
	}
	
	public void Visit(ResolvedBreakExpressionNode node) => CheckJump(node, node.Label, breakDepth, "break");
	
	public void Visit(ResolvedContinueExpressionNode node) => CheckJump(node, node.Label, continueDepth, "cont");
	
	private void CheckJump(IResolvedExpressionNode node, LabelSymbol? label, int depth, string keyword)
	{
		var leavesDefer = deferLabels is not null && (label is null ? depth <= 0 : !deferLabels.Contains(label));
		if (leavesDefer)
			Diagnostics.Error(node.Syntax.SourceLocation, $"Cannot use '{keyword}' to leave 'defer'");
		else if (depth <= 0)
			Diagnostics.Error(node.Syntax.SourceLocation, $"Cannot use '{keyword}' outside loops");
	}
}