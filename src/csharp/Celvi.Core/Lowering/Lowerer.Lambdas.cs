using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedClosureExpressionNode node) => new ClosureValue(node.Function,
			node.Captures.Select((capture, i) => CaptureValue(capture, node.Function.Symbol.Captures[i])), node.Type,
			node.Syntax.SourceLocation);
		
		private Value CaptureValue(IResolvedExpressionNode capture, LocalVariableSymbol binding)
		{
			var value = VisitPlace(capture);
			if (!_typePool.IsCopy(capture.Type))
				return new MoveValue(value);
			
			return binding.FirstWrite is { } write ? new MoveValue(value) { CopyWrite = write } : value;
		}
		
		public Value Visit(ResolvedFunctionGroupExpressionNode node) => throw new InvalidOperationException();
		
		public Value Visit(ResolvedFunctionReferenceExpressionNode node) =>
			new FunctionReferenceValue(node.Function, node.Type, node.Syntax.SourceLocation);
	}
}