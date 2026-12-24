using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedEnumCaseExpressionNode node) => new EnumValue((EnumSymbol)node.Type, node.Case,
			LowerOperands(node.Payload, static _ => Passing.Consume), node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedCaseNameExpressionNode node) => throw new InvalidOperationException();
	}
}