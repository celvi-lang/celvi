using System.Collections.Immutable;
using System.Text;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed record SourceExcerpt(string Text, ImmutableArray<(int Start, SourceLocation Source)> Tokens)
{
	public static SourceLocation FindHeader(SourceLocation name, bool isName = false)
	{
		var scanner = new Scanner(name.Source);
		var start = name.Range.Start;
		var end = start;
		var depth = 0;
		for (var position = start;;)
		{
			var (token, next) = scanner.ScanToken(position);
			var closes = token.Type is TokenType.OpCloseParen or TokenType.OpCloseBracket;
			if (token.Type == TokenType.EndOfFile ||
			    depth == 0 && (closes || EndsHeader(scanner, token.Type, next, isName)))
				return new(name.Source, new(start, end));
			
			if (closes)
				depth--;
			else if (token.Type is TokenType.OpOpenParen or TokenType.OpOpenBracket)
				depth++;
			
			if (!token.Type.IsFiltered)
				end = next;
			
			position = next;
		}
	}
	
	private static bool EndsHeader(Scanner scanner, TokenType type, int next, bool isName) => type == TokenType.Newline
		? !StartsWithArrow(scanner, next)
		: type is TokenType.LineComment or TokenType.OpOpenBrace or TokenType.OpCloseBrace or TokenType.OpFatArrow or
			  TokenType.OpEqual or TokenType.OpComma || isName && type == TokenType.OpColon;
	
	private static bool StartsWithArrow(Scanner scanner, int position)
	{
		var (token, next) = scanner.ScanToken(position);
		while (token.Type == TokenType.Whitespace)
			(token, next) = scanner.ScanToken(next);
		
		return token.Type == TokenType.OpArrow;
	}
	
	public static SourceExcerpt Copy(SourceLocation location, Token? skipped = null, bool joinsLines = false)
	{
		var (source, range) = location;
		var scanner = new Scanner(source);
		var indentation = joinsLines ? null : FindIndentation(source, range.Start);
		var text = new StringBuilder();
		var tokens = ImmutableArray.CreateBuilder<(int, SourceLocation)>();
		var skipsSpace = false;
		for (var position = range.Start; position < range.End;)
		{
			var (token, next) = scanner.ScanToken(position);
			position = next;
			if (skipsSpace && token.Type is TokenType.Whitespace or TokenType.Newline)
				continue;
			
			var isSkipped = token.SourceLocation == skipped?.SourceLocation;
			skipsSpace = isSkipped || joinsLines && token.Type == TokenType.Newline;
			if (isSkipped)
				continue;
			
			var written = token.SourceLocation.GetText().ToString();
			if (token.Type == TokenType.Newline)
				text.Append(joinsLines ? ' ' : '\n');
			else if (indentation is not null && text is [.., '\n'] && written.StartsWith(indentation))
				text.Append(written, indentation.Length, written.Length - indentation.Length);
			else
			{
				tokens.Add((text.Length, token.SourceLocation));
				text.Append(written);
			}
		}
		
		return new(text.ToString(), tokens.ToImmutable());
	}
	
	private static string FindIndentation(ISource source, int position)
	{
		var start = position;
		while (start > 0 && source[start - 1] != '\n')
			start--;
		
		var line = source.GetText(new(start, position)).ToString();
		return line[..^line.TrimStart().Length];
	}
	
	public static Token? FindVisibility(Symbol symbol) => symbol switch
	{
		RecordSymbol type => type.Node.Visibility,
		EnumSymbol type => type.Node.Visibility,
		TraitSymbol trait => trait.Node.Visibility,
		FunctionSymbol { Syntax: FunctionNode function } => function.Visibility,
		FunctionSymbol { Syntax: ConstructorNode constructor } => constructor.Visibility,
		FunctionSymbol { Syntax: ExternalFunctionNode function } => function.Visibility,
		GlobalSymbol global => global.Syntax.Visibility,
		FieldSymbol { Node: { } field } => field.Visibility,
		PropertySymbol { Node: { } property } => property.Visibility,
		_ => null
	};
}
