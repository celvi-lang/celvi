using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private void LowerBranch(IResolvedExpressionNode condition, BasicBlock trueBlock, BasicBlock falseBlock)
		{
			var location = condition.Syntax.SourceLocation;
			if (Binds(condition) || _evaluator.EvaluateWithoutDrops(condition) is null)
			{
				switch (condition)
				{
					case ResolvedBinaryOpExpressionNode
					{
						Operation: NativeImpl { Op: TokenType.OpAmpersandAmpersand or TokenType.OpBarBar } operation
					} node:
					{
						var rightBlock = CreateBlock("cond_right");
						if (operation.Op == TokenType.OpAmpersandAmpersand)
							LowerBranch(node.Left, rightBlock, falseBlock);
						else
							LowerBranch(node.Left, trueBlock, rightBlock);
						
						currentBlock = rightBlock;
						LowerBranch(node.Right, trueBlock, falseBlock);
						return;
					}
					
					case ResolvedUnaryOpExpressionNode { Operation: NativeImpl { Op: TokenType.OpBang } } node:
						LowerBranch(node.Operand, falseBlock, trueBlock);
						return;
					
					case ResolvedIsExpressionNode node when IsMetadataTest(node.Pattern):
						LowerMetadataBranch(node, trueBlock, falseBlock);
						return;
					
					case ResolvedIsExpressionNode node when !IsSimpleTest(node.Pattern):
					{
						var scrutinee = node.Pattern.TestedType is not null
							? LowerDynAddress(node.Value)
							: LowerScrutinee(node.Value);
						
						var bindBlock = CreateBlock("is_bind");
						LowerPatternTest(scrutinee, node.Pattern, bindBlock, falseBlock);
						currentBlock = bindBlock;
						BindPattern(scrutinee, node.Pattern, node.OwnsValue, node.OwnsValue);
						if (node.OwnsValue)
							ReleaseScrutinee(scrutinee, node.Pattern, false);
						
						End(new BranchTerminator(trueBlock, location));
						return;
					}
				}
			}
			
			GetOrMakeBlock();
			var value = VisitNode(condition);
			if (currentBlock is not null)
				Branch(value, trueBlock, falseBlock, location);
		}
		
		private static bool Binds(IResolvedExpressionNode condition) => condition switch
		{
			ResolvedBinaryOpExpressionNode
			{
				Operation: NativeImpl { Op: TokenType.OpAmpersandAmpersand or TokenType.OpBarBar }
			} node => Binds(node.Left) || Binds(node.Right),
			ResolvedUnaryOpExpressionNode
			{
				Operation: NativeImpl { Op: TokenType.OpBang }
			} node => Binds(node.Operand),
			ResolvedIsExpressionNode node => node.Pattern.AllBindings.Any(),
			_ => false
		};
		
		private static bool IsShortCircuitOp(OperationImpl? op) =>
			op is NativeImpl { Op: TokenType.OpAmpersandAmpersand or TokenType.OpBarBar };
		
		private VariableValue LowerShortCircuit(IResolvedExpressionNode leftNode, TokenType op,
			IResolvedExpressionNode rightNode)
		{
			var sourceLocation = Join(leftNode.Syntax.SourceLocation, rightNode.Syntax.SourceLocation);
			
			var resultSymbol = CreateTempSymbol(NativeSymbols.Bool, "sc_result");
			Declare(resultSymbol, new UndefValue(NativeSymbols.Bool), leftNode.Syntax.SourceLocation, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, NativeSymbols.Bool), sourceLocation);
			
			var rightBlock = CreateBlock("sc_right");
			var skipBlock = CreateBlock("sc_skip");
			var mergeBlock = CreateBlock("sc_merge");
			
			var isAnd = op == TokenType.OpAmpersandAmpersand;
			LowerBranch(leftNode, isAnd ? rightBlock : skipBlock, isAnd ? skipBlock : rightBlock);
			
			skipBlock.Instructions.Add(new AssignInstruction(result, isAnd ? ConstantValue.False : ConstantValue.True,
				sourceLocation));
			
			skipBlock.SetTerminator(new BranchTerminator(mergeBlock, leftNode.Syntax.SourceLocation));
			
			currentBlock = rightBlock;
			var right = VisitNode(rightNode);
			
			if (currentBlock is not null)
			{
				Assign(result, right, sourceLocation);
				currentBlock.FillTerminator(new BranchTerminator(mergeBlock, rightNode.Syntax.SourceLocation));
			}
			
			ContinueWith(mergeBlock);
			return result;
		}
		
		private static SourceLocation Join(SourceLocation left, SourceLocation right)
		{
			var (source, range) = left;
			range = range.Join(right.Range);
			return new(source, range);
		}
	}
}