using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

internal sealed record FoldingScope
{
	public static readonly FoldingScope Empty = new();
	
	public IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? Types { get; init; }
	
	public IReadOnlyDictionary<MetadataLoop, MetadataItem> Items { get; init; } =
		new Dictionary<MetadataLoop, MetadataItem>();
	
	public IReadOnlyDictionary<LocalVariableSymbol, Constant> Bindings { get; init; } =
		new Dictionary<LocalVariableSymbol, Constant>();
	
	public IEnumerable<Symbol>? Siblings { get; init; }
	public bool Wraps { get; init; }
	
	public bool IsEmpty => Types is null && Bindings.Count == 0 && !Wraps;
	
	public FoldingScope Bind(LocalVariableSymbol variable, Constant value) => this with
	{
		Bindings = new Dictionary<LocalVariableSymbol, Constant>(Bindings) { [variable] = value }
	};
	
	public FoldingScope Enter(MetadataLoop loop, MetadataItem item,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> types) => this with
	{
		Items = new Dictionary<MetadataLoop, MetadataItem>(Items) { [loop] = item }, Types = types
	};
}