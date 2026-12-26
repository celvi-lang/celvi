using System.Collections.Immutable;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Diagnostics;

namespace Celvi.Core.Pipeline;

public sealed record CompiledAssembly(AssemblySymbol Symbol, ModuleIndex Modules)
{
	public bool IsComplete { get; init; }
	public DiagnosticList Diagnostics { get; init; } = new();
	public IReadOnlyList<Diagnostic> LayoutCycles { get; init; } = [];
	public ImmutableArray<ResolvedFileNode> Files { get; init; } = [];
	public ImmutableArray<FileModel> Models { get; init; } = [];
	public IReadOnlyCollection<LoweredModule> LoweredModules { get; init; } = [];
	
	public IReadOnlyDictionary<string, FunctionInfo> PanicAdapters { get; init; } =
		new Dictionary<string, FunctionInfo>();
	
	public ImmutableArray<LoweredFunction> GenericFunctions =>
	[
		..LoweredModules.SelectMany(static module => module.Files)
			.SelectMany(static file => file.Functions)
			.Where(static function => !function.Info.Symbol.TypeParameters.IsEmpty)
	];
}