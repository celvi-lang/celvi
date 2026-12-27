using System.Collections.Immutable;
using Celvi.Core.Binding;
using Celvi.Core.Collections;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Analysis;

public sealed class MovePath(Projection? projection, TypeSymbol type, int partCount)
{
	private readonly List<MovePath> _children = [];
	private int trackedParts;
	
	public Projection? Projection { get; } = projection;
	public TypeSymbol Type { get; } = type;
	public IReadOnlyList<MovePath> Children => _children;
	public bool IsComplete => partCount > 0 && trackedParts == partCount;
	public int Index { get; private set; }
	public int End { get; private set; }
	
	public MovePath? GetChild(Projection projection) => _children.Find(child => child.Projection == projection);
	
	internal MovePath AddChild(Projection projection, TypeSymbol type, int childPartCount, bool isPart = true)
	{
		var child = new MovePath(projection, type, childPartCount);
		_children.Add(child);
		if (isPart)
			trackedParts++;
		
		return child;
	}
	
	internal IEnumerable<MovePath> ClearChildren()
	{
		var removed = _children.SelectMany(static child => child.WithDescendants()).ToList();
		_children.Clear();
		trackedParts = 0;
		return removed;
	}
	
	private IEnumerable<MovePath> WithDescendants() => _children.SelectMany(static child => child.WithDescendants())
		.Prepend(this);
	
	internal void Number(List<MovePath> paths)
	{
		Index = paths.Count;
		paths.Add(this);
		foreach (var child in _children)
			child.Number(paths);
		
		End = paths.Count;
	}
}

public sealed class MovePaths
{
	private readonly TypePool _typePool;
	private readonly OrderedDictionary<VariableSymbol, MovePath> _roots = [];
	private readonly List<MovePath> _paths = [];
	private readonly OrderedSet<MovePath> _elementArrays = [];
	private readonly List<(Place Owner, PairProjection Projection)> _pairs = [];
	
	public int Count => _paths.Count;
	public PairedMembers Paired { get; private set; } = PairedMembers.Empty;
	
	private MovePaths(TypePool typePool)
	{
		_typePool = typePool;
	}
	
	public static MovePaths Build(LoweredFunction function, IEnumerable<MemoryEvent> events, IEnumerable<Place> places,
		TypePool typePool, bool tracksElements = false)
	{
		var paths = new MovePaths(typePool);
		var parameters = function.Info.Symbol.Parameters;
		for (var i = 0; i < parameters.Length; i++)
			paths.AddRoot(parameters[i], function.Info.Signature.GetDeclaredType(i));
		
		var eventList = events.ToList();
		foreach (var define in eventList.OfType<DefineEvent>())
			paths.AddRoot(define.Local, define.Local.Type);
		
		if (tracksElements)
			paths.MarkElementArrays(eventList);
		
		foreach (var memoryEvent in eventList)
		{
			var place = memoryEvent switch
			{
				WriteEvent e => e.Place,
				AccessEvent { Kind: AccessKind.Move } e => e.Place,
				AccessEvent { Kind: AccessKind.Address } e => e.Place.AddressedStorage,
				DropEvent e => e.Place,
				AccessEvent e => e.Place.PairedStorage,
				_ => null
			};
			
			if (place is not null)
				paths.Track(place);
		}
		
		foreach (var place in places)
			paths.Track(place);
		
		paths.Paired = new([..paths._pairs.Select(paths.PairUp)],
			[..function.MetadataLoops.Select(static region => region.Loop)], typePool);
		
		foreach (var root in paths._roots.Values)
			root.Number(paths._paths);
		
		return paths;
	}
	
	public MovePath GetRoot(VariableSymbol symbol) => _roots[symbol];
	
	public bool TracksElements(MovePath path) => _elementArrays.Contains(path);
	
	public IReadOnlyCollection<MovePath> ElementArrays => _elementArrays;
	
	private void MarkElementArrays(List<MemoryEvent> events)
	{
		foreach (var memoryEvent in events)
		{
			var place = memoryEvent switch
			{
				WriteEvent e => e.Place,
				AccessEvent e => e.Place,
				DropEvent e => e.Place,
				_ => null
			};
			
			if (place is not null)
				MarkElementArray(place);
		}
		
		foreach (var array in _elementArrays.ToList())
			_elementArrays.ExceptWith(array.ClearChildren());
	}
	
	private void MarkElementArray(Place place)
	{
		if (!_roots.TryGetValue(place.Root, out var root))
			return;
		
		var type = root.Type;
		for (var depth = 0; depth < place.Path.Length; depth++)
		{
			if (place.Path[depth] is IndexProjection { Index: null })
			{
				if (ShapeLayout.GetLength(type) is not null && Track(place with { Path = place.Path[..depth] }) is
					    { } array)
					_elementArrays.Add(array);
				
				return;
			}
			
			if (GetPartType(type, place.Path[depth]) is not { } part)
				return;
			
			type = part;
		}
	}
	
	public MovePath? Find(Place place) =>
		FindPrefix(place) is ({ } path, var depth) && depth == place.Path.Length ? path : null;
	
	public (MovePath? Path, int Depth) FindPrefix(Place place)
	{
		if (!_roots.TryGetValue(place.Root, out var path))
			return (null, 0);
		
		var depth = 0;
		while (depth < place.Path.Length && path.GetChild(place.Path[depth]) is { } child)
		{
			path = child;
			depth++;
		}
		
		return (path, depth);
	}
	
	public IEnumerable<MovePath> FindAncestors(Place place)
	{
		if (!_roots.TryGetValue(place.Root, out var path))
			yield break;
		
		foreach (var projection in place.Path)
		{
			yield return path;
			if (path.GetChild(projection) is not { } child)
				yield break;
			
			path = child;
		}
	}
	
	private void AddRoot(VariableSymbol symbol, TypeSymbol type)
	{
		if (_roots.ContainsKey(symbol))
			return;
		
		var root = new MovePath(null, type, CountParts(type));
		_roots.Add(symbol, root);
		SplitMixedParts(root);
	}
	
	private PairedMember PairUp((Place Owner, PairProjection Projection) pair)
	{
		var (owner, projection) = pair;
		var parent = Find(owner)!;
		var current = parent.GetChild(projection)!;
		var visited = projection with { IsVisited = true };
		var (fields, isCovered) =
			_typePool.GetPairedCopies((RecordSymbol)parent.Type, projection.Local, projection.Source);
		
		var copies = new List<MovePath>();
		foreach (var (field, form) in fields)
		{
			var place = owner.Project(new FieldProjection(field));
			if (field is GeneratedFieldsSymbol { Forms.Length: > 1 })
				place = place.Project(new FormProjection(form!));
			
			copies.Add(Track(place)!);
			if (form is not null && parent.GetChild(new FieldProjection(form)) is { } own)
				copies.Add(own);
		}
		
		return new(projection.Local, projection.Source, current, AddChild(parent, visited, current.Type), copies,
			isCovered);
	}
	
	private MovePath AddChild(MovePath path, Projection projection, TypeSymbol type)
	{
		var child = path.AddChild(projection, type, CountParts(type), IsPart(path.Type, projection));
		if (type is GeneratedFieldsType { Fields: { Only: null, Forms.Length: > 1 } fields })
		{
			foreach (var part in fields.Forms.Select(static form => new FormProjection(form)))
				AddChild(child, part, GetPartType(type, part)!);
		}
		
		return child;
	}
	
	private void SplitMixedParts(MovePath path) => SplitMixedParts(path, []);
	
	private void SplitMixedParts(MovePath path, ImmutableHashSet<TypeSymbol> containers)
	{
		var containsItself = containers.Contains(path.Type);
		if (containsItself || !HasMixedParts(path.Type))
			return;
		
		if (path.Type is not RecordSymbol record)
		{
			_elementArrays.Add(path);
			return;
		}
		
		foreach (var field in _typePool.GetStoredFields(record))
		{
			var projection = new FieldProjection(field);
			if (path.GetChild(projection) is not null)
				continue;
			
			var child = AddChild(path, projection, _typePool.GetTypeOfMember(field));
			SplitMixedParts(child, containers.Add(record));
		}
	}
	
	private MovePath? Track(Place place)
	{
		if (!_roots.TryGetValue(place.Root, out var path))
			return null;
		
		for (var depth = 0; depth < place.Path.Length; depth++)
		{
			var projection = place.Path[depth];
			if (_elementArrays.Contains(path))
				return null;
			
			if (path.GetChild(projection) is { } child)
			{
				path = child;
				continue;
			}
			
			if (GetPartType(path.Type, projection) is not { } type)
				return null;
			
			path = AddChild(path, projection, type);
			if (projection is PairProjection pair)
				_pairs.Add((place with { Path = place.Path[..depth] }, pair));
			
			SplitMixedParts(path);
		}
		
		return path;
	}
	
	private bool HasMixedParts(TypeSymbol type)
	{
		if (type is ArrayType array)
			return ShapeLayout.GetLength(array) is not null && HasMixedParts(array.ElementType);
		
		if (type is not RecordSymbol { IsUnion: false } record)
			return false;
		
		var fields = _typePool.GetStoredFields(record);
		return fields.Any(field => !field.IsRequired && _typePool.HasDefaultPart(_typePool.GetTypeOfMember(field))) &&
		       !fields.All(_typePool.HasDefault);
	}
	
	private TypeSymbol? GetPartType(TypeSymbol type, Projection projection) => (type, projection) switch
	{
		(RecordSymbol { IsUnion: false }, FieldProjection p) => _typePool.GetTypeOfMember(p.Field),
		(RecordSymbol { IsUnion: false }, PairProjection p) => _typePool.GetTypeOfMember(p.Field),
		(GeneratedFieldsType g, FormProjection p) => _typePool.GetGeneratedFieldsType(g.Owner,
			new(g.Fields.Forms, g.Fields.After) { Only = p.Form }),
		(PointerType p, DerefProjection) => p.BaseType,
		(ArrayType a, IndexProjection { Index: { } index }) when index >= 0 &&
		                                                         (index < a.Length || a.LengthParameter is not null) =>
			a.ElementType,
		_ => null
	};
	
	private bool IsPart(TypeSymbol type, Projection projection) => (type, projection) switch
	{
		(_, PairProjection) => false,
		(RecordSymbol { IsUnion: false } record, FieldProjection field) =>
			_typePool.GetStoredFields(record).Contains(field.Field),
		_ => true
	};
	
	private int CountParts(TypeSymbol type) => type switch
	{
		RecordSymbol { IsUnion: false } r => _typePool.GetStoredFields(r).Count,
		GeneratedFieldsType { Fields: { Only: null, Forms.Length: > 1 } fields } => fields.Forms.Length,
		ArrayType a when a.Length.Sign >= 0 && a.Length <= int.MaxValue => (int)a.Length,
		_ => 0
	};
}