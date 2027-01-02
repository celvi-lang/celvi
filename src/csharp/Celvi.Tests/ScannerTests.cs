using Celvi.Core.Text;
using Xunit;

namespace Celvi.Tests;

public sealed class ScannerTests
{
	[Theory]
	[InlineData("'ab'u8", "'ab'")]
	[InlineData(@"'\q'u8", @"'\q'")]
	[InlineData(@"""\q""u8", @"""\q""")]
	[InlineData(@"""{a} \q""u8", @"""{a} \q""")]
	[InlineData(@"""{a:\q}""u8", @"""{a:\q}""")]
	public void KeepsSuffixesOfBrokenLiterals(string text, string broken)
	{
		var token = Scan(text);
		Assert.Equal(TokenType.Invalid, token.Type);
		Assert.Equal("u8", token.Suffix);
		Assert.Equal(broken, token.ErrorLocation.GetText().ToString());
	}
	
	[Theory]
	[InlineData("'ab")]
	[InlineData("\"ab")]
	[InlineData(@"""{a}\q")]
	public void GivesUnclosedLiteralsNoSuffix(string text)
	{
		var token = Scan(text);
		Assert.Equal(TokenType.Invalid, token.Type);
		Assert.Null(token.Suffix);
	}
	
	[Theory]
	[InlineData(@"""{a}""u8")]
	[InlineData(@"""{a""u8")]
	public void KeepsInterpolatedStringsWithSuffixes(string text)
	{
		var token = Scan(text);
		Assert.Equal(TokenType.InterpolatedStringLiteral, token.Type);
		Assert.Equal("u8", token.SuffixLocation?.GetText().ToString());
	}
	
	private static Token Scan(string text) => new Scanner(new StringSource(text, "test.ce")).ScanToken(0).Token;
}
