using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private readonly record struct LoopContext
		(
			BasicBlock BreakTarget,
			BasicBlock ContinueTarget,
			int BreakDepth,
			int ContinueDepth
		);
		
		public void Visit(ResolvedWhileStatementNode node)
		{
			var id = NextLoopId();
			var condBlock = CreateBlock($"while{id}_cond");
			var bodyBlock = CreateBlock($"while{id}_body");
			var exitBlock = CreateBlock($"while{id}_exit");
			
			End(new BranchTerminator(condBlock, node.Syntax.SourceLocation));
			
			// Condition
			currentBlock = condBlock;
			var scopeDepth = _activeScopes.Count;
			var scope = BeginScope(node.Condition.Syntax.SourceLocation, ScopeKind.Condition);
			var doneBlock = CreateBlock($"while{id}_done");
			var endsEarly = !Binds(node.Condition);
			var enterBlock = endsEarly ? CreateBlock($"while{id}_enter") : bodyBlock;
			LowerBranch(node.Condition, enterBlock, doneBlock);
			ExitScope(doneBlock, scope, exitBlock);
			if (endsEarly && _holdingScopes.Contains(scope.Id))
			{
				endsEarly = false;
				enterBlock.SetTerminator(new BranchTerminator(bodyBlock, scope.Location));
			}
			
			if (endsEarly)
			{
				_activeScopes.Pop();
				ExitScope(enterBlock, scope, bodyBlock);
			}
			
			// Body
			currentBlock = bodyBlock;
			VisitInLoop(node.Body, exitBlock, condBlock, node.Label, scopeDepth, scopeDepth);
			if (!endsEarly)
				EndCurrentScope();
			
			currentBlock?.FillTerminator(new BranchTerminator(condBlock, node.Syntax.SourceLocation));
			
			ContinueWith(exitBlock);
		}
		
		public void Visit(ResolvedDoWhileStatementNode node)
		{
			var id = NextLoopId();
			var bodyBlock = CreateBlock($"dowhile{id}_body");
			var condBlock = CreateBlock($"dowhile{id}_cond");
			var exitBlock = CreateBlock($"dowhile{id}_exit");
			
			End(new BranchTerminator(bodyBlock, node.Syntax.SourceLocation));
			
			// Body
			currentBlock = bodyBlock;
			VisitInLoop(node.Body, exitBlock, condBlock, node.Label, _activeScopes.Count, _activeScopes.Count);
			currentBlock?.FillTerminator(new BranchTerminator(condBlock, node.Syntax.SourceLocation));
			
			// Condition
			currentBlock = condBlock;
			var scope = BeginScope(node.Condition.Syntax.SourceLocation, ScopeKind.Condition);
			var againBlock = CreateBlock($"dowhile{id}_again");
			var doneBlock = CreateBlock($"dowhile{id}_done");
			LowerBranch(node.Condition, againBlock, doneBlock);
			ExitScope(againBlock, scope, bodyBlock);
			ExitScope(doneBlock, scope, exitBlock);
			
			EndCurrentScope();
			ContinueWith(exitBlock);
		}
		
		public void Visit(ResolvedLoopStatementNode node)
		{
			var id = NextLoopId();
			var bodyBlock = CreateBlock($"loop{id}_body");
			var exitBlock = CreateBlock($"loop{id}_exit");
			
			End(new BranchTerminator(bodyBlock, node.Syntax.SourceLocation));
			
			// Body
			currentBlock = bodyBlock;
			VisitInLoop(node.Body, exitBlock, bodyBlock, node.Label, _activeScopes.Count, _activeScopes.Count);
			currentBlock?.FillTerminator(new BranchTerminator(bodyBlock, node.Syntax.SourceLocation));
			
			ContinueWith(exitBlock);
		}
		
		public Value Visit(ResolvedBreakExpressionNode node)
		{
			var context = GetLoopContext(node.Label);
			EmitScopeEndsToDepth(context.BreakDepth);
			End(new BranchTerminator(context.BreakTarget, node.Syntax.SourceLocation));
			return new UndefValue(node.Type);
		}
		
		public Value Visit(ResolvedContinueExpressionNode node)
		{
			var context = GetLoopContext(node.Label);
			EmitScopeEndsToDepth(context.ContinueDepth);
			End(new BranchTerminator(context.ContinueTarget, node.Syntax.SourceLocation));
			return new UndefValue(node.Type);
		}
		
		private void VisitInLoop(IResolvedStatementNode body, BasicBlock breakBlock, BasicBlock continueBlock,
			LabelSymbol? label, int breakDepth, int continueDepth)
		{
			var loopContext = new LoopContext(breakBlock, continueBlock, breakDepth, continueDepth);
			if (label is not null)
				_loopsByLabel[label] = loopContext;
			
			_loopStack.Push(loopContext);
			VisitBody(body);
			_loopStack.Pop();
		}
		
		private LoopContext GetLoopContext(LabelSymbol? label) => label is null
			? _loopStack.Peek()
			: _loopsByLabel[label];
	}
}