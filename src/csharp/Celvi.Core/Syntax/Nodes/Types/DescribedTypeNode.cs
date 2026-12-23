using Celvi.Core.Text;

namespace Celvi.Core.Syntax.Nodes;

public sealed class DescribedTypeNode(SourceLocation sourceLocation, ITypeNode target, Token member) : ITypeNode
{
	public SourceLocation SourceLocation { get; } = sourceLocation;
	public ITypeNode Target { get; } = target;
	public Token Member { get; } = member;
	public IExpressionNode? Index { get; init; }
}