using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedQuestionExpressionNode node)
		{
			var operand = Consume(VisitNode(node.Operand));
			Declare(node.Self, operand, node.Syntax.SourceLocation, CurrentScopeId);
			if (node.Body is not { } body)
			{
				_function.InlinedBodies.Add(node.Statement!.Syntax.SourceLocation);
				VisitNode(node.Statement);
				return new UndefValue(node.Type);
			}
			
			_function.InlinedBodies.Add(body.Syntax.SourceLocation);
			return VisitNode(body);
		}
	}
}