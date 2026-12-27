using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding.Nodes;

public sealed class ResolvedHeldExpressionNode(IResolvedExpressionNode value) : IResolvedExpressionNode
{
	public IResolvedExpressionNode Value { get; } = value;
	public bool IsLent { get; init; }
	public TypeSymbol Type { get; } = value.Type;
	public IExpressionNode Syntax { get; } = value.Syntax;
}