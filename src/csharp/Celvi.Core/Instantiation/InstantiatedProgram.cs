using System.Collections.Immutable;
using Celvi.Core.Binding;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Diagnostics;

namespace Celvi.Core.Instantiation;

public sealed class InstantiatedProgram(IEnumerable<LoweredModule> modules)
{
	public ImmutableArray<InstantiatedModule> Modules { get; } =
		[..modules.Select(static module => new InstantiatedModule(module))];
	
	public Dictionary<FunctionInfo, string> CopyNames { get; } = [];
	public Dictionary<TypeSymbol, LoweredFunction> DropFunctions { get; } = [];
	public DiagnosticList Diagnostics { get; } = new();
}

public sealed class InstantiatedModule(LoweredModule lowered)
{
	public LoweredModule Lowered { get; } = lowered;
	public List<LoweredFunction> Functions { get; } = [];
	public OrderedDictionary<GlobalSymbol, GlobalInfo> Statics { get; } = [];
	public Dictionary<GlobalSymbol, string> RegisteredStatics { get; } = [];
	public OrderedDictionary<(TypeSymbol Target, TypeSymbol Object), DynTable> DynTables { get; } = [];
}

public sealed record DynTable
(
	ImmutableArray<FunctionInfo> Members,
	ImmutableArray<TraitType?> Requirements,
	ImmutableArray<FunctionType> Calls
);