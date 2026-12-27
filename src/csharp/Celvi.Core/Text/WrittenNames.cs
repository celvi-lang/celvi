namespace Celvi.Core.Text;

public static class WrittenNames
{
	public static IEnumerable<string> Find(SourceLocation code)
	{
		var scanner = new Scanner(code.Source);
		var position = code.Range.Start;
		while (position < code.Range.End)
		{
			var (token, next) = scanner.ScanToken(position);
			foreach (var name in FindIn(token))
				yield return name;
			
			if (next <= position)
				yield break;
			
			position = next;
		}
	}
	
	private static IEnumerable<string> FindIn(Token token)
	{
		if (token.Type is TokenType.Identifier or TokenType.KeywordSelf)
			return [token.Text];
		
		return token.Interpolation is { } text
			? text.Holes.SelectMany(static hole => hole.Tokens).SelectMany(FindIn)
			: [];
	}
}