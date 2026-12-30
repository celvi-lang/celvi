using System.Collections.Immutable;
using Celvi.Core.Text;

namespace Celvi.Core.Syntax.Nodes;

public sealed class BrokenExpressionNode
(
	IExpressionNode? value,
	ImmutableArray<IExpressionNode> parts,
	SourceLocation sourceLocation
) : IExpressionNode
{
	public IExpressionNode? Value { get; } = value;
	public ImmutableArray<IExpressionNode> Parts { get; } = parts;
	public SourceLocation SourceLocation { get; } = sourceLocation;
	public bool IsContained => true;
}