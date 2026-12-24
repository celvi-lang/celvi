using Celvi.Core.Binding;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedChainedExpressionNode node)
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
	}
}