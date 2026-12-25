using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding.Nodes;

public sealed class ResolvedLiteralExpressionNode(TypeSymbol type, object? value, IExpressionNode syntax)
	: IResolvedExpressionNode
{
	public TypeSymbol Type { get; } = type;
	public object? Value { get; } = value;
	public IExpressionNode Syntax { get; } = syntax;
	public UntypedType? UntypedSource { get; init; }
	public LiteralFold? Fold { get; init; }
	public ImmutableArray<IResolvedExpressionNode> Parts { get; init; } = [];
	
	public BigInteger? IntegerValue => IntegerConstant.Unbox(Value);
}

public sealed class LiteralFold(TokenType op, ImmutableArray<ResolvedLiteralExpressionNode> operands)
{
	public TokenType Op { get; } = op;
	public ImmutableArray<ResolvedLiteralExpressionNode> Operands { get; } = operands;
	public Dictionary<IntegerType, BigInteger?> Values { get; } = [];
}