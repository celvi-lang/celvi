using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed record ImportUse(ImportExpression Import, Token? Name);

public sealed class ImportedNames
(
	IEnumerable<Symbol> importedSymbols,
	IEnumerable<Symbol> explicitSymbols,
	IEnumerable<Symbol> hiddenSymbols,
	IEnumerable<ModuleSymbol> activatedModules,
	IReadOnlyCollection<(Symbol Symbol, ImportUse Use)> sources,
	IReadOnlyCollection<(ModuleSymbol Module, ImportUse Use)> moduleSources
)
{
	public ImmutableHashSet<ModuleSymbol> ActivatedModules { get; } = activatedModules.ToImmutableHashSet();
	
	public ILookup<Symbol, ImportUse> Sources { get; } =
		sources.ToLookup(static s => s.Symbol, static s => s.Use);
	
	public ILookup<ModuleSymbol, ImportUse> ModuleSources { get; } =
		moduleSources.ToLookup(static s => s.Module, static s => s.Use);
	
	public OrderedSet<ImportUse> Uses { get; } = sources.Select(static s => s.Use)
		.Concat(moduleSources.Select(static s => s.Use))
		.ToOrderedSet();
	
	public OrderedTable<string, ImmutableArray<Symbol>> Imported { get; } = importedSymbols
		.ToOrderedSet()
		.GroupBy(static s => s.Name)
		.Select(static g => KeyValuePair.Create(g.Key, g.ToImmutableArray()))
		.ToOrderedTable();
	
	public ImmutableHashSet<Symbol> Explicit { get; } = explicitSymbols.ToImmutableHashSet();
	public ILookup<string, Symbol> Hidden { get; } = hiddenSymbols.ToLookup(static s => s.Name);
}

public sealed class ImportEnvironment(Func<ImportedNames> collect)
{
	private readonly HashSet<ImportUse> _used = [];
	private ImportedNames? names;
	
	public ImportedNames Names
	{
		get => names ??= collect();
		set => names = value;
	}
	
	public void Forget(ModuleSymbol changed)
	{
		if (names?.ActivatedModules.Contains(changed) == true)
			names = null;
	}
	
	public bool Activates(ModuleSymbol module)
	{
		if (!Names.ActivatedModules.Contains(module))
			return false;
		
		MarkUsed(Names.ModuleSources[module]);
		return true;
	}
	
	public IEnumerable<Symbol> ImportedSymbols => Names.Imported.Values.SelectMany(static symbols => symbols);
	
	public ImmutableArray<Symbol> Resolve(string name) =>
		Names.Imported.GetValueOrDefault(name, ImmutableArray<Symbol>.Empty);
	
	public bool IsExplicit(Symbol symbol) => Names.Explicit.Contains(symbol);
	
	public IEnumerable<Symbol> ResolveHidden(string name)
	{
		foreach (var symbol in Names.Hidden[name])
			MarkResolved(symbol);
		
		return Names.Hidden[name];
	}
	
	public void MarkResolved(Symbol symbol) => MarkUsed(Names.Sources[symbol]);
	
	public IEnumerable<ImportUse> SourcesOf(Symbol symbol) => Names.Sources[symbol];
	
	public IEnumerable<ImportUse> FindUnused()
	{
		lock (_used)
			return Names.Uses.Where(use => !_used.Contains(use)).ToList();
	}
	
	private void MarkUsed(IEnumerable<ImportUse> uses)
	{
		lock (_used)
			_used.UnionWith(uses);
	}
}