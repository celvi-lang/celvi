using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedEnumCaseExpressionNode node)
	{
		ReportIfAny(evaluator.FindOperationError(node));
		VisitConsumed(node.Payload);
	}
}