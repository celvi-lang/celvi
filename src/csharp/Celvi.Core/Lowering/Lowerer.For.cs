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
		public void Visit(ResolvedRangeForStatementNode node)
		{
			var id = NextLoopId();
			var location = node.Syntax.SourceLocation;
			var breakDepth = _activeScopes.Count;
			var scope = BeginScope(location, ScopeKind.Statement);
			if (node.Source is { Symbol: var source, Value: var sourceValue })
			{
				var address = source.Type is not PointerType || sourceValue is ResolvedMutArgumentExpressionNode
					? VisitNode(sourceValue)
					: LowerAddress(sourceValue);
				
				Declare(source, address, location, scope.Id);
			}
			
			var type = node.Counter.Type;
			var counter = new VariableValue(new(node.Counter, type), location);
			var start = VisitNode(node.Start);
			Declare(node.Counter, start, location, scope.Id);
			DeclareIndex(node.Index, location, scope.Id);
			var end = Operand(VisitNode(node.End));
			
			var condBlock = CreateBlock($"for{id}_cond");
			var bodyBlock = CreateBlock($"for{id}_body");
			var latchBlock = CreateBlock($"for{id}_latch");
			var doneBlock = CreateBlock($"for{id}_done");
			var exitBlock = CreateBlock($"for{id}_exit");
			
			End(new BranchTerminator(condBlock, location));
			currentBlock = condBlock;
			Branch(new BinOpValue(NativeSymbols.Bool, counter, end,
					node.IsInclusive ? BinaryOperation.LessEqual : BinaryOperation.Less, location), bodyBlock,
				doneBlock,
				location);
			
			currentBlock = bodyBlock;
			LowerIteration(null, node.Element, node.Body, exitBlock, latchBlock, node.Label, breakDepth);
			currentBlock?.FillTerminator(new BranchTerminator(latchBlock, location));
			
			if (!latchBlock.HasPredecessor())
			{
				_function.Blocks.Remove(latchBlock);
			}
			else if (node.IsInclusive)
			{
				var stepBlock = CreateBlock($"for{id}_step");
				currentBlock = latchBlock;
				Branch(new BinOpValue(NativeSymbols.Bool, counter, end, BinaryOperation.Equal, location), doneBlock,
					stepBlock, location);
				
				currentBlock = stepBlock;
				Increment(counter, AdvanceIndex(node.Index, bodyBlock, id, location));
			}
			else if (node.Index is { } index)
			{
				var nextBlock = CreateBlock($"for{id}_next");
				var advanceBlock = AdvanceIndex(index, bodyBlock, id, location);
				currentBlock = latchBlock;
				Increment(counter, nextBlock);
				currentBlock = nextBlock;
				Branch(new BinOpValue(NativeSymbols.Bool, counter, end, BinaryOperation.Less, location), advanceBlock,
					doneBlock, location);
			}
			else
			{
				currentBlock = latchBlock;
				Increment(counter, condBlock);
			}
			
			currentBlock = doneBlock;
			EndCurrentScope();
			doneBlock.SetTerminator(new BranchTerminator(exitBlock, location));
			ContinueWith(exitBlock);
		}
		
		private void Increment(VariableValue counter, BasicBlock next)
		{
			var (type, location) = (counter.Type, counter.SourceLocation);
			var sum = type == NativeSymbols.Char
				? new BinOpValue(type, counter, MakeConstant(NativeSymbols.Int32, BigInteger.One),
					BinaryOperation.Addition, location)
				: new BinOpValue(type, counter, MakeConstant(type, BigInteger.One), BinaryOperation.WrappingAddition,
					location);
			
			Assign(counter, sum, location);
			End(new BranchTerminator(next, location));
		}
		
		private void DeclareIndex(LocalVariableSymbol? index, SourceLocation location, int scopeId)
		{
			if (index is not null)
				Declare(index, MakeConstant(index.Type, BigInteger.Zero), location, scopeId);
		}
		
		private BasicBlock AdvanceIndex(LocalVariableSymbol? index, BasicBlock bodyBlock, ulong id,
			SourceLocation location)
		{
			if (index is null)
				return bodyBlock;
			
			var block = CreateBlock($"for{id}_advance");
			var at = index.Identifier.SourceLocation;
			var value = new VariableValue(new(index, index.Type), at);
			var sum = new BinOpValue(index.Type, value, MakeConstant(index.Type, BigInteger.One),
				BinaryOperation.Addition, at);
			
			var resumed = currentBlock;
			currentBlock = block;
			Assign(value, sum, at);
			End(new BranchTerminator(bodyBlock, location));
			currentBlock = resumed;
			return block;
		}
		
		public void Visit(ResolvedCursorForStatementNode node)
		{
			var id = NextLoopId();
			var location = node.Syntax.SourceLocation;
			var breakDepth = _activeScopes.Count;
			var scope = BeginScope(location, ScopeKind.Statement);
			var (cursor, cursorValue) = node.Cursor;
			var value = VisitNode(cursorValue);
			Declare(cursor, cursor.IsAlias ? value : Consume(value), location, scope.Id);
			DeclareIndex(node.Index, location, scope.Id);
			var condBlock = CreateBlock($"for{id}_cond");
			var bodyBlock = CreateBlock($"for{id}_body");
			var nextBlock = node.Index is null ? condBlock : CreateBlock($"for{id}_next");
			var doneBlock = CreateBlock($"for{id}_done");
			var exitBlock = CreateBlock($"for{id}_exit");
			
			End(new BranchTerminator(condBlock, location));
			currentBlock = condBlock;
			LowerBranch(node.Step, bodyBlock, doneBlock);
			
			currentBlock = bodyBlock;
			LowerIteration(node.Item, node.Element, node.Body, exitBlock, nextBlock, node.Label, breakDepth);
			currentBlock?.FillTerminator(new BranchTerminator(nextBlock, location));
			
			if (nextBlock != condBlock && !nextBlock.HasPredecessor())
				_function.Blocks.Remove(nextBlock);
			else if (nextBlock != condBlock)
			{
				currentBlock = nextBlock;
				LowerBranch(node.Step, AdvanceIndex(node.Index, bodyBlock, id, location), doneBlock);
			}
			
			currentBlock = doneBlock;
			EndCurrentScope();
			doneBlock.SetTerminator(new BranchTerminator(exitBlock, location));
			ContinueWith(exitBlock);
		}
		
		private void LowerIteration(ResolvedLoopVariable? item, ResolvedLoopVariable? element,
			IResolvedStatementNode body, BasicBlock exitBlock, BasicBlock continueBlock, LabelSymbol? label,
			int breakDepth)
		{
			var continueDepth = _activeScopes.Count;
			ResolvedLoopVariable[] variables = [..new[] { item, element }.OfType<ResolvedLoopVariable>()];
			if (variables.Length == 0)
			{
				VisitInLoop(body, exitBlock, continueBlock, label, breakDepth, continueDepth);
				return;
			}
			
			var scope = BeginScope(variables[0].Symbol.Identifier.SourceLocation);
			foreach (var (symbol, place) in variables)
			{
				var location = symbol.Identifier.SourceLocation;
				var value = VisitNode(place);
				Declare(symbol, symbol.IsAlias || symbol.IsPointerBinding
					? new UnaryOpValue(symbol.Type, value, UnaryOperation.AddressOf, location)
					: value, location, scope.Id);
			}
			
			VisitInLoop(body, exitBlock, continueBlock, label, breakDepth, continueDepth);
			EndCurrentScope();
		}
		
		private ConstantValue MakeConstant(TypeSymbol type, object? value)
		{
			if (type is not IntegerStorageType intType || value is not BigInteger v)
				return new(type, value);
			
			return intType.Kind switch
			{
				PrimitiveTypeKind.Int8 => new(type, (sbyte)v),
				PrimitiveTypeKind.Int16 => new(type, (short)v),
				PrimitiveTypeKind.Int32 => new(type, (int)v),
				PrimitiveTypeKind.Int64 => new(type, (long)v),
				PrimitiveTypeKind.Int128 => new(type, (Int128)v),
				PrimitiveTypeKind.UInt8 => new(type, (byte)v),
				PrimitiveTypeKind.UInt16 => new(type, (ushort)v),
				PrimitiveTypeKind.UInt32 => new(type, (uint)v),
				PrimitiveTypeKind.UInt64 => new(type, (ulong)v),
				PrimitiveTypeKind.UInt128 => new(type, (UInt128)v),
				PrimitiveTypeKind.Char => new(type, (uint)v),
				_ => new(type, v)
			};
		}
	}
}