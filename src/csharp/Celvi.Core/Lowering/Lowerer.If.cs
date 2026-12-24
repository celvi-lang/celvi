using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public void Visit(ResolvedIfStatementNode node)
		{
			var scope = BeginScope(node.Syntax.SourceLocation, ScopeKind.Statement);
			var thenBlock = CreateBlock("then");
			var elseBlock = node.Else is null ? null : CreateBlock("else");
			var mergeBlock = CreateBlock("merge");
			var endsEarly = !Binds(node.Condition);
			var skipBlock = endsEarly && elseBlock is null ? CreateBlock("skip") : null;
			
			LowerBranch(node.Condition, thenBlock, elseBlock ?? skipBlock ?? mergeBlock);
			if (endsEarly)
			{
				_activeScopes.Pop();
				EndScope(thenBlock, scope);
				if (elseBlock is not null)
					EndScope(elseBlock, scope);
				
				if (skipBlock is not null)
					ExitScope(skipBlock, scope, mergeBlock);
			}
			
			// Then block
			currentBlock = thenBlock;
			VisitBody(node.Then);
			currentBlock?.FillTerminator(new BranchTerminator(mergeBlock, node.Syntax.SourceLocation));
			
			// Else block
			if (node.Else is { } @else)
			{
				currentBlock = elseBlock!;
				VisitBody(@else);
				currentBlock?.FillTerminator(new BranchTerminator(mergeBlock, node.Syntax.SourceLocation));
			}
			
			// Finish
			ContinueWith(mergeBlock);
			if (!endsEarly)
				EndCurrentScope();
		}
	}
}