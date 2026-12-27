using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedGlobalNode node)
	{
		if (node.Info.Initializer is { } initializer)
			Contain(node, () => CheckGlobal(node, initializer));
	}
	
	private void CheckGlobal(ResolvedGlobalNode node, IResolvedExpressionNode initializer)
	{
		if (initializer is ResolvedUndefExpressionNode)
		{
			Diagnostics.Error(initializer.Syntax.SourceLocation,
				$"Cannot use 'undef' on {DescribeGlobals(node.Info.Symbol)}");
			
			return;
		}
		
		VisitNode(initializer);
		if (node.Info.Value is not null || FindNonConstant(initializer) is not { } blocking)
			return;
		
		Diagnostics.Error(blocking.Syntax.SourceLocation,
			$"The initial value of '{node.Info.Symbol.Name}' must be a constant");
	}
	
	private IResolvedExpressionNode? FindNonConstant(IResolvedExpressionNode node)
	{
		if (evaluator.EvaluateRequired(node) is not null)
			return null;
		
		if (!CanFold(node))
			return node;
		
		return ConstantEvaluator.GetOperands(node).Select(FindNonConstant).FirstOrDefault(static n => n is not null) ??
		       (evaluator.FindConstantError(node) is null ? node : null);
	}
	
	private static bool CanFold(IResolvedExpressionNode node) => node switch
	{
		ResolvedUnaryOpExpressionNode { Operation: NativeImpl { Op: not (TokenType.OpAt or TokenType.OpStar) } } =>
			true,
		ResolvedUnaryOpExpressionNode => false,
		ResolvedBinaryOpExpressionNode { Operation: NativeImpl } => true,
		ResolvedBinaryOpExpressionNode => false,
		ResolvedChainedExpressionNode n => n.Links.All(CanFold),
		_ => true
	};
}