using System.Collections.Immutable;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<RecordSymbol, IReadOnlyList<FieldSymbol>> _storedFields = [];
	
	public IReadOnlyList<FieldSymbol> GetStoredFields(RecordSymbol record)
	{
		var fields = GetMembers(record).OfType<FieldSymbol>().ToList();
		if (record.FieldForms.IsEmpty || !ContainsTypeParameters(record))
			return fields;
		
		if (_storedFields.TryGetValue(record, out var known))
			return known;
		
		var isKnown = true;
		var gaps = record.FieldForms.ToLookup(form => FindFieldBefore(record, fields, form));
		var stored = new List<FieldSymbol>();
		AddGap(null, 0);
		for (var i = 0; i < fields.Count; i++)
		{
			if (fields[i].Copy is not null)
				continue;
			
			stored.Add(fields[i]);
			AddGap(fields[i], i + 1);
		}
		
		if (isKnown)
			_storedFields[record] = stored;
		
		return stored;
		
		void AddGap(FieldSymbol? after, int start)
		{
			var copies = new Queue<FieldSymbol>(fields.Skip(start).TakeWhile(static field => field.Copy is not null));
			var known = copies.Select(static copy => copy.Node).ToHashSet();
			var forms = gaps[after].ToList();
			for (var i = 0; i < forms.Count; i++)
			{
				if (known.Contains(forms[i].Node))
					continue;
				
				var unknown = forms.Skip(i).TakeWhile(form => !known.Contains(form.Node)).ToImmutableArray();
				while (copies.TryPeek(out var copy) && forms.FindIndex(form => form.Node == copy.Node) < i)
					stored.Add(copies.Dequeue());
				
				var run = new GeneratedFieldsSymbol(unknown, after);
				var type = GetGeneratedFieldsType(record, run);
				isKnown &= type.FieldTypes.Length == unknown.Length;
				RegisterFieldType(run, type);
				stored.Add(run);
				i += unknown.Length;
			}
			
			stored.AddRange(copies);
		}
	}
	
	public bool HasUnknownFields(RecordSymbol record) =>
		GetStoredFields(record).Any(static field => field is GeneratedFieldsSymbol);
	
	public IReadOnlyList<FieldSymbol> GetWrittenFields(RecordSymbol record) =>
	[
		..GetStoredFields(record).SelectMany(IEnumerable<FieldSymbol> (field) =>
			field is GeneratedFieldsSymbol run ? run.Forms : [field])
	];
	
	public GeneratedFieldsType GetGeneratedFieldsType(RecordSymbol owner, GeneratedFieldsSymbol fields) => new(owner,
		fields,
		[
			..ContainsTypeParameters(owner)
				? fields.Selected.Select(FindTypeOfMember).OfType<TypeSymbol>()
					.Select(type => SubstituteOwn(owner, type))
				: GetRunCopies(owner, fields).Where(fields.Selects).Select(GetTypeOfMember)
		]);
	
	public IEnumerable<FieldSymbol> GetGeneratedFields(RecordSymbol record, GeneratedFieldsSymbol run,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active)
	{
		var copies = GetRunCopies(record, run);
		var end = run.To is { } to ? copies.IndexOf((FieldSymbol)FindFormCopy(record, to, active)!) : copies.Count;
		return copies.Take(end).Skip(run.From is { } from
			? copies.IndexOf((FieldSymbol)FindFormCopy(record, from, active)!) + 1
			: 0).Where(run.Selects);
	}
	
	private List<FieldSymbol> GetRunCopies(RecordSymbol record, GeneratedFieldsSymbol run)
	{
		var fields = GetMembers(record).OfType<FieldSymbol>().ToList();
		var start = run.After is { } after ? fields.FindIndex(field => field.Name == after.Name) + 1 : 0;
		return fields.Skip(start)
			.TakeWhile(static field => field.Copy is not null)
			.Where(field => run.Forms.Any(form => form.Node == field.Node))
			.ToList();
	}
	
	private static FieldSymbol? FindFieldBefore(RecordSymbol record, List<FieldSymbol> fields, FieldSymbol form)
	{
		var slot = record.Node.FormSlots.GetValueOrDefault(form.Node!, record.Node.Members.Length);
		return fields.FindLast(field => field.Copy is null && record.Node.Members.IndexOf(field.Node!) < slot);
	}
	
	private IEnumerable<TypeSymbol> GetPayloadParts(EnumSymbol enumType)
	{
		var payloads = enumType.Cases.SelectMany(enumCase => GetPayloadTypes(enumType, enumCase));
		return enumType.CaseForms.IsEmpty || !ContainsTypeParameters(enumType)
			? payloads
			: payloads.Concat(enumType.CaseForms
				.Where(form => enumType.Cases.All(enumCase => enumCase.Copy is null || enumCase.Node != form.Node))
				.SelectMany(static form => form.Fields)
				.Select(FindTypeOfMember)
				.OfType<TypeSymbol>()
				.Select(type => SubstituteOwn(enumType, type)));
	}
	
	private TypeSymbol SubstituteOwn(NamedTypeSymbol owner, TypeSymbol type) => owner.IsGenericInstance
		? Substitute(type, CreateMap(owner.Definition.TypeParameters, owner.TypeArguments))
		: type;
}