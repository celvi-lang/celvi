using Celvi.Core.Binding.Nodes;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedStatementNode Visit(DropStatementNode node) =>
		new ResolvedDropStatementNode(VisitNode(node.Target, null), node);
}