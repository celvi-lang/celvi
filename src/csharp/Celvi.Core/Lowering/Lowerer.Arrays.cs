using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedArrayExpressionNode node) => new ArrayValue((ArrayType)node.Type,
			LowerOperands(node.Values, static _ => Passing.Consume), node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedArrayBuildExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var id = NextLoopId();
			var make = StoreTemporary(Consume(VisitNode(node.Make)), "make", location);
			var resultSymbol = new LocalVariableSymbol(
				new(TokenType.Identifier, SourceLocation.None, $".t{NextTempId()}__built"), node.Type, true)
			{
				IsSynthesized = true,
				IsFilledInPlace = true
			};
			
			_temporaries.Add(resultSymbol);
			Declare(resultSymbol, new UndefValue(node.Type), location, CurrentScopeId);
			
			var index = StoreTemporary(MakeConstant(NativeSymbols.UIntSize, BigInteger.Zero), "index", location);
			var length = Operand(VisitNode(node.Length));
			var result = new VariableValue(new(resultSymbol, node.Type), location);
			var condBlock = CreateBlock($"build{id}_cond");
			var bodyBlock = CreateBlock($"build{id}_body");
			var doneBlock = CreateBlock($"build{id}_done");
			End(new BranchTerminator(condBlock, location));
			currentBlock = condBlock;
			Branch(new BinOpValue(NativeSymbols.Bool, index, length, BinaryOperation.Less, location), bodyBlock,
				doneBlock, location);
			
			currentBlock = bodyBlock;
			var element = ((ArrayType)node.Type).ElementType;
			var value = Diverge(new IndirectCallValue(make, [index], node.MakeType, location));
			if (currentBlock is not null)
			{
				Assign(new IndexerValue(element, result, index, location), Consume(value), location);
				Increment(index, condBlock);
			}
			
			currentBlock = doneBlock;
			return result;
		}
		
		public Value Visit(ResolvedIndexerExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var target = MaterializeTemporary(VisitNode(node.Target));
			if (node.Target.Type is not ArrayType || !IsPlaceValue(target))
				return new IndexerValue(node.Type, Operand(target), Operand(VisitNode(node.Index)), location);
			
			return new IndexerValue(node.Type, target, Operand(VisitNode(node.Index)), location);
		}
	}
}