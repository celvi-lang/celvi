using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Operations;

internal static class PanicMessages
{
	public const string DivisionByZero = "division by zero";
	public const string NegationOverflow = "negation overflow";
	public const string ConversionOverflow = "conversion overflow";
	public const string CharOverflow = "char overflow";
	public const string InvalidChar = "invalid char";
	public const string ConstantOverflow = "constant overflow";
	public const string IndexOutOfBounds = "index out of bounds";
	
	public static string Describe(BinaryOperation operation, Constant? right, TypeSymbol type)
	{
		if (operation is BinaryOperation.Division or BinaryOperation.Modulo &&
		    right is IntegerConstant { Value.IsZero: true })
			return DivisionByZero;
		
		return type is CharType ? CharOverflow : DescribeOverflow(operation);
	}
	
	public static string DescribeOverflow(BinaryOperation operation) => operation switch
	{
		BinaryOperation.Addition => "addition overflow",
		BinaryOperation.Subtraction => "subtraction overflow",
		BinaryOperation.Multiplication => "multiplication overflow",
		BinaryOperation.Division or BinaryOperation.Modulo => "division overflow",
		_ => ConstantOverflow
	};
	
	public static string Describe(Conversion conversion) =>
		conversion is EnumConversion { To: EnumSymbol { IsExternal: false } enumType }
			? $"'{enumType.Name}' has no case with this value"
			: ConversionOverflow;
	
	public static string DescribeCase(TypeSymbol enumType, EnumCaseSymbol enumCase) =>
		$"'{enumType.Name}.{enumCase.Name}' can't hold this value";
}