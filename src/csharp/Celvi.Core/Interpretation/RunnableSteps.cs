using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Instantiation;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Interpretation;

internal static class RunnableSteps
{
	public static LoweredFunction OfExpression(IResolvedExpressionNode node, CopyScope scope,
		ConstantEvaluator evaluator, TypePool typePool)
	{
		var function = Lower(node, evaluator, typePool);
		return FunctionCopier.CopyToInterpret(function, function.Info, scope, typePool);
	}
	
	public static LoweredFunction Lower(IResolvedExpressionNode node, ConstantEvaluator evaluator, TypePool typePool)
	{
		var syntax = new GeneratedNode(node.Syntax.SourceLocation);
		var symbol = new FunctionSymbol("constant$", syntax, Visibility.Module, null, [], FunctionKind.Free);
		var info = new FunctionInfo(null, symbol, new([], node.Type), null, null, null);
		var body = new ResolvedExpressionStatementNode(new ResolvedReturnExpressionNode(node, node.Syntax),
			new ExpressionStatementNode(node.Syntax));
		
		return Lower(new ResolvedFunctionNode(info, body, syntax), evaluator, typePool);
	}
	
	public static LoweredFunction Lower(ResolvedFunctionNode node, ConstantEvaluator evaluator, TypePool typePool)
	{
		var function = Lowerer.LowerToInterpret(node, evaluator, typePool);
		function.Normalize();
		new MemoryChecker(typePool, evaluator, new()).Check(function);
		return function;
	}
}