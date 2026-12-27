using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedIndexerExpressionNode node)
	{
		if (FindIndexLimit(node.Target) is { } limit &&
		    evaluator.Evaluate(node.Index) is IntegerConstant { Value: var index } && index >= limit)
			Diagnostics.Error(node.Index.Syntax.SourceLocation,
				$"Index {index} is out of range for '{node.Target.Type.Name}'");
		
		VisitNode(node.Target);
		VisitNode(node.Index);
	}
	
	private BigInteger? FindIndexLimit(IResolvedExpressionNode target) => target.Type switch
	{
		ArrayType { Length.Sign: >= 0 } array => array.Length,
		StringType when evaluator.Evaluate(target) is StringConstant { Value: var text } &&
		                ConstantEvaluator.GetBytes(text) is { } bytes => bytes.Length,
		_ => null
	};
}