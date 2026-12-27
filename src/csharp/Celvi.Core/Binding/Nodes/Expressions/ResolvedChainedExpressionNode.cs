using System.Collections.Immutable;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding.Nodes;

public sealed class ResolvedChainedExpressionNode
(
	TypeSymbol type,
	ImmutableArray<ResolvedHeldExpressionNode> operands,
	ImmutableArray<IResolvedExpressionNode> links,
	IExpressionNode syntax
) : IResolvedExpressionNode
{
	public TypeSymbol Type { get; } = type;
	public ImmutableArray<ResolvedHeldExpressionNode> Operands { get; } = operands;
	public ImmutableArray<IResolvedExpressionNode> Links { get; } = links;
	public IExpressionNode Syntax { get; } = syntax;
}