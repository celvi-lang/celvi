using System.Numerics;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	public Diagnostic? FindConstantError(IResolvedExpressionNode node)
	{
		if (node is ResolvedBinaryOpExpressionNode binary && StopsEarly(binary) &&
		    Decides(Evaluate(binary.Left), binary))
			return FindConstantError(binary.Left);
		
		foreach (var operand in GetOperands(node))
		{
			if (FindConstantError(operand) is { } error)
				return error;
		}
		
		return FindOperationError(node);
	}
	
	public Diagnostic? FindOperationError(IResolvedExpressionNode node) => node switch
	{
		ResolvedBinaryOpExpressionNode
		{
			Operation: NativeImpl
			{
				Op: (TokenType.OpPlus or TokenType.OpMinus or TokenType.OpStar or TokenType.OpSlash
				or TokenType.OpPercent) and var op
			}
		} n => DescribeError(OperationMapping.ToBinaryOperation(op), Evaluate(n.Left), Evaluate(n.Right), n.Type,
			n.Syntax.SourceLocation, n.Right.Syntax.SourceLocation),
		ResolvedUnaryOpExpressionNode { Operation: NativeImpl { Op: TokenType.OpMinus } } n =>
			DescribeNegationError(Evaluate(n.Operand), n.Type, n.Syntax.SourceLocation),
		ResolvedConversionExpressionNode n => DescribeError(n.Conversion, Evaluate(n.Source), n.Syntax.SourceLocation,
			(n.Syntax is CallExpressionNode { Arguments: [var argument] } ? argument : n.Source.Syntax).SourceLocation),
		_ => null
	};
	
	public Diagnostic? FindZeroDivisor(IResolvedExpressionNode divisor) =>
		DescribeZeroDivisor(Evaluate(divisor), divisor.Syntax.SourceLocation);
	
	private static Diagnostic? DescribeZeroDivisor(Constant? divisor, SourceLocation location) =>
		divisor is IntegerConstant { Value.IsZero: true } ? Error(location, "Division by zero") : null;
	
	internal Diagnostic? DescribeError(BinaryOperation operation, Constant? left, Constant? right, TypeSymbol type,
		SourceLocation location, SourceLocation divisor)
	{
		if (operation is BinaryOperation.Division or BinaryOperation.Modulo &&
		    DescribeZeroDivisor(right, divisor) is { } error)
			return error;
		
		if (type is not IntegerStorageType integer || left is not IntegerConstant { Value: var a } ||
		    right is not IntegerConstant { Value: var b })
			return null;
		
		return operation switch
		{
			BinaryOperation.Addition when !Fits(a + b, integer) => DescribeOverflow("Addition", type, location),
			BinaryOperation.Subtraction when !Fits(a - b, integer) => DescribeOverflow("Subtraction", type, location),
			BinaryOperation.Multiplication when !Fits(a * b, integer) =>
				DescribeOverflow("Multiplication", type, location),
			BinaryOperation.Division when !Fits(BigInteger.Divide(a, b), integer) =>
				DescribeOverflow("Division", type, location),
			_ => null
		};
	}
	
	internal Diagnostic? DescribeNegationError(Constant? operand, TypeSymbol type, SourceLocation location) =>
		type is IntegerType integer && operand is IntegerConstant { Value: var value } && !Fits(-value, integer)
			? DescribeOverflow("Negation", type, location)
			: null;
	
	internal Diagnostic? DescribeError(Conversion conversion, Constant? source, SourceLocation location,
		SourceLocation written)
	{
		var type = conversion.To;
		if (conversion is EnumConversion && type is EnumSymbol { IsExternal: false } enumType)
			return source is IntegerConstant { Value: var number } && typePool.FindCase(enumType, number) is null
				? Error(written, $"'{type.Name}' has no case with the value {number}")
				: null;
		
		if (conversion is not (IntegerConversion or FloatConversion or EnumConversion))
			return null;
		
		var target = type is EnumSymbol external ? typePool.GetTagType(external) : type as IntegerStorageType;
		var lost = source switch
		{
			FloatConstant { Value: var value } when !FitsNumber(value, target ?? type) => written.GetText().ToString(),
			IntegerConstant { Value: var value } when target is not null && !Fits(value, target) => value.ToString(),
			EnumConstant { Type: EnumSymbol from, Case: var enumCase } when target is not null &&
			                                                                typePool.GetCaseValue(from,
				                                                                enumCase) is var tag &&
			                                                                !Fits(tag, target) => tag.ToString(),
			_ => null
		};
		
		return lost is null ? null : Error(location, $"'{lost}' doesn't fit in '{(target ?? type).Name}'");
	}
	
	private bool FitsNumber(double value, TypeSymbol type) => type is IntegerStorageType integer
		? FitsInteger(value, integer)
		: type != NativeSymbols.Float32 || !double.IsFinite(value) || float.IsFinite((float)value);
	
	private static Diagnostic DescribeOverflow(string operation, TypeSymbol type, SourceLocation location) =>
		Error(location, $"{operation} overflows '{type.Name}'");
	
	private static Diagnostic Error(SourceLocation location, string message) =>
		new(DiagnosticSeverity.Error, location, message);
}