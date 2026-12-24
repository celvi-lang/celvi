using Celvi.Core.Binding;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using static Celvi.Core.Binding.Operations.OperationMapping;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	public static Value LowerBinaryOperation(TypePool typePool, Value left, OperationImpl? op, Value right,
		SourceLocation location) => op switch
	{
		NativeImpl i when FindTagType(typePool, op) is { } tagType => new BinOpValue(i.ReturnType,
			new EnumTagValue(tagType, left, left.SourceLocation),
			new EnumTagValue(tagType, right, right.SourceLocation), ToBinaryOperation(i.Op), location),
		NativeImpl i => new BinOpValue(i.ReturnType, left, right, ToBinaryOperation(i.Op), location),
		PointerOffsetImpl { IsReversed: true } i => new PointerOffsetValue(i.PointerType, right, left,
			ToBinaryOperation(i.Op), location),
		PointerOffsetImpl i => new PointerOffsetValue(i.PointerType, left, right, ToBinaryOperation(i.Op),
			location),
		PointerDifferenceImpl i => new PointerDifferenceValue(left, right, i.PointerType, location),
		_ => throw new InvalidOperationException()
	};
	
	private static IntegerType? FindTagType(TypePool typePool, OperationImpl? op) => op switch
	{
		NativeImpl { ParameterTypes: [EnumSymbol enumType, _] } => typePool.GetTagType(enumType),
		NativeImpl { ParameterTypes: [TypeParameterSymbol { IsEnum: true } parameter, _] } =>
			typePool.GetEnumTag(parameter) as IntegerType ?? NativeSymbols.UInt8,
		_ => null
	};
	
	private sealed partial class FunctionLowerer
	{
		private Value LowerAssignment(ResolvedAssignmentExpressionNode node)
		{
			var left = VisitPlace(node.Left);
			var dropsOld = !node.IsOwnStore && _typePool.NeedsDrop(node.Type);
			var right = Consume(VisitNode(node.Right));
			if (currentBlock is null)
				return left;
			
			if (node.Operation is not null || dropsOld || !Operands.IsFlat(left))
			{
				right = Hold(right, "assigned");
				left = Flatten(left);
			}
			
			var value = node.Operation is null
				? Consume(right)
				: LowerBinOp(left, node.Operation, right, node.Syntax.SourceLocation);
			
			if (dropsOld)
				Drop(left, node.Op.SourceLocation, isReassignment: true);
			
			Assign(left, value, node.Op.SourceLocation);
			return left;
		}
		
		public Value Visit(ResolvedChainedExpressionNode node)
		{
			if (node.Links.Any(static link =>
				    link.Function is not null || link.LeftConversion is not null || link.RightConversion is not null))
				return LowerDeclaredChain(node);
			
			var resultSymbol = CreateTempSymbol(NativeSymbols.Bool, "chain_result");
			Declare(resultSymbol, new UndefValue(NativeSymbols.Bool), node.Syntax.SourceLocation, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, NativeSymbols.Bool), node.Syntax.SourceLocation);
			
			var mergeBlock = CreateBlock("chain_merge");
			var left = HoldChainOperand(node.Operands[0]);
			
			for (var i = 0; i < node.Links.Length; i++)
			{
				var op = node.Links[i].Operation!;
				var isLast = i == node.Links.Length - 1;
				
				var right = HoldChainOperand(node.Operands[i + 1]);
				var comparison = LowerBinOp(left, op, right, node.Syntax.SourceLocation);
				
				if (isLast)
				{
					Assign(result, comparison, Join(result.SourceLocation, comparison.SourceLocation));
					End(new BranchTerminator(mergeBlock, node.Syntax.SourceLocation));
				}
				else
				{
					var nextBlock = CreateBlock("chain_next");
					var falseBlock = CreateBlock("chain_false");
					
					Branch(comparison, nextBlock, falseBlock, comparison.SourceLocation);
					currentBlock = falseBlock;
					Assign(result, ConstantValue.False, comparison.SourceLocation);
					End(new BranchTerminator(mergeBlock, node.Syntax.SourceLocation));
					currentBlock = nextBlock;
					left = right;
				}
			}
			
			ContinueWith(mergeBlock);
			return result;
		}
		
		private Value LowerDeclaredChain(ResolvedChainedExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var resultSymbol = CreateTempSymbol(NativeSymbols.Bool, "chain_result");
			Declare(resultSymbol, new UndefValue(NativeSymbols.Bool), location, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, NativeSymbols.Bool), location);
			var mergeBlock = CreateBlock("chain_merge");
			var left = HoldChainOperand(node.Operands[0]);
			Value? convertedLeft = null;
			for (var i = 0; i < node.Links.Length; i++)
			{
				var link = node.Links[i];
				var right = HoldChainOperand(node.Operands[i + 1]);
				var convertedRight = i + 1 < node.Links.Length && SharesConversion(link, node.Links[i + 1])
					? HoldConvertedOperand(ConvertChainOperand(right, link.RightConversion))
					: null;
				
				var comparison = link.Function is { } function
					? new CallValue(function, [
						convertedLeft is not null
							? PassChainArgument(convertedLeft, function, 0)
							: PassChainOperand(left, function, 0, link.LeftConversion),
						convertedRight is not null
							? PassChainArgument(convertedRight, function, 1)
							: PassChainOperand(right, function, 1, link.RightConversion)
					], location)
					: LowerBinOp(
						convertedLeft ?? ConvertChainOperand(left, link.LeftConversion),
						link.Operation!,
						convertedRight ?? ConvertChainOperand(right, link.RightConversion), location);
				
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
				left = right;
				convertedLeft = convertedRight;
			}
			
			ContinueWith(mergeBlock);
			return result;
		}
		
		private bool SharesConversion(ChainLink link, ChainLink next)
		{
			if (link.RightConversion is not { } conversion || next.LeftConversion is not { } other ||
			    conversion.GetType() != other.GetType() || conversion.From != other.From || conversion.To != other.To ||
			    conversion is FunctionConversion first && other is FunctionConversion second &&
			    first.Function != second.Function)
				return false;
			
			return _typePool.IsCopy(conversion.To) ||
			       link.Function is { } function && next.Function is { } nextFunction &&
			       GetPassing(function.DeclaredSignature.GetMode(1)) == Passing.Place &&
			       GetPassing(nextFunction.DeclaredSignature.GetMode(0)) == Passing.Place;
		}
		
		private Value HoldConvertedOperand(Value converted)
		{
			GetOrMakeBlock();
			return Hold(converted, "chain_converted");
		}
		
		private Value HoldChainOperand(IResolvedExpressionNode operand)
		{
			var value = VisitNode(operand);
			GetOrMakeBlock();
			return !_typePool.IsCopy(value.Type) && IsPlaceValue(value) ? value : Hold(value, "chain_operand");
		}
		
		private Value ConvertChainOperand(Value operand, Conversion? conversion) => conversion switch
		{
			null => operand,
			FunctionConversion { Function: var function } =>
				new CallValue(function, [PassChainArgument(operand, function, 0)], operand.SourceLocation),
			_ => new ConversionValue(operand, conversion, operand.SourceLocation)
		};
		
		private Value PassChainOperand(Value operand, FunctionInfo function, int index, Conversion? conversion) =>
			PassChainArgument(ConvertChainOperand(operand, conversion), function, index);
		
		private Value PassChainArgument(Value value, FunctionInfo function, int index)
		{
			var signature = function.DeclaredSignature;
			return GetPassing(signature.GetMode(index)) switch
			{
				Passing.Place => new UnaryOpValue(_typePool.GetPointerType(value.Type),
					IsPlaceValue(value) ? value : StoreTemporary(value, "temporary"), UnaryOperation.AddressOf,
					value.SourceLocation),
				Passing.Consume => Consume(value),
				_ => value
			};
		}
		
		/// <summary>
		/// Continues the current function with the given block if it has any predecessors; otherwise, removes it.
		/// </summary>
		/// <param name="block"></param>
		private void ContinueWith(BasicBlock block)
		{
			if (block.HasPredecessor())
			{
				currentBlock = block;
				return;
			}
			
			_function.Blocks.Remove(block);
			currentBlock = null;
		}
		
		private Value LowerBinOp(Value left, OperationImpl? op, Value right, SourceLocation location) =>
			LowerBinaryOperation(_typePool, left, op, right, location);
		
		private static Value LowerUnaryOp(Value operand, OperationImpl? op, bool isRaw) => op switch
		{
			NativeImpl native => new UnaryOpValue(native.ReturnType, operand, ToUnaryOperation(native.Op),
				operand.SourceLocation) { IsRaw = isRaw },
			_ => throw new InvalidOperationException()
		};
		
		private static SourceLocation Join(SourceLocation left, SourceLocation right)
		{
			var (source, range) = left;
			range = range.Join(right.Range);
			return new(source, range);
		}
		
		private bool MovesTemporary(MoveValue move) =>
			move.Place is VariableValue { Variable.Symbol: LocalVariableSymbol symbol } &&
			_temporaries.Contains(symbol);
		
		private Value Hold(Value value, string hint) => value switch
		{
			MoveValue move when MovesTemporary(move) => value,
			_ when _typePool.IsCopy(value.Type) => Operand(value),
			_ => StoreTemporary(value, hint)
		};
		
		private VariableValue StoreTemporary(Value value, string hint) =>
			StoreTemporary(value, hint, value.SourceLocation);
		
		private VariableValue StoreTemporary(Value value, string hint, SourceLocation location) =>
			StoreTemporary(value, hint, location, CurrentScopeId);
		
		private VariableValue HoldTemporary(Value value, string hint, SourceLocation location)
		{
			var scopeId = HoldingScopeId;
			_holdingScopes.Add(scopeId);
			return StoreTemporary(value, hint, location, scopeId);
		}
		
		private VariableValue StoreTemporary(Value value, string hint, SourceLocation location, int scopeId)
		{
			var symbol = CreateTempSymbol(value.Type, hint);
			Declare(symbol, value, location, scopeId);
			return new VariableValue(new(symbol, value.Type), location);
		}
	}
}