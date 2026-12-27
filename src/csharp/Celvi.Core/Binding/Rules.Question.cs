using Celvi.Core.Binding.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedQuestionExpressionNode node)
	{
		VisitConsumed(node.Operand);
		if (deferLabels is not null)
		{
			Diagnostics.Error(node.Syntax.SourceLocation, "Cannot use '?' in 'defer'");
			return;
		}
		
		var (breaks, continues) = (breakDepth, continueDepth);
		(breakDepth, continueDepth) = (0, 0);
		var captured = new List<Diagnostic>();
		var previous = Diagnostics.Redirect(captured);
		if (node.Body is { } body)
			VisitNode(body);
		else if (node.Statement is { } statement)
			VisitNode(statement);
		
		Diagnostics.Redirect(previous);
		(breakDepth, continueDepth) = (breaks, continues);
		if (currentDeclaration is { } user)
			_inlinedUses.Add(new(user, currentDiagnostics, node.Operator, captured));
	}
}