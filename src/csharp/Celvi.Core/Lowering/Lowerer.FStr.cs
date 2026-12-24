using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedFStrExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var type = (FStrType)node.Type;
			if (node.Text is { } text)
				return new FStrValue(type, [], LowerAddress(text, true), null, 0, location);
			
			if (node.Values.IsEmpty)
				return new FStrValue(type, node.Texts, null, null, 0, location);
			
			var arrayType = _typePool.GetArrayType(_typePool.GetPointerType(type.Value, true), node.Values.Length);
			var elements = new ArrayValue(arrayType, LowerOperands(node.Values), location);
			var values = new UnaryOpValue(_typePool.GetPointerType(arrayType),
				HoldTemporary(elements, "fstr", location), UnaryOperation.AddressOf, location);
			
			return new FStrValue(type, node.Texts, null, values, node.Values.Length, location);
		}
		
		public Value Visit(ResolvedFStrPartExpressionNode node)
		{
			var target = Operand(VisitNode(node.Target));
			return new FStrPartValue(node.Type, target, node.Part, VisitNode(node.Index), node.Syntax.SourceLocation);
		}
		
		public Value Visit(ResolvedInterpolatedStringExpressionNode node) => throw new InvalidOperationException();
	}
}