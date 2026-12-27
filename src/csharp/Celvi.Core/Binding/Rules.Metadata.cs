using Celvi.Core.Binding.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedMetadataExpressionNode node)
	{
		if (node.Subject is { } subject)
			VisitNode(subject);
	}
	
	public void Visit(ResolvedMetadataLoopStatementNode node) => VisitLoopBody(node.Body, node.Label);
	
	public void Visit(ResolvedTypeOfExpressionNode node) => ReportRunTimeMetadata(node);
	
	public void Visit(ResolvedVarExpressionNode node)
	{
		if (TypePool.IsMetadataType(node.Type))
			ReportRunTimeMetadata(node);
	}
	
	private void ReportRunTimeMetadata(IResolvedExpressionNode node) => Diagnostics.Add(
		new(DiagnosticSeverity.Error, node.Syntax.SourceLocation, $"Cannot use '{node.Type.Name}' at run time"));
}