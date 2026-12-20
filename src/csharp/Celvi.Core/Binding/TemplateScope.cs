using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public readonly record struct TemplateChoice(TemplateNode Template, object? Key, string? ItemName);

public sealed record CopyOrigin(ImmutableArray<TemplateChoice> Choices, int Position)
{
	public bool Equals(CopyOrigin? other) =>
		other is not null && Position == other.Position && Choices.SequenceEqual(other.Choices);
	
	public override int GetHashCode() =>
		Choices.Aggregate(Position, static (hash, choice) => HashCode.Combine(hash, choice));
}

public sealed class TemplateTable
{
	public Dictionary<object, ImmutableArray<TemplateChoice>> Choices { get; } =
		new(ReferenceEqualityComparer.Instance);
	
	public Dictionary<object, CopyOrigin> Origins { get; } = new(ReferenceEqualityComparer.Instance);
	public Dictionary<object, IDeclarationNode> Owners { get; } = new(ReferenceEqualityComparer.Instance);
	public List<Diagnostic> Diagnostics { get; } = [];
	
	public void Add(object copy, ImmutableArray<TemplateChoice> choices, IDeclarationNode owner, int position)
	{
		Choices[copy] = choices;
		Origins[copy] = new(choices, position);
		Owners[copy] = owner;
	}
	
	public bool Hides(object? declaration, IDeclarationNode owner) =>
		declaration is not null && Owners.TryGetValue(declaration, out var found) && found == owner;
	
	public void Merge(TemplateTable other)
	{
		foreach (var (copy, choices) in other.Choices)
			Choices[copy] = choices;
		
		foreach (var (copy, origin) in other.Origins)
			Origins[copy] = origin;
		
		foreach (var (copy, owner) in other.Owners)
			Owners[copy] = owner;
	}
}

public sealed class TemplateBinding(TypePool typePool)
{
	private readonly List<(MetadataLoop Loop, MetadataItem Item)> _items = [];
	private readonly List<(IResolvedExpressionNode Condition, bool Holds)> _conditions = [];
	private readonly List<(LocalVariableSymbol Index, MetadataLoop Loop)> _indexes = [];
	private readonly List<TypeParameterSymbol> _valueArguments = [];
	private IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? substitution;
	private int version;
	
	public Dictionary<string, Symbol> Names { get; } = [];
	
	public IReadOnlyDictionary<MetadataLoop, MetadataItem> Items =>
		_items.ToDictionary(static pair => pair.Loop, static pair => pair.Item);
	
	public IReadOnlyList<(IResolvedExpressionNode Condition, bool Holds)> Conditions => _conditions;
	public IReadOnlyList<(LocalVariableSymbol Index, MetadataLoop Loop)> Indexes => _indexes;
	public IReadOnlyList<TypeParameterSymbol> ValueArguments => _valueArguments;
	public bool IsEmpty => _items.Count == 0 && _conditions.Count == 0;
	
	public TemplateBinding Generic => field ??= Copy(false);
	
	public TemplateBinding With(string name, Symbol symbol, MetadataLoop loop, MetadataItem item,
		LocalVariableSymbol? index)
	{
		var binding = Copy(true);
		binding._items.Add((loop, item));
		binding.Names[name] = symbol;
		if (index is not null)
		{
			binding._indexes.Add((index, loop));
			binding.Names[index.Name] = index;
		}
		
		return binding;
	}
	
	public TemplateBinding With(IResolvedExpressionNode condition, bool holds, IEnumerable<Symbol> names,
		IEnumerable<TypeParameterSymbol> valueArguments)
	{
		var binding = Copy(true);
		binding._conditions.Add((condition, holds));
		binding._valueArguments.AddRange(valueArguments);
		foreach (var symbol in names)
			binding.Names[symbol.Name] = symbol;
		
		return binding;
	}
	
	private TemplateBinding Copy(bool keepsItems)
	{
		var binding = new TemplateBinding(typePool);
		if (keepsItems)
		{
			binding._items.AddRange(_items);
			binding._conditions.AddRange(_conditions);
			binding._indexes.AddRange(_indexes);
			binding._valueArguments.AddRange(_valueArguments);
		}
		
		foreach (var (name, symbol) in Names)
			binding.Names[name] = symbol;
		
		return binding;
	}
	
	public IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> Substitution
	{
		get
		{
			var current = _items.Sum(static pair => pair.Loop.Narrowed.Count + pair.Loop.Derivations.Count +
			                                        pair.Loop.Instantiations.Count);
			
			if (substitution is not null && version == current)
				return substitution;
			
			IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? map = null;
			foreach (var (loop, item) in _items)
				map = typePool.ExtendCopy(map, loop, item);
			
			version = current;
			return substitution = map ?? new Dictionary<TypeParameterSymbol, TypeSymbol>();
		}
	}
}

public sealed class TemplateScope(Func<TemplateBinding> bind)
{
	private TemplateBinding? binding;
	private bool isBinding;
	
	public static TemplateScope Of(TemplateBinding binding) => new(() => binding) { binding = binding };
	
	public TemplateBinding? Binding
	{
		get
		{
			if (binding is not null || isBinding)
				return binding;
			
			isBinding = true;
			binding = bind();
			isBinding = false;
			return binding;
		}
	}
	
	public Symbol? Resolve(string name) => Binding?.Names.GetValueOrDefault(name);
	
	public static TemplateBinding? FindCopy(FunctionSymbol? function)
	{
		for (; function is not null; function = function.ContainingFunction?.Symbol)
		{
			if (function.Copy?.Binding is { } binding)
				return binding;
		}
		
		return null;
	}
}