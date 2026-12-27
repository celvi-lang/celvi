using Celvi.Core.Binding.Nodes;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedStatementNode Visit(DeferStatementNode node)
	{
		_resolutionContexts.Push(CurrentResolutionContext);
		ReportWholeBody(node.Body);
		var body = VisitNode(node.Body);
		_resolutionContexts.Pop();
		return new ResolvedDeferStatementNode(body, node);
	}
}