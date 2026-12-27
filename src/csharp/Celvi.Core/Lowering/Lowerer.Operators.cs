using Celvi.Core.Binding;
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
		public Value Visit(ResolvedBinaryOpExpressionNode node)
		{
			if (IsShortCircuitOp(node.Operation))
				return LowerShortCircuit(node.Left, node.Operation!.Op, node.Right);
			
			if (FindTagType(_typePool, node.Operation) is { } tagType)
			{
				var tags = LowerOperands([node.Left, node.Right], read: value =>
					new EnumTagValue(tagType, value, value.SourceLocation));
				
				return new BinOpValue(node.Type, tags[0], tags[1], ToBinaryOperation(node.Operation!.Op),
					node.Syntax.SourceLocation);
			}
			
			var operands = LowerOperands([node.Left, node.Right]);
			return Diverge(LowerBinOp(operands[0], node.Operation, operands[1], node.Syntax.SourceLocation));
		}
		
		public Value Visit(ResolvedUnaryOpExpressionNode node)
		{
			var isAddress = node.Operation?.Op == TokenType.OpAt;
			var operand = isAddress ? VisitPlace(node.Operand) : VisitNode(node.Operand);
			if (node.Operation?.Op == TokenType.OpStar && !KeepsPointer(operand))
				operand = Operand(operand);
			
			return Diverge(LowerUnaryOp(operand, node.Operation, isAddress));
		}
		
		private static bool KeepsPointer(Value pointer) => pointer switch
		{
			VariableValue { Type: PointerType } v => !CanBeReassigned(v.Variable.Symbol),
			CallValue call => call.IsPlaceOperator,
			_ => false
		};
		
		private static bool CanBeReassigned(VariableSymbol symbol) => symbol switch
		{
			LocalVariableSymbol local => local is { IsMutable: true, IsSynthesized: false },
			ParameterSymbol parameter => parameter is { Mode: ParameterMode.Value, IsReceiver: false },
			_ => false
		};
		
		private Value LowerBinOp(Value left, OperationImpl? op, Value right, SourceLocation location) =>
			LowerBinaryOperation(_typePool, left, op, right, location);
		
		private static Value LowerUnaryOp(Value operand, OperationImpl? op, bool isRaw) => op switch
		{
			NativeImpl native => new UnaryOpValue(native.ReturnType, operand, ToUnaryOperation(native.Op),
				operand.SourceLocation) { IsRaw = isRaw },
			_ => throw new InvalidOperationException()
		};
	}
}