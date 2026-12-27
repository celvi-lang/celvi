using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedStatementNode Visit(WhileStatementNode node)
	{
		var condition = VisitNode(node.Condition, NativeSymbols.Bool);
		
		var symbol = CreateLabel(node.Label);
		var scope = CurrentScope.With(GetTrueBindings(condition)).With(symbol);
		var body = VisitLoopBody(node.Body, CurrentResolutionContext with { LocalScope = scope }, condition);
		return new ResolvedWhileStatementNode(condition, body, symbol, node);
	}
	
	public IResolvedStatementNode Visit(DoWhileStatementNode node)
	{
		var condition = VisitNode(node.Condition, NativeSymbols.Bool);
		
		var symbol = CreateLabel(node.Label);
		var body = VisitLoopBody(node.Body, CurrentResolutionContext with { LocalScope = CurrentScope.With(symbol) });
		return new ResolvedDoWhileStatementNode(body, condition, symbol, node);
	}
	
	public IResolvedStatementNode Visit(LoopStatementNode node)
	{
		var symbol = CreateLabel(node.Label);
		var body = VisitLoopBody(node.Body, CurrentResolutionContext with { LocalScope = CurrentScope.With(symbol) });
		return new ResolvedLoopStatementNode(body, symbol, node);
	}
	
	public IResolvedExpressionNode Visit(BreakExpressionNode node)
	{
		var (label, error) = ResolveLabel(node, node.Label);
		return error ?? (IResolvedExpressionNode)new ResolvedBreakExpressionNode(label, node);
	}
	
	public IResolvedExpressionNode Visit(ContinueExpressionNode node)
	{
		var (label, error) = ResolveLabel(node, node.Label);
		return error ?? (IResolvedExpressionNode)new ResolvedContinueExpressionNode(label, node);
	}
	
	private (LabelSymbol? Label, ResolvedInvalidExpressionNode? Error) ResolveLabel(IExpressionNode node,
		IExpressionNode? labelNode)
	{
		if (labelNode is null)
			return (null, null);
		
		if (labelNode is not VarExpressionNode varExpr)
			return (null, Error(node, "Expected a label", null, labelNode));
		
		var name = varExpr.Identifier.Text;
		if (Probe?.Covers(varExpr.Identifier) == true)
			Probe.Capture(CompletionPlace.Label, CurrentScope.Labels
				.FirstOfEach(static label => label.Name)
				.Select(static label => new CompletionCandidate(label)), null);
		
		if (CurrentScope.ResolveLabel(name) is { } label)
			return (label, null);
		
		if (CurrentResolutionContext.Resolve(name) is not null)
			return (null, Error(node, $"'{name}' is not a label", null, varExpr));
		
		var labels = CurrentScope.Labels.Select(static label => label.Name).ToOrderedSet();
		return (null, Error(node, DiagnosticReporter.ReportUndefinedSymbol(labelNode, name, [labels]), null));
	}
	
	private static LabelSymbol? CreateLabel(Token? label) => label is { } name ? new(name) : null;
	
	private IResolvedStatementNode VisitLoopBody(IStatementNode body, ResolutionContext context,
		IResolvedExpressionNode? condition = null)
	{
		_resolutionContexts.Push(context);
		ReportWholeBody(body);
		_openLoops.Add(loopCount++);
		var resolved = WithNarrowings(condition, true, () => VisitNode(body));
		_openLoops.RemoveAt(_openLoops.Count - 1);
		_resolutionContexts.Pop();
		return resolved;
	}
}