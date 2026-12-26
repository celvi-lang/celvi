using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed class TypeMap(Func<Dictionary<TypeParameterSymbol, TypeSymbol>> create)
	: IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>
{
	private Dictionary<TypeParameterSymbol, TypeSymbol> Types => field ??= create();
	
	public int Count => Types.Count;
	public IEnumerable<TypeParameterSymbol> Keys => Types.Keys;
	public IEnumerable<TypeSymbol> Values => Types.Values;
	public TypeSymbol this[TypeParameterSymbol key] => Types[key];
	
	public bool ContainsKey(TypeParameterSymbol key) => Types.ContainsKey(key);
	
	public bool TryGetValue(TypeParameterSymbol key, [MaybeNullWhen(false)] out TypeSymbol value) =>
		Types.TryGetValue(key, out value);
	
	public IEnumerator<KeyValuePair<TypeParameterSymbol, TypeSymbol>> GetEnumerator() => Types.GetEnumerator();
	
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}