using System.Collections.Immutable;
using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Pipeline;

public sealed record CompilationInput
{
	public required string AssemblyName { get; init; }
	public required ImmutableArray<FileNode> Files { get; init; }
	public required TypePool TypePool { get; init; }
	public required uint PointerBitSize { get; init; }
	public required IReadOnlyDictionary<NamingCategory, NamingPattern> NamingRules { get; init; }
	public required IReadOnlyDictionary<string, LintLevel> LintLevels { get; init; }
	public DiagnosticList ParseDiagnostics { get; init; } = new();
	
	public string? EntryPointName { get; init; }
	public bool QualifiesEntryPoint { get; init; }
	public ImmutableArray<ImportExpression> ProjectImports { get; init; } = [];
	public ImmutableArray<ImportExpression> OwnPrelude { get; init; } = [];
	
	public ImmutableArray<AssemblySymbol> Dependencies { get; init; } = [];
	public ImmutableArray<AssemblySymbol> ReachableDependencies { get; init; } = [];
	public IReadOnlyDictionary<string, string> Aliases { get; init; } = new Dictionary<string, string>();
	
	public string? ModelPath { get; init; }
	public FileNode? EditedFile { get; init; }
	public Action<FileModel>? EditedFileResolved { get; init; }
	public CompletionProbe? Probe { get; init; }
}