using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<TypeSymbol, List<LocalMember>> _localMembers = [];
	
	public void SetLocalMembers(TypeSymbol definition, List<LocalMember> locals) => _localMembers[definition] = locals;
	
	public List<LocalMember> FindLocalMembers(TypeSymbol type, string name) =>
		[..(_localMembers.GetValueOrDefault(type.OriginalDefinition) ?? []).Where(local => local.Name.Text == name)];
	
	public MetadataListType GetListType(TypeInfoType info, MetadataListKind kind) =>
		_metadataListTypes[(info.Described, kind)];
	
	public (bool Holds, MetadataItem? Item)? FindPairedItem(MetadataLoop loop,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? substitution)
	{
		var (local, source, _) = loop.Pairing!;
		if (!active.TryGetValue(source, out var tested))
			return null;
		
		var owner = SubstituteCopy(loop.Described, substitution);
		var listed = SubstituteCopy(source.Described, substitution);
		if (ContainsTypeParameters(owner) || ContainsTypeParameters(listed))
			return null;
		
		var item = FindItems(loop, owner, active).FirstOrDefault(item =>
			FindOrigin(local, owner, item) is { } origin && origin.Kind == source.Kind && origin.Listed == listed &&
			IsSameItem(origin.Kind, origin.Item, tested));
		
		return (item is not null, item);
	}
	
	public bool? DecideItemTest(MetadataKind kind, MetadataLoop loop, TypeSymbol? tested, TypeSymbol? owner,
		bool requiresConstant)
	{
		var source = loop.Pairing?.Source ?? loop;
		if (source.CaseLoop is not null || source.FunctionLoop is not null || source.SplicedParameters is not null ||
		    source.PositionLoop is not null || ContainsTypeParameters(source.Described))
			return null;
		
		var active = new Dictionary<MetadataLoop, MetadataItem>();
		List<bool?> results =
		[
			..FindItems(source, source.Described, active).Select(item =>
			{
				active[source] = item;
				return kind == MetadataKind.PairTest
					? FindPairedItem(loop, active, null)?.Holds
					: loop == source
						? FoldMetadataTest(kind, loop, item, ExtendCopy(null, loop, item), tested, owner,
							requiresConstant)
						: null;
			}).Distinct()
		];
		
		return results is [var only] ? only : null;
	}
	
	public (ImmutableArray<(FieldSymbol Field, FieldSymbol? Form)> Copies, bool IsCovered) GetPairedCopies(
		RecordSymbol record, LocalMember? local, MetadataLoop source) => local is null
		? (GetListedCopies(record, source.View), record == source.Described)
		: GetLocalCopies(record, local, source);
	
	private ImmutableArray<(FieldSymbol Field, FieldSymbol? Form)>
		GetListedCopies(RecordSymbol record, FieldView view) =>
	[
		..GetStoredFields(record)
			.SelectMany(IEnumerable<(FieldSymbol, FieldSymbol?)> (field) => field is GeneratedFieldsSymbol run
				? run.Forms.Select(form => ((FieldSymbol)run, (FieldSymbol?)form))
				: [(field, null)])
			.Where(copy => view.CanRead(record, copy.Item2 ?? copy.Item1))
	];
	
	private (ImmutableArray<(FieldSymbol Field, FieldSymbol? Form)> Copies, bool IsCovered) GetLocalCopies(
		RecordSymbol record, LocalMember local, MetadataLoop source)
	{
		var copies = ImmutableArray.CreateBuilder<(FieldSymbol, FieldSymbol?)>();
		var isCovered = local.Declared.Value is var (template, _) && template.Kind == source.Kind &&
		                source.View.Covers(template.View);
		
		foreach (var field in GetStoredFields(record))
		{
			if (field is GeneratedFieldsSymbol run)
			{
				foreach (var form in run.Forms.Where(form => local.Forms.Contains(form.Node!)))
				{
					copies.Add((run, form));
					isCovered &= local.Declared.Value is var (loop, _) &&
					             SubstituteOwn(record, loop.Described) == source.Described;
				}
				
				continue;
			}
			
			if (field.Node is not { } node || !local.Forms.Contains(node) && !local.Copies.ContainsKey(node))
				continue;
			
			copies.Add((field, null));
			isCovered &= FindOrigin(local, record, new(0, field.Name, field, null, null)) is { } origin &&
			             origin.Kind == source.Kind && origin.Listed == source.Described;
		}
		
		return (copies.ToImmutable(), isCovered);
	}
	
	private TypeSymbol SubstituteCopy(TypeSymbol type, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? map) =>
		map is null ? type : Substitute(type, map);
	
	private LocalOrigin? FindOrigin(LocalMember local, TypeSymbol owner, MetadataItem item)
	{
		var declaration = item.Declaration ?? item.Field?.Node ?? (object?)item.Case?.Node;
		if (declaration is null)
			return null;
		
		if (local.Copies.TryGetValue(declaration, out var copied))
			return copied.Value;
		
		if (!local.Forms.Contains(declaration) || local.Declared.Value is not var (loop, _))
			return null;
		
		var items = owner switch
		{
			RecordSymbol record => _instanceCopies.GetValueOrDefault(record)?
				.FirstOrDefault(copy => IsMember(copy.Member, item))?.Items,
			EnumSymbol enumType => _caseCopies.GetValueOrDefault(enumType)?
				.FirstOrDefault(copy => copy.Case == item.Case)?.Items,
			_ => null
		};
		
		return items?.GetValueOrDefault(loop) is { } origin
			? new(Substitute(loop.Described, CreateMap(owner.OriginalDefinition is NamedTypeSymbol definition
				? definition.TypeParameters
				: [], owner.TypeArguments)), loop.Kind, origin)
			: null;
	}
	
	private static bool IsMember(Symbol member, MetadataItem item) => member switch
	{
		MethodSymbol method => method.Function == item.Function?.Symbol,
		PropertySymbol property => property.Getter is FunctionAccessor { Function: var getter } &&
		                           getter == item.Function?.Symbol,
		GlobalSymbol global => global == item.Global?.Symbol,
		_ => member == item.Field
	};
	
	private static bool IsSameItem(MetadataListKind kind, MetadataItem first, MetadataItem second) =>
		kind == MetadataListKind.TypeArguments
			? first.Index == second.Index
			: IdentifyItem(first) is { } identity && identity == IdentifyItem(second);
	
	private static Symbol? IdentifyItem(MetadataItem item) => item.Field ?? item.Case ?? item.Function?.Symbol ??
		item.Global?.Symbol ?? item.Definition ?? item.Type;
}