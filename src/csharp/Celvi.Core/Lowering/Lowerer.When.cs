using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedErasedCallExpressionNode node)
		{
			LowerErasedCall(node);
			return new UndefValue(node.Type);
		}
		
		private void LowerErasedCall(ResolvedErasedCallExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var erasedBlock = CreateBlock("erased");
			var skippedBlock = CreateBlock("skipped");
			var afterBlock = CreateBlock("after_erased");
			var blockCount = _function.Blocks.Count;
			End(new ConditionalBranchTerminator(NotRunValue.Instance, erasedBlock, skippedBlock, location));
			
			currentBlock = erasedBlock;
			BeginScope(location, ScopeKind.Statement);
			var call = VisitNode(node.Call);
			if (currentBlock is not null)
			{
				if (_typePool.NeedsDrop(call.Type))
					StoreTemporary(call, "discard");
				else
					Evaluate(call);
			}
			
			EndCurrentScope();
			currentBlock?.FillTerminator(new BranchTerminator(afterBlock, location));
			
			currentBlock = skippedBlock;
			var moves = new SkippedMoves(_function, erasedBlock, _function.Blocks.Skip(blockCount), _typePool).Find();
			foreach (var move in moves)
				DropSkipped(move);
			
			currentBlock.FillTerminator(new BranchTerminator(afterBlock, location));
			ContinueWith(afterBlock);
		}
		
		private void DropSkipped(SkippedMove move)
		{
			var keptBlock = move.Guards.Count > 0 ? CreateBlock("kept") : null;
			foreach (var guard in move.Guards)
			{
				var movedBlock = CreateBlock("moved");
				End(guard.Redirect(Operand(guard.Condition), movedBlock, keptBlock!));
				currentBlock = movedBlock;
			}
			
			var location = move.Place.SourceLocation;
			Drop(move.Place, location, leavesEmpty: true);
			if (keptBlock is null)
				return;
			
			End(new BranchTerminator(keptBlock, location));
			currentBlock = keptBlock;
		}
	}
}