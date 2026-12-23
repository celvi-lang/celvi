using Celvi.Core.Text;

namespace Celvi.Core.Syntax.Nodes;

public sealed class IndexedTypeNode(IndexerExpressionNode item) : ITypeNode
{
	public IndexerExpressionNode Item { get; } = item;
	public SourceLocation SourceLocation => Item.SourceLocation;
}