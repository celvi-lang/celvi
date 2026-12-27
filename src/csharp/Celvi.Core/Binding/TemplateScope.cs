using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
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

public sealed record InstanceCopyKey(object Declaration, ImmutableArray<object> Items)
{
	public bool Equals(InstanceCopyKey? other) =>
		other is not null && Equals(Declaration, other.Declaration) && Items.SequenceEqual(other.Items);
	
	public override int GetHashCode() =>
		Items.Aggregate(Declaration.GetHashCode(), static (hash, item) => HashCode.Combine(hash, item));
}

public sealed record LocalName(string Name, Symbol Symbol, object Owner);

public sealed record OpenRoot
(
	ResolutionContext Context,
	TemplateBinding Names,
	IDeclarationNode Owner,
	ImmutableArray<TemplateChoice> Choices
);

public sealed class OpenCopy(OpenRoot root)
{
	public TemplateNode Loop { get; } = root.Choices.First(static choice => choice.Template.IsLoop).Template;
	public FileNode File { get; } = root.Context.File.Syntax;
	public IDeclarationNode Owner { get; } = root.Owner;
	public ImmutableArray<TemplateChoice> Choices { get; } = root.Choices;
	public ImmutableArray<IDeclarationNode> Members { get; init; } = [];
	public ImmutableArray<EnumCaseNode> Cases { get; init; } = [];
	public ImmutableArray<ITypeNode> Traits { get; init; } = [];
	public ImmutableArray<EnumCaseSymbol> CaseSymbols { get; set; } = [];
	public IEnumerable<object> Declarations => [..Members, ..Cases, ..Traits];
	
	public bool IsAround(OpenCopy copy) => TemplateTable.IsWithin(copy.Choices, Choices);
}

public sealed class TemplateTable
{
	public Dictionary<object, ImmutableArray<TemplateChoice>> Choices { get; } =
		new(ReferenceEqualityComparer.Instance);
	
	public Dictionary<object, CopyOrigin> Origins { get; } = new(ReferenceEqualityComparer.Instance);
	public Dictionary<object, IDeclarationNode> Owners { get; } = new(ReferenceEqualityComparer.Instance);
	
	public Dictionary<IDeclarationNode, IDeclarationNode> Identities { get; } =
		new(ReferenceEqualityComparer.Instance);
	
	public Dictionary<object, Token> FormNames { get; } = new(ReferenceEqualityComparer.Instance);
	public List<(ImmutableArray<TemplateChoice> Choices, object Declaration, Token Name)> Locals { get; } = [];
	public List<Diagnostic> Diagnostics { get; } = [];
	public List<OpenRoot> OpenRoots { get; } = [];
	public List<(FileNode File, SourceLocation Branch)> UnusedBranches { get; } = [];
	public Dictionary<object, OpenCopy> OpenCopies { get; } = new(ReferenceEqualityComparer.Instance);
	public HashSet<TemplateNode> Failed { get; } = new(ReferenceEqualityComparer.Instance);
	
	public void Add(object copy, ImmutableArray<TemplateChoice> choices, IDeclarationNode owner, int position)
	{
		Choices[copy] = choices;
		Origins[copy] = new(choices, position);
		Owners[copy] = owner;
	}
	
	public bool IsForm(object? declaration) => declaration is not null && FormNames.ContainsKey(declaration);
	
	public bool IsOpen(object? declaration) => declaration is not null && OpenCopies.ContainsKey(declaration);
	
	public ImmutableArray<TemplateChoice> GetChoices(object? declaration) =>
		declaration is not null && Choices.TryGetValue(declaration, out var choices) ? choices : [];
	
	public bool AreTogether(object? declaration, object? other) => !IsOpen(declaration) && !IsOpen(other) ||
	                                                               IsWithin(GetChoices(declaration),
		                                                               GetChoices(other)) || IsWithin(GetChoices(other),
		                                                               GetChoices(declaration));
	
	public static bool IsWithin(ImmutableArray<TemplateChoice> choices, ImmutableArray<TemplateChoice> outer) =>
		choices.Take(outer.Length).SequenceEqual(outer);
	
	public static bool Exclude(ImmutableArray<TemplateChoice> choices, ImmutableArray<TemplateChoice> others)
	{
		foreach (var (choice, other) in choices.Zip(others))
		{
			if (choice != other)
				return choice.Template.Else == other.Template || other.Template.Else == choice.Template;
		}
		
		return false;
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
		
		foreach (var (copy, identity) in other.Identities)
			Identities[copy] = identity;
		
		foreach (var (form, name) in other.FormNames)
			FormNames[form] = name;
		
		Locals.AddRange(other.Locals);
		OpenRoots.AddRange(other.OpenRoots);
	}
}

public sealed class TemplateBinding
	(TypePool typePool, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? instance = null)
{
	private readonly List<(MetadataLoop Loop, MetadataItem Item)> _items = [];
	private readonly List<(IResolvedExpressionNode Condition, bool Holds)> _conditions = [];
	private readonly List<(LocalVariableSymbol Index, MetadataLoop Loop)> _indexes = [];
	private readonly List<TypeParameterSymbol> _valueArguments = [];
	private readonly List<TypeParameterSymbol> _knownResults = [];
	private readonly List<LengthFact> _knownLengths = [];
	private readonly List<(TypeSymbol Type, TypeParameterSymbol Trait)> _knownConformances = [];
	private readonly List<(TypeParameterSymbol Origin, TypeSymbol Narrowed)> _narrowings = [];
	private IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? substitution;
	private int version;
	
	public Dictionary<string, Symbol> Names { get; } = [];
	public ImmutableArray<LocalName> Locals { get; private set; } = [];
	public NamedTypeSymbol? Instance { get; init; }
	public Func<IEnumerable<Symbol>>? Siblings { get; init; }
	public bool HasOpenLoops { get; private set; }
	public bool IsOpenInstance => instance?.Values.Any(TypePool.ContainsTypeParameters) == true;
	
	public IReadOnlyDictionary<MetadataLoop, MetadataItem> Items =>
		_items.ToDictionary(static pair => pair.Loop, static pair => pair.Item);
	
	public bool Matches(IReadOnlyDictionary<MetadataLoop, MetadataItem> active) => _items.All(pair =>
		active.TryGetValue(pair.Loop, out var item) && item.Index == pair.Item.Index);
	
	public IEnumerable<MetadataItem> InstanceItems => instance is null ? [] : _items.Select(static pair => pair.Item);
	public IReadOnlyList<(IResolvedExpressionNode Condition, bool Holds)> Conditions => _conditions;
	public IReadOnlyList<(LocalVariableSymbol Index, MetadataLoop Loop)> Indexes => _indexes;
	public IReadOnlyList<TypeParameterSymbol> ValueArguments => _valueArguments;
	public IReadOnlyList<TypeParameterSymbol> KnownResults => _knownResults;
	public IReadOnlyList<LengthFact> KnownLengths => _knownLengths;
	public IReadOnlyList<(TypeSymbol Type, TypeParameterSymbol Trait)> KnownConformances => _knownConformances;
	public bool IsEmpty => _items.Count == 0 && _conditions.Count == 0 && instance is null;
	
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
	
	public TemplateBinding With(string name, Symbol symbol, LocalVariableSymbol? index = null,
		MetadataLoop? loop = null)
	{
		var binding = Copy(true);
		binding.HasOpenLoops = true;
		binding.Names[name] = symbol;
		if (index is null || loop is null)
			return binding;
		
		binding._indexes.Add((index, loop));
		binding.Names[index.Name] = index;
		return binding;
	}
	
	public TemplateBinding With(IResolvedExpressionNode condition, bool holds, IEnumerable<Symbol> names,
		IEnumerable<TypeParameterSymbol> valueArguments, IEnumerable<TypeParameterSymbol> knownResults,
		IEnumerable<(TypeParameterSymbol Origin, TypeSymbol Narrowed)> narrowings, IEnumerable<LengthFact> lengths,
		IEnumerable<(TypeSymbol Type, TypeParameterSymbol Trait)> conformances,
		IEnumerable<(MetadataLoop Loop, MetadataItem? Item)> paired)
	{
		var binding = Copy(true);
		foreach (var (loop, item) in paired)
		{
			if (item is not null)
				binding._items.Add((loop, item));
		}
		
		binding._knownLengths.AddRange(lengths);
		binding._knownConformances.AddRange(conformances);
		binding._conditions.Add((condition, holds));
		binding._valueArguments.AddRange(valueArguments);
		binding._knownResults.AddRange(knownResults);
		binding._narrowings.AddRange(narrowings);
		foreach (var symbol in names)
			binding.Names[symbol.Name] = symbol;
		
		return binding;
	}
	
	public TemplateBinding With(IEnumerable<LocalName> locals)
	{
		var binding = Copy(true);
		binding.Locals = [..Locals, ..locals];
		return binding;
	}
	
	private TemplateBinding Copy(bool keepsItems)
	{
		var binding = new TemplateBinding(typePool, keepsItems ? instance : null)
		{
			Instance = keepsItems ? Instance : null,
			Siblings = keepsItems ? Siblings : null,
			HasOpenLoops = HasOpenLoops
		};
		
		if (keepsItems)
		{
			binding._items.AddRange(_items);
			binding._conditions.AddRange(_conditions);
			binding._indexes.AddRange(_indexes);
			binding._valueArguments.AddRange(_valueArguments);
			binding._knownResults.AddRange(_knownResults);
			binding._knownLengths.AddRange(_knownLengths);
			binding._knownConformances.AddRange(_knownConformances);
			binding._narrowings.AddRange(_narrowings);
		}
		
		foreach (var (name, symbol) in Names)
			binding.Names[name] = symbol;
		
		binding.Locals = Locals;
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
			
			version = current;
			return substitution = new TypeMap(CreateSubstitution);
		}
	}
	
	private Dictionary<TypeParameterSymbol, TypeSymbol> CreateSubstitution()
	{
		var map = instance?.ToDictionary() ?? [];
		foreach (var (loop, item) in _items)
			map = typePool.ExtendCopy(map, loop, item);
		
		foreach (var (origin, narrowed) in _narrowings)
			map.TryAdd(origin, narrowed);
		
		return map;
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
	
	public Symbol? Resolve(string name) => Binding is { } binding
		? binding.Names.GetValueOrDefault(name) ??
		  binding.Locals.LastOrDefault(local => local.Name == name)?.Symbol as TypeSymbol
		: null;
	
	public Symbol? FindBound(string name) => binding?.Names.GetValueOrDefault(name);
	
	public Symbol? FindLocal(string name, object owner) =>
		Binding?.Locals.LastOrDefault(local => local.Name == name && local.Owner == owner)?.Symbol;
	
	public static TemplateBinding? FindCopy(FunctionSymbol? function)
	{
		for (; function is not null; function = function.ContainingFunction?.Symbol)
		{
			if (function.Copy?.Binding is { } binding)
				return binding;
		}
		
		return null;
	}
	
	public static IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> CreateMap(FunctionInfo function)
	{
		var map = function.TypeArguments.IsDefaultOrEmpty
			? []
			: TypePool.CreateMap(function.Symbol.TypeParameters, function.TypeArguments);
		
		if (FindCopy(function.Symbol) is { IsEmpty: false } copy)
		{
			foreach (var (parameter, type) in copy.Substitution)
				map[parameter] = type;
		}
		
		return map;
	}
}