using System.Collections.Immutable;
using System.Text;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public interface IDescriptionPart;

public sealed record WrittenPart(string Text, Symbol? Symbol) : IDescriptionPart;

public sealed record SourcePart(SourceLocation Location) : IDescriptionPart;

public sealed record HeaderPart(SourceLocation Name, Token? Visibility) : IDescriptionPart;

public readonly record struct DescribedName(TextRange Range, Symbol Symbol);

public sealed class Description(IEnumerable<IDescriptionPart> parts)
{
	private readonly ImmutableArray<IDescriptionPart> _parts = parts.ToImmutableArray();
	
	public string Text => Write(static _ => null).Text;
	
	public static Description Join(IEnumerable<Description> descriptions) => new(descriptions.SelectMany(
		static (description, i) => i == 0
			? description._parts
			: description._parts.Prepend(new WrittenPart("\n", null))));
	
	public (string Text, ImmutableArray<DescribedName> Names) Write(Func<SourceLocation, Symbol?> findSymbol)
	{
		var text = new StringBuilder();
		var names = ImmutableArray.CreateBuilder<DescribedName>();
		foreach (var part in _parts)
		{
			switch (part)
			{
				case WrittenPart written:
					AddName(text.Length, written.Text.Length, written.Symbol);
					text.Append(written.Text);
					break;
				
				case SourcePart source:
					AddExcerpt(SourceExcerpt.Copy(source.Location, joinsLines: true));
					break;
				
				case HeaderPart header:
					AddExcerpt(SourceExcerpt.Copy(SourceExcerpt.FindHeader(header.Name), header.Visibility));
					break;
			}
		}
		
		return (text.ToString(), names.ToImmutable());
		
		void AddExcerpt(SourceExcerpt excerpt)
		{
			foreach (var (start, token) in excerpt.Tokens)
				AddName(text.Length + start, token.Range.Length, findSymbol(token));
			
			text.Append(excerpt.Text);
		}
		
		void AddName(int start, int length, Symbol? symbol)
		{
			if (symbol is not null)
				names.Add(new(new(start, start + length), symbol));
		}
	}
}
