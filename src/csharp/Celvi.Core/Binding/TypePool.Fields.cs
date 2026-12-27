using System.Diagnostics.CodeAnalysis;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<TypeSymbol, OrderedDictionary<string, MemberSymbol>> _nativeMembers = [];
	private readonly Dictionary<TypedMemberSymbol, TypeSymbol> _memberTypes = [];
	
	public void RegisterMember(TypeSymbol containingType, TypedMemberSymbol member, TypeSymbol memberType)
	{
		_nativeMembers.GetOrAdd(containingType)[member.Name] = member;
		_memberTypes[member] = memberType;
	}
	
	public void RegisterFieldType(FieldSymbol field, TypeSymbol type) => _memberTypes[field] = type;
	
	public TypeSymbol? FindTypeOfMember(TypedMemberSymbol member) => _memberTypes.GetValueOrDefault(member);
	
	public TypeSymbol GetTypeOfMember(TypedMemberSymbol member) => _memberTypes[member];
	
	public bool TryGetTypeOfMember(MemberSymbol member, [NotNullWhen(true)] out TypeSymbol? type)
	{
		if (member is TypedMemberSymbol m)
			return _memberTypes.TryGetValue(m, out type);
		
		type = null;
		return false;
	}
	
	public IReadOnlyList<MemberSymbol> GetMembers(TypeSymbol type)
	{
		if (type is NamedTypeSymbol named)
			return GetFields(named) ?? [];
		
		return _nativeMembers.TryGetValue(type, out var members) ? members.Values : [];
	}
	
	public MemberSymbol? ResolveMember(TypeSymbol type, string name) => type is NamedTypeSymbol named
		? GetFields(named)?.FirstOrDefault(field => field.Name == name)
		: _nativeMembers.GetValueOrDefault(type)?.GetValueOrDefault(name);
	
	public int GetFieldIndex(TypeSymbol type, MemberSymbol member)
	{
		var members = GetMembers(type);
		var index = 0;
		while (members[index].Name != member.Name)
			index++;
		
		return index;
	}
	
	public TypeSymbol GetFieldType(TypeSymbol type, FieldSymbol field) =>
		GetTypeOfMember((FieldSymbol)GetMembers(type)[GetFieldIndex(type, field)]);
	
	private IReadOnlyList<FieldSymbol>? GetFields(NamedTypeSymbol type)
	{
		if (IsExpanding(type))
			return null;
		
		var written = _writtenFields.Ask(type);
		return Open.Contains(AnswerKind.WrittenFields, type) ? written : _fields.Ask(type);
	}
	
	private IReadOnlyList<FieldSymbol> FindFields(NamedTypeSymbol type)
	{
		if (type.IsGenericInstance)
			RegisterCopiedFields(type);
		else
			Declarations!.ResolveFields(type, true);
		
		return ListFields(type);
	}
	
	private IReadOnlyList<FieldSymbol> FindWrittenFields(NamedTypeSymbol type)
	{
		if (type.IsGenericInstance)
			RegisterSubstitutedFields(type);
		else
			Declarations!.ResolveFields(type, false);
		
		return ListWrittenFields(type);
	}
	
	private IReadOnlyList<FieldSymbol> ListFields(NamedTypeSymbol type) =>
		type is RecordSymbol record
			? [..NameFields(record.Members.OfType<FieldSymbol>()).Where(_memberTypes.ContainsKey)]
			: [];
	
	private IReadOnlyList<FieldSymbol> ListWrittenFields(NamedTypeSymbol type) => type.IsGenericInstance
		? ListFields(type)
		: [..NameFields(type.Written.Stored.OfType<FieldSymbol>()).Where(_memberTypes.ContainsKey)];
	
	private static IEnumerable<FieldSymbol> NameFields(IEnumerable<FieldSymbol> fields) => fields
		.GroupBy(static field => field.Name)
		.Select(static sameName => sameName.Last());
	
	private IReadOnlyList<FieldSymbol> ListCyclicFields(NamedTypeSymbol type)
	{
		if (type is RecordSymbol record)
			foreach (var field in (type.IsGenericInstance ? record.Members : type.Written.Stored).OfType<FieldSymbol>())
				_memberTypes.TryAdd(field, NativeSymbols.Invalid);
		
		return ListWrittenFields(type);
	}
	
	private void RegisterSubstitutedFields(NamedTypeSymbol instance)
	{
		var map = CreateMap(instance.Definition.TypeParameters, instance.TypeArguments);
		if (instance is EnumSymbol { Definition: EnumSymbol definition } enumType)
		{
			for (var i = 0; i < definition.Cases.Length; i++)
			{
				var payloadTypes = GetPayloadTypes(definition, definition.Cases[i]);
				for (var j = 0; j < payloadTypes.Length; j++)
					RegisterFieldType(enumType.Cases[i].Fields[j], Substitute(payloadTypes[j], map));
			}
			
			return;
		}
		
		var fields = ((RecordSymbol)instance).Members
			.OfType<FieldSymbol>()
			.Where(static field => field.Copy is null)
			.FirstOfEach(static field => field.Name)
			.ToDictionary(static field => field.Name);
		
		foreach (var field in GetMembers(instance.Definition).OfType<FieldSymbol>())
			RegisterFieldType(fields[field.Name], Substitute(GetTypeOfMember(field), map));
	}
	
	private void RegisterCopiedFields(NamedTypeSymbol instance)
	{
		if (instance is EnumSymbol enumType)
		{
			foreach (var (copy, payload, _, _) in ExpandEnumInstance(enumType))
			{
				for (var i = 0; i < payload.Length; i++)
					RegisterFieldType(copy.Fields[i], payload[i]);
			}
			
			AddEnumOperations(enumType);
			return;
		}
		
		foreach (var copy in ExpandInstance((RecordSymbol)instance))
		{
			if (copy.Member is FieldSymbol field)
				RegisterFieldType(field, copy.Type!);
		}
	}
	
	public IEnumerable<FieldSymbol> GetRecordFields(TypeSymbol type, FieldView view) =>
		type is RecordSymbol { IsUnion: false } record
			? NameFields(record.Members.OfType<FieldSymbol>().Where(field => view.CanRead(type, field)))
			: [];
	
	private TypeSymbol FindListedType(RecordSymbol record, FieldSymbol field, FieldView view)
	{
		_ = ReadsItself(record, view) ? _writtenFields.Ask(record) : GetFields(record);
		return _memberTypes.GetValueOrDefault(field, NativeSymbols.Invalid);
	}
	
	public bool IsResolvingFields(NamedTypeSymbol type) =>
		Open.Contains(AnswerKind.Fields, type) || Open.Contains(AnswerKind.WrittenFields, type);
	
	private bool ReadsItself(RecordSymbol record, FieldView view) => record.IsGenericInstance
		? IsExpanding(record)
		: view.Owners.Contains(record.Node);
}