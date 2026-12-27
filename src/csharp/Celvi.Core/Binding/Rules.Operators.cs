using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedUnaryOpExpressionNode node) => VisitUnary(node, true);
	
	private void VisitUnary(ResolvedUnaryOpExpressionNode node, bool isWritten)
	{
		var isWritable = node.Operation?.Op == TokenType.OpAt && node.Type is not PointerType { IsReadOnly: true };
		if (isWritable && isWritten)
			RecordWritable(node.Operand);
		
		if (isWritable)
			ReportIfAny(ReportUnwritable(SkipAssignment(node.Operand)));
		
		VisitNode(node.Operand);
		ReportIfAny(evaluator.FindOperationError(node));
	}
	
	public void Visit(ResolvedBinaryOpExpressionNode node)
	{
		if (node.Operation is PointerDifferenceImpl { PointerType.BaseType: var element } &&
		    element != NativeSymbols.Void && element != NativeSymbols.Invalid && evaluator.HasNoSize(element))
			Diagnostics.Error(node.Syntax.SourceLocation,
				$"Cannot subtract pointers to zero-size type '{element.Name}'");
		
		VisitNode(node.Left);
		VisitNode(node.Right);
		ReportIfAny(evaluator.FindOperationError(node));
	}
	
	public void Visit(ResolvedChainedExpressionNode node)
	{
		foreach (var operand in node.Operands)
			VisitNode(operand.Value);
		
		foreach (var link in node.Links)
			VisitNode(link);
	}
	
	public void Visit(ResolvedHeldExpressionNode node)
	{
	}
	
	public void Visit(ResolvedConversionExpressionNode node)
	{
		if (node is
		    {
			    Type: PointerType { IsReadOnly: true },
			    Source: ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpAt } address
		    })
			VisitUnary(address, false);
		else
			VisitNode(node.Source);
		
		ReportIfAny(evaluator.FindOperationError(node));
	}
}