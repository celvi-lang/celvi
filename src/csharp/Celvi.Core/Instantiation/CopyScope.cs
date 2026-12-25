using Celvi.Core.Binding;
using Celvi.Core.Symbols;

namespace Celvi.Core.Instantiation;

public sealed record CopyScope
(
	IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> Types,
	IReadOnlyDictionary<MetadataLoop, MetadataItem> Items,
	IEnumerable<Symbol>? Siblings
)
{
	public bool MayBeOpen { get; init; }
	
	public static CopyScope Of(FunctionInfo function, TypePool typePool)
	{
		var template = TemplateScope.FindCopy(function.Symbol) is { IsEmpty: false } found ? found : null;
		var items = template?.Items.ToDictionary() ?? [];
		var types = typePool.ActivateIndexed(function.Symbol, items, TemplateScope.CreateMap(function), [])!;
		return new(types, items, template?.Siblings?.Invoke());
	}
}