using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedConversionExpressionNode node) => new ConversionValue(
			node.Conversion is CallableConversion ? TakeCallableAddress(node.Source) : VisitNode(node.Source),
			node.Conversion, node.Syntax.SourceLocation);
	}
}