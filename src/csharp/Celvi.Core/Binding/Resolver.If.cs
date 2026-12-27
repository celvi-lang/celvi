using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedStatementNode Visit(IfStatementNode node)
	{
		var condition = VisitNode(node.Condition, NativeSymbols.Bool);
		if (FoldCopyCondition(condition) is { } taken)
		{
			var branch = taken ? node.Then : node.Else;
			return branch is null
				? new ResolvedBlockStatementNode([], node)
				: WithNarrowings(condition, taken, () => VisitInScope(branch, GetBindings(condition, taken)));
		}
		
		ReportWholeBody(node.Then);
		var then = WithNarrowings(condition, true, () => VisitInScope(node.Then, GetBindings(condition, true)));
		
		if (node.Else is { } elseNode)
			ReportWholeBody(elseNode);
		
		var @else = node.Else is null
			? null
			: WithNarrowings(condition, false, () => VisitInScope(node.Else, GetBindings(condition, false)));
		
		return new ResolvedIfStatementNode(condition, then, @else, node);
	}
	
	private bool? FoldCopyCondition(IResolvedExpressionNode condition)
	{
		if (CurrentResolutionContext.Template?.Binding is not { IsEmpty: false } binding || IsInvalid(condition))
			return null;
		
		return _evaluator.InCopy(binding, () => _evaluator.FindConstantError(condition) is null &&
		                                        _evaluator.EvaluateRequired(condition) is BoolConstant
		                                        {
			                                        Value: var value
		                                        }
			? value
			: (bool?)null);
	}
}