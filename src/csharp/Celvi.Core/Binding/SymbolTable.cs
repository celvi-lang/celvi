using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

// Contains the symbols for an entire project/assembly
public sealed class SymbolTable
{
	public static SymbolTable Empty { get; } = new();
	
	public OrderedTable<ModuleName, ModuleSymbol> ModuleSymbols { get; } = new([]);
	public OrderedTable<ModuleSymbol, OrderedTable<string, ImmutableArray<Symbol>>> SymbolsByModule { get; } = new([]);
	public OrderedTable<IDeclarationNode, Symbol> DeclarationSymbols { get; } = new([]);
}