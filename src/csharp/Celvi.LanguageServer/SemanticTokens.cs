using System.Text.Json;
using System.Text.Json.Nodes;
using Celvi.Compiler;
using Celvi.Core.Binding;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.LanguageServer;

public static class SemanticTokens
{
	public static JsonObject Legend { get; } = new()
	{
		["tokenTypes"] = Names(Enum.GetNames<SemanticKind>()),
		["tokenModifiers"] = Names(Enum.GetNames<SemanticModifiers>()
			.Where(static name => name != nameof(SemanticModifiers.None)))
	};
	
	public static JsonObject Encode(IEnumerable<SymbolReference> references, FileNode? syntax) =>
		Encode(SemanticClassifier.ClassifyFile(references, syntax));
	
	public static JsonObject EncodeProject(string text, IEnumerable<TextRange> settings,
		IEnumerable<SymbolReference> references)
	{
		var source = new StringSource(text, string.Empty);
		return Encode(SemanticClassifier.ClassifyProject(references,
			settings.Select(range => new SourceLocation(source, range))));
	}
	
	private static JsonObject Encode(IEnumerable<ClassifiedToken> tokens)
	{
		var data = new JsonArray();
		var (previousLine, previousCharacter) = (0, 0);
		foreach (var ((source, range), kind, modifiers, _) in tokens)
		{
			var (line, character) = Protocol.ToLineCharacter(source, range.Start);
			data.Add(line - previousLine);
			data.Add(line == previousLine ? character - previousCharacter : character);
			data.Add(range.Length);
			data.Add((int)kind);
			data.Add((int)modifiers);
			(previousLine, previousCharacter) = (line, character);
		}
		
		return new JsonObject { ["data"] = data };
	}
	
	public static JsonObject EncodeDescription(SymbolReference reference, IReadOnlyList<FileModel> models)
	{
		var (text, names) = reference.Description.Write(location => models
			.FirstOrDefault(file => Protocol.PathComparer.Equals(file.Path, location.Source.FilePath))
			?.Model.FindSymbol(location));
		
		var data = new JsonArray();
		foreach (var (range, symbol) in names)
		{
			if (SemanticClassifier.Classify(symbol) is not var (kind, modifiers))
				continue;
			
			data.Add(range.Start);
			data.Add(range.Length);
			data.Add((int)kind);
			data.Add((int)modifiers);
		}
		
		return new JsonObject { ["text"] = text, ["tokens"] = data };
	}
	
	private static JsonArray Names(IEnumerable<string> names) =>
		new([..names.Select(static name => JsonValue.Create(JsonNamingPolicy.CamelCase.ConvertName(name)))]);
}