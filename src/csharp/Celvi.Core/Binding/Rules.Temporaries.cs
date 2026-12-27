using Celvi.Core.Binding.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	private const int LargeCopyBytes = 256;
	
	public void Visit(ResolvedTemporaryExpressionNode node)
	{
		VisitNode(node.Value);
		if (IsConstantPlace(node.Value))
			ReportLargeCopy(node);
		else
			CheckConsumed(node.Value);
	}
	
	private void ReportLargeCopy(ResolvedTemporaryExpressionNode node)
	{
		if (evaluator.FindSmallestByteSize(node.Type) is not { } size || size <= LargeCopyBytes)
			return;
		
		var message = TypePool.ContainsTypeParameters(node.Type)
			? $"May copy {size} bytes or more"
			: $"Copies {size} bytes";
		
		Diagnostics.Add(new(DiagnosticSeverity.Warning, node.Syntax.SourceLocation, message)
		{
			Lint = Lints.LargeConstantCopy
		});
	}
}