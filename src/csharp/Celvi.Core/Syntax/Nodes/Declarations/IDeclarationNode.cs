namespace Celvi.Core.Syntax.Nodes;

public interface IDeclarationNode : ISyntaxNode
{
	IEnumerable<IDeclarationNode> OwnedDeclarations => [];
}

[TreeVisitor<IDeclarationNode>]
public partial interface IDeclarationNodeVisitor<out T>;