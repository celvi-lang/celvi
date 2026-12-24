using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public void Visit(ResolvedDeferStatementNode node) => _scopeExits[BlockScopeId].Add(new(null, node.Body));
		
		private void LowerDeferred(IResolvedStatementNode body)
		{
			var statement = currentStatement;
			currentStatement = null;
			BeginScope(body.Syntax.SourceLocation);
			VisitNode(body);
			EndCurrentScope();
			currentStatement = statement;
		}
	}
}