using System.Globalization;
using System.Text;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public static class ConstantText
{
	private const int MaxLength = 200;
	
	public static string? Print(Constant? value) => value switch
	{
		StringConstant text => text.Text,
		IntegerConstant { Type: CharType } character => char.ConvertFromUtf32((int)character.Value),
		IntegerConstant integer => integer.Value.ToString(CultureInfo.InvariantCulture),
		BoolConstant flag => flag.Value ? "true" : "false",
		FloatConstant number => Describe(number),
		_ => null
	};
	
	public static string? Describe(Constant constant) => Describe(constant, false)?.Text;
	
	public static Description? Describe(Constant constant, bool isTypeShown)
	{
		var writer = new DescriptionWriter();
		return TryWrite(writer, constant, isTypeShown) && writer.WrittenLength <= MaxLength
			? writer.ToDescription()
			: null;
	}
	
	private static bool TryWrite(DescriptionWriter writer, Constant constant, bool isTypeShown)
	{
		switch (constant)
		{
			case EnumConstant value:
				if (!isTypeShown)
					writer.WriteType(value.Type.OriginalDefinition).Write(".");
				
				writer.Write(value.Case.Name, value.Case);
				return value.Payload.IsEmpty || TryWriteAll(writer.Write("("), value.Payload, ")", false);
			
			case RecordConstant record:
				return TryWriteAll(writer.WriteType(record.Type).Write("("), record.Fields, ")", false);
			
			case ArrayConstant array:
				return TryWriteAll(writer.Write("["), array.Elements, "]", isTypeShown);
			
			default:
				if (DescribeSimple(constant) is not { } text)
					return false;
				
				writer.Write(text);
				return true;
		}
	}
	
	private static bool TryWriteAll(DescriptionWriter writer, IEnumerable<Constant> constants, string close,
		bool isTypeShown)
	{
		var separator = string.Empty;
		foreach (var constant in constants)
		{
			writer.Write(separator);
			if (!TryWrite(writer, constant, isTypeShown) || writer.WrittenLength > MaxLength)
				return false;
			
			separator = ", ";
		}
		
		writer.Write(close);
		return true;
	}
	
	private static string? DescribeSimple(Constant constant) => constant switch
	{
		IntegerConstant { Type: CharType } character when DescribeChar(character.Value) is { } text => text,
		IntegerConstant integer => integer.Value.ToString(CultureInfo.InvariantCulture),
		FloatConstant number => DescribeFloat(number),
		BoolConstant flag => flag.Value ? "true" : "false",
		NullConstant => "null",
		StringConstant text => Quote(text.Text),
		ZeroConstant { Type: IntegerType } => "0",
		ZeroConstant { Type: FloatType } => "0.0",
		ZeroConstant { Type: var type } when type == NativeSymbols.Bool => "false",
		ZeroConstant { Type: PointerType } => "null",
		_ => null
	};
	
	private static string DescribeFloat(FloatConstant number)
	{
		var isSingle = number.Type == NativeSymbols.Float32;
		if (double.IsNaN(number.Value))
			return isSingle
				? $"NaN (0x{number.Bits ?? BitConverter.SingleToUInt32Bits((float)number.Value):X8})"
				: $"NaN (0x{number.Bits ?? BitConverter.DoubleToUInt64Bits(number.Value):X16})";
		
		if (double.IsInfinity(number.Value))
			return number.Value > 0 ? "infinity" : "-infinity";
		
		var text = isSingle
			? ((float)number.Value).ToString("R", CultureInfo.InvariantCulture)
			: number.Value.ToString("R", CultureInfo.InvariantCulture);
		
		return text.Contains('.') || text.Contains('E') ? text : $"{text}.0";
	}
	
	private static string? DescribeChar(System.Numerics.BigInteger value)
	{
		if (!ConstantArithmetic.IsScalarValue(value))
			return null;
		
		var rune = new Rune((int)value);
		return rune.Value switch
		{
			'\'' => @"'\''",
			'\\' => @"'\\'",
			'\n' => @"'\n'",
			'\t' => @"'\t'",
			'\r' => @"'\r'",
			0 => @"'\0'",
			_ when Rune.IsControl(rune) => null,
			_ => $"'{rune}'"
		};
	}
	
	private static string Quote(string text)
	{
		var quoted = new StringBuilder("\"");
		foreach (var rune in text.EnumerateRunes())
		{
			quoted.Append(rune.Value switch
			{
				'"' => "\\\"",
				'\\' => @"\\",
				'\n' => @"\n",
				'\t' => @"\t",
				'\r' => @"\r",
				0 => @"\0",
				< 0x100 when Rune.IsControl(rune) => $"\\x{rune.Value:X2}",
				_ => rune.ToString()
			});
		}
		
		return quoted.Append('"').ToString();
	}
}