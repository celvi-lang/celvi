using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Instantiation;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Interpretation;

internal sealed class RunnableSteps(ConstantEvaluator evaluator, TypePool typePool)
{
	public LoweredFunction OfFunction(FunctionInfo function, ConstantBody body) => typePool.GetConstantSteps(function,
		() => Lower(body.Node),
		source => FunctionCopier.CopyToInterpret(source, function, CopyScope.Of(function, typePool), typePool));
	
	public LoweredFunction OfExpression(IResolvedExpressionNode node, CopyScope scope)
	{
		var syntax = new GeneratedNode(node.Syntax.SourceLocation);
		var symbol = new FunctionSymbol("constant$", syntax, Visibility.Module, null, [], FunctionKind.Free);
		var info = new FunctionInfo(null, symbol, new([], node.Type), null, null, null);
		var body = new ResolvedExpressionStatementNode(new ResolvedReturnExpressionNode(node, node.Syntax),
			new ExpressionStatementNode(node.Syntax));
		
		return FunctionCopier.CopyToInterpret(Lower(new(info, body, syntax)), info, scope, typePool);
	}
	
	private LoweredFunction Lower(ResolvedFunctionNode node)
	{
		var function = Lowerer.LowerToInterpret(node, evaluator, typePool);
		function.Normalize();
		new MemoryChecker(typePool, evaluator, new()).Check(function);
		return function;
	}
}