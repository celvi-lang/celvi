using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedRecordExpressionNode node)
	{
		foreach (var (field, value) in node.Fields)
		{
			ReportIfAny(ReportUnwritable(node.Type, field, value.Syntax.SourceLocation));
			VisitConsumed(value);
		}
	}
}