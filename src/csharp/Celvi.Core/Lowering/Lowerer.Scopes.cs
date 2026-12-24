using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private enum ScopeKind
		{
			Block,
			Body,
			Arm,
			Condition,
			Statement
		}
		
		private readonly record struct ActiveScope(int Id, SourceLocation Location, ScopeKind Kind);
		
		private readonly record struct ScopeExit(VariableInfo? Dropped, IResolvedStatementNode? Deferred);
		
		private int BlockScopeId => _activeScopes
			.FirstOrDefault(static scope => scope.Kind is ScopeKind.Block or ScopeKind.Body or ScopeKind.Arm).Id;
		
		private int HoldingScopeId => _activeScopes
			.FirstOrDefault(static scope => scope.Kind is ScopeKind.Block or ScopeKind.Body or ScopeKind.Condition).Id;
		
		private ActiveScope BeginScope(SourceLocation location, ScopeKind kind = ScopeKind.Block)
		{
			var scope = new ActiveScope(++nextScopeId, location, kind);
			Append(new BeginScopeInstruction(scope.Id, location));
			_activeScopes.Push(scope);
			_scopeExits[scope.Id] = [];
			if (kind is ScopeKind.Body or ScopeKind.Condition or ScopeKind.Statement)
				_prunableScopes.Add(scope.Id);
			
			return scope;
		}
		
		private void ExitScope(BasicBlock block, ActiveScope scope, BasicBlock target)
		{
			EndScope(block, scope);
			block.SetTerminator(new BranchTerminator(target, scope.Location));
		}
		
		private void EndScope(BasicBlock block, ActiveScope scope)
		{
			SettleMoves();
			var location = scope.Location.End;
			foreach (var exit in Enumerable.Reverse(_scopeExits[scope.Id]).ToList())
			{
				if (exit.Dropped is { } variable)
				{
					block.Instructions.Add(new DropInstruction(new VariableValue(variable, location), location));
					continue;
				}
				
				currentBlock = block;
				LowerDeferred(exit.Deferred!);
				if (currentBlock is not { } next)
					return;
				
				block = next;
			}
			
			block.Instructions.Add(new EndScopeInstruction(scope.Id, location));
		}
		
		private void PruneEmptyScopes()
		{
			var used = _function.Blocks
				.SelectMany(static block => block.Instructions)
				.OfType<LocalVarInstruction>()
				.Select(static instruction => instruction.ScopeId)
				.ToHashSet();
			
			foreach (var block in _function.Blocks)
				block.Instructions.RemoveAll(instruction => instruction switch
				{
					BeginScopeInstruction i => IsEmptyTemporary(i.ScopeId),
					EndScopeInstruction i => IsEmptyTemporary(i.ScopeId),
					_ => false
				});
			
			return;
			
			bool IsEmptyTemporary(int scopeId) => _prunableScopes.Contains(scopeId) && !used.Contains(scopeId);
		}
		
		private void EndCurrentScope()
		{
			var scope = _activeScopes.Pop();
			
			if (currentBlock is { Terminator: UndefinedTerminator } block)
				EndScope(block, scope);
		}
		
		private void EmitScopeEndsToDepth(int targetDepth)
		{
			foreach (var scope in _activeScopes.Take(Math.Max(0, _activeScopes.Count - targetDepth)).ToList())
				EndScope(GetOrMakeBlock(), scope);
		}
		
		public void Visit(ResolvedBlockStatementNode node)
		{
			BeginScope(node.Syntax.SourceLocation);
			var parent = currentStatement;
			StatementStart? previous = null;
			foreach (var statement in node.Statements)
			{
				currentStatement = previous =
					new StatementStart(statement.Syntax.SourceLocation, GetOrMakeBlock(), parent, previous);
				
				_function.Statements.Add(currentStatement);
				VisitNode(statement);
			}
			
			currentStatement = parent;
			EndCurrentScope();
		}
	}
}