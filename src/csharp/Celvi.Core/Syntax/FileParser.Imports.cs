using System.Collections.Immutable;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Syntax;

public sealed partial class FileParser
{
	private ModuleName? ParseModuleName(ref int index)
	{
		if (!SkipStray(ref index, TokenType.Identifier) && IsOnSameLine(index) && IsOnSameLine(index + 1) &&
		    Peek(index + 1, TokenType.Identifier) && IsDeletable(Tokens[index]))
		{
			ReportUnexpected(Tokens[index]);
			index++;
		}
		
		var parts = new List<Token>();
		if (!IsOnSameLine(index) || !Match(ref index, out var firstPart, TokenType.Identifier))
		{
			var isOnSameLine = IsOnSameLine(index);
			ReportExpected(index, "a module name");
			if (isOnSameLine)
				ResyncTopLevel(ref index);
			
			return null;
		}
		
		RejectReservedName(firstPart);
		parts.Add(firstPart);
		
		while (IsOnSameLine(index) && Match(ref index, TokenType.OpDot))
		{
			if (IsOnSameLine(index) && Match(ref index, out var part, TokenType.Identifier))
			{
				parts.Add(part);
				continue;
			}
			
			var isOnSameLine = IsOnSameLine(index);
			ReportExpected(index, "a name after '.'");
			if (isOnSameLine)
				ResyncTopLevel(ref index);
			
			break;
		}
		
		return new(parts.ToImmutableArray());
	}
	
	private ImportExpression? ParseImportExpression(ref int index)
	{
		if (!IsOnSameLine(index) || !Match(ref index, out var firstPart, TokenType.Identifier))
		{
			ReportExpected(index, "a module name");
			return null;
		}
		
		var parts = new List<Token> { firstPart };
		IImport? import = null;
		while (import is null && Match(ref index, TokenType.OpDot))
		{
			if (!IsOnSameLine(index))
			{
				ReportExpected(index, "a name, '[' or '*' after '.'");
				return null;
			}
			
			if (Match(ref index, out var part, TokenType.Identifier))
			{
				parts.Add(part);
			}
			else if (Match(ref index, out var panic, TokenType.KeywordPanic))
			{
				import = new TokenImport(panic);
			}
			else if (Match(ref index, out var openBracket, TokenType.OpOpenBracket))
			{
				if (ParseImportList(ref index, openBracket) is not { } list)
					return null;
				
				import = list;
			}
			else if (Match(ref index, TokenType.OpStar))
			{
				import = FullImport.Instance;
			}
			else
			{
				ReportExpected(index, "a name, '[' or '*'");
				return null;
			}
		}
		
		if (import is null)
		{
			import = new TokenImport(parts[^1]);
			parts.RemoveAt(parts.Count - 1);
		}
		
		if (IsOnSameLine(index))
		{
			ReportExpected(index, "the end of the line");
			return null;
		}
		
		return new(new(parts.ToImmutableArray()), import);
	}
	
	private bool IsOnSameLine(int index) =>
		!AtEnd(index) && (index == 0 || Tokens[index].Line == Tokens[index - 1].Line);
	
	private ListImport? ParseImportList(ref int index, Token openBracket)
	{
		if (Match(ref index, TokenType.OpCloseBracket))
		{
			ReportExpected(index - 1, "a name");
			return null;
		}
		
		var names = new List<Token>();
		var errorsBefore = Diagnostics.ErrorCount;
		do
		{
			var start = index;
			var errors = Diagnostics.ErrorCount;
			if (Match(ref index, out var name, TokenType.Identifier) ||
			    Match(ref index, out name, TokenType.KeywordPanic))
				names.Add(name);
			else
				ReportExpected(index, "a name");
			
			if (!StartsLine(index))
				SkipBrokenEntry(ref index, start, errors, TokenType.OpCloseBracket);
		} while (MatchSeparator(ref index, TokenType.OpCloseBracket));
		
		if (!Match(ref index, TokenType.OpCloseBracket))
		{
			if (Diagnostics.ErrorCount == errorsBefore)
				ReportExpected(index, "',' or ']'", openBracket);
			
			SkipToLineEnd(ref index);
		}
		
		return names.Count > 0 ? new ListImport([..names]) : null;
	}
}