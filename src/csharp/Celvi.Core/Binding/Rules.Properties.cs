using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedPropertyExpressionNode node) => throw new InvalidOperationException();
	
	public void Visit(ResolvedPropertyAssignmentExpressionNode node)
	{
		if (node.Receiver is { } receiver)
		{
			if (node.Getter.Signature.GetMode(0) == ParameterMode.Mut ||
			    node.Setter.Signature.GetMode(0) == ParameterMode.Mut)
				CheckMutPlace(receiver);
			
			VisitNode(receiver);
		}
		
		if (node.Operation is not null && node.Op.Type is TokenType.OpSlashEqual or TokenType.OpPercentEqual)
			ReportIfAny(evaluator.FindZeroDivisor(node.Right));
		
		VisitNode(node.Right);
	}
}