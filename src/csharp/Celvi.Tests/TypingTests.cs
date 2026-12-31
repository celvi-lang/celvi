using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Celvi.Compiler;
using Celvi.Compiler.Building;
using Celvi.Core.Collections;
using Celvi.Diagnostics;
using Xunit;

namespace Celvi.Tests;

public sealed partial class TypingTests : IDisposable
{
	private const int EditedLine = 21;
	private const string Marker = "EDITED";
	
	private const string Source = """
	                              mod test
	                              
	                              Kind: enum
	                              {
	                              	none
	                              	some
	                              }
	                              
	                              Token: rec
	                              {
	                              	kind: Kind
	                              	isLast: bool
	                              }
	                              
	                              find: fun(text: str, start: usize) -> usize => start
	                              
	                              scan: fun(src: str, pos: usize, token: Token) -> bool
	                              {
	                              	var count = pos
	                              	count += 1
	                              
	                              	EDITED
	                              
	                              	ret count == src.byteLength && token.isLast
	                              }
	                              
	                              main: fun -> i32 => 0
	                              
	                              """;
	
	private static readonly string[] _garbage =
	[
		"]", ")", "(", "[", ".", ",", "=", "|", "||", "&&", "+", "-", "*", "!", ":", "@", "#", "?", "<", "=>", "->",
		"..",
		" x ", " 0 ", " if ", " is ", " in ", " val ", " fun ", ";", "$", "''", "\"\""
	];
	
	[GeneratedRegex("""
	                "(\\.|[^"\\])*"|\w+|=>|->|==|!=|<=|>=|\.\.=|\.\.|\+=|-=|&&|\|\||[^\w\s]
	                """)]
	private static partial Regex WrittenToken { get; }
	
	private readonly string _directory = TestDirectory.Create("typing");
	
	public void Dispose() => Directory.Delete(_directory, true);
	
	[Theory]
	[InlineData("if pos + 2 >= src.byteLength || src]", "pos", "src", "byteLength")]
	[InlineData("if src[pos + 1] == ''", "src", "pos")]
	[InlineData("if src[pos + 1] == '", "src", "pos")]
	[InlineData("while token.kind is !", "token", "kind")]
	[InlineData("while token.", "token")]
	[InlineData("val next = ", "next")]
	[InlineData("val next = find(src pos)", "next", "find", "src", "pos")]
	[InlineData("val next = find(src, pos] + count", "next", "find", "src", "pos", "count")]
	[InlineData("val next = find(src, sizeOf", "next", "find", "src")]
	[InlineData("val next: Kin = count", "next", "count")]
	[InlineData("count = = pos", "count", "pos")]
	[InlineData("count += (pos ] + 1", "count", "pos")]
	[InlineData("ret && token.isLast", "token", "isLast")]
	[InlineData("val test = fun(x: i32] => x + 1", "test", "x")]
	[InlineData("for i ] in 0..count", "i", "count")]
	[InlineData("val next = find(\"U+{u32(src[pos])\", count)", "next", "find", "u32", "src", "pos", "count")]
	[InlineData("val next = find(\"{u32(src[pos\", count)", "next", "find", "u32", "src", "pos", "count")]
	[InlineData("val next = find(\"{\", count)", "next", "find", "count")]
	[InlineData("val next = find(\"{pos + \", count)", "next", "find", "pos", "count")]
	[InlineData("val next = find(\"{pos + }\", count)", "next", "find", "pos", "count")]
	[InlineData("val next = find(\"{pos:>10\", count)", "next", "find", "pos", "count")]
	[InlineData("val next = find(\"{token.\", count)", "next", "find", "token", "count")]
	[InlineData("match token.kind { none = 1, some => 2 }", "token", "kind", "none", "some")]
	public async Task KeepsNamesOnBrokenLines(string line, params string[] expected)
	{
		var state = await new Editor(_directory).CheckAsync(Source.Replace(Marker, line));
		Assert.Empty(expected.Except(state.Names.Where(static name => name.Line == EditedLine)
			.Select(static name => name.Text)));
		
		Assert.NotEmpty(state.ErrorLines);
		Assert.All(state.ErrorLines, static errorLine => Assert.Equal(EditedLine, errorLine));
	}
	
	[Fact]
	public async Task KeepsNamesAroundGarbage()
	{
		const int workers = 6;
		const int lineCount = 120;
		const int editsPerLine = 8;
		const double maxLostShare = 0.08;
		
		var lines = new ConcurrentQueue<(string File, int Line)>(PickLines(lineCount));
		var lost = new ConcurrentBag<string>();
		var total = 0;
		await Task.WhenAll(Enumerable.Range(0, workers).Select(worker => Task.Run(async () =>
		{
			var directory = Directory.CreateDirectory(Path.Combine(_directory, worker.ToString())).FullName;
			var editor = new Editor(directory);
			while (lines.TryDequeue(out var picked))
				Interlocked.Add(ref total, await CountNamesAsync(editor, picked.File, picked.Line, editsPerLine, lost));
		})));
		
		Assert.True(lost.Count <= total * maxLostShare,
			$"{lost.Count} of {total} names lost:\n{string.Join('\n', lost.Order(StringComparer.Ordinal))}");
	}
	
	private static async Task<int> CountNamesAsync(Editor editor, string file, int line, int edits,
		ConcurrentBag<string> lost)
	{
		var lines = (await File.ReadAllTextAsync(file)).ReplaceLineEndings("\n").Split('\n');
		var written = lines[line];
		var original = await editor.CheckAsync(string.Join('\n', lines));
		if (original.ErrorLines.Count > 0)
			return 0;
		
		var names = original.Names.Where(name => name.Line == line).ToList();
		var random = new Random(line);
		var total = 0;
		for (var i = 0; i < edits; i++)
		{
			var ends = WrittenToken.Matches(written).Select(static token => token.Index + token.Length).ToArray();
			var position = ends[random.Next(ends.Length)];
			var garbage = _garbage[random.Next(_garbage.Length)];
			var end = random.Next(2) == 0 ? written.Length : ends.First(offset => offset >= position);
			lines[line] = written[..position] + garbage + written[position..end];
			
			var kept = names.Where(name => name.Column + name.Text.Length <= end).ToList();
			var state = await editor.CheckAsync(string.Join('\n', lines));
			var found = state.Names.Where(name => name.Line == line).Select(static name => name.Column).ToHashSet();
			foreach (var (_, column, text) in kept)
			{
				total++;
				if (!found.Contains(column < position ? column : column + garbage.Length))
					lost.Add($"{text} in '{lines[line].Trim()}' ({Path.GetFileName(file)}:{line + 1})");
			}
		}
		
		return total;
	}
	
	private static IEnumerable<(string File, int Line)> PickLines(int count)
	{
		var random = new Random(1);
		var files = Directory
			.EnumerateFiles(Path.Combine(GetSourceDirectory(), "Cases"), "*.ce", SearchOption.AllDirectories)
			.Where(static file => Path.GetFileName(Path.GetDirectoryName(file)) == "run")
			.Order(StringComparer.Ordinal)
			.ToArray();
		
		for (var i = 0; i < count; i++)
		{
			var file = files[random.Next(files.Length)];
			var lines = File.ReadAllText(file).ReplaceLineEndings("\n").Split('\n');
			var statements = Enumerable.Range(0, lines.Length)
				.Where(line => lines[line].StartsWith('\t') && WrittenToken.Count(lines[line]) > 3)
				.ToArray();
			
			if (statements.Length > 0)
				yield return (file, statements[random.Next(statements.Length)]);
		}
	}
	
	private static string GetSourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
	
	private readonly record struct WrittenName(int Line, int Column, string Text);
	private sealed record State(IReadOnlyList<WrittenName> Names, IReadOnlyList<int> ErrorLines);
	
	private sealed class Editor
	{
		private readonly string _directory;
		private readonly string _path;
		
		private readonly Builder _builder = new(new()
		{
			Target = TargetTriple.FromHost().WithDefaultAbi(),
			ChecksOnly = true
		}, new QuietOutput()) { RemembersProjects = true };
		
		public Editor(string directory)
		{
			_directory = directory;
			_path = Path.Combine(directory, "main.ce");
			File.WriteAllText(_path, "mod test\n");
			File.WriteAllText(Path.Combine(directory, "test.celp"),
				"OutputType = \"Executable\"\nStandardLibrary = \"None\"\n");
		}
		
		public async Task<State> CheckAsync(string text)
		{
			var unsaved = new Dictionary<string, string> { [_path] = text };
			var result = await CompilerThread.Run(() =>
				_builder.BuildAsync(_directory, unsaved, default, null, new EditedFile(_path)));
			
			var names = result.Projects.SelectMany(static project => project.Models)
				.SelectMany(static model => model.Model.References)
				.Select(static reference => reference.Location)
				.ToOrderedSet()
				.Select(static location =>
				{
					var (line, column) = location.GetLineColumn();
					return new WrittenName(line - 1, column - 1, location.GetText().ToString());
				});
			
			var errors = result.Projects.SelectMany(static project => project.Diagnostics)
				.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
				.Select(static diagnostic => diagnostic.Line - 1);
			
			return new([..names], [..errors]);
		}
	}
	
	private sealed class QuietOutput : IBuildOutput
	{
		public void WriteLine(string text)
		{
		}
		
		public void WriteError(string text)
		{
		}
		
		public void Report(IEnumerable<Diagnostic> diagnostics)
		{
		}
	}
}