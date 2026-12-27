using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private Dictionary<ResolvedHeldExpressionNode, Value> heldValues = [];
		
		public Value Visit(ResolvedChainedExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var resultSymbol = CreateTempSymbol(NativeSymbols.Bool, "chain_result");
			Declare(resultSymbol, new UndefValue(NativeSymbols.Bool), location, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, NativeSymbols.Bool), location);
			var mergeBlock = CreateBlock("chain_merge");
			var outer = heldValues;
			heldValues = [];
			VisitNode(node.Operands[0]);
			for (var i = 0; i < node.Links.Length; i++)
			{
				VisitNode(node.Operands[i + 1]);
				var comparison = VisitNode(node.Links[i]);
				if (i == node.Links.Length - 1)
				{
					Assign(result, comparison, location);
					End(new BranchTerminator(mergeBlock, location));
					continue;
				}
				
				var nextBlock = CreateBlock("chain_next");
				var falseBlock = CreateBlock("chain_false");
				Branch(comparison, nextBlock, falseBlock, location);
				currentBlock = falseBlock;
				Assign(result, ConstantValue.False, location);
				End(new BranchTerminator(mergeBlock, location));
				currentBlock = nextBlock;
			}
			
			heldValues = outer;
			ContinueWith(mergeBlock);
			return result;
		}
		
		public Value Visit(ResolvedHeldExpressionNode node)
		{
			if (heldValues.TryGetValue(node, out var held))
				return held;
			
			var value = VisitNode(node.Value);
			GetOrMakeBlock();
			return heldValues[node] = (node.IsLent || !_typePool.IsCopy(value.Type)) && IsPlaceValue(value)
				? value
				: Hold(value, "chain_operand");
		}
	}
}