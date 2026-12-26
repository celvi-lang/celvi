using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Celvi.Core.Collections;

public sealed class OrderedTable<TKey, TValue>(IEnumerable<KeyValuePair<TKey, TValue>> entries)
	: IReadOnlyDictionary<TKey, TValue> where TKey : notnull
{
	public static OrderedTable<TKey, TValue> Empty { get; } = new([]);
	
	private readonly OrderedDictionary<TKey, TValue> _entries = new(entries);
	
	public int Count => _entries.Count;
	public IEnumerable<TKey> Keys => _entries.Keys;
	public IEnumerable<TValue> Values => _entries.Values;
	public TValue this[TKey key] => _entries[key];
	
	internal void Set(TKey key, TValue value) => _entries[key] = value;
	internal void Clear() => _entries.Clear();
	
	internal void Truncate(int count)
	{
		while (_entries.Count > count)
			_entries.RemoveAt(_entries.Count - 1);
	}
	
	public bool ContainsKey(TKey key) => _entries.ContainsKey(key);
	
	public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) =>
		_entries.TryGetValue(key, out value);
	
	public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _entries.GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}