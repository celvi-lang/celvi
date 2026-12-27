using System.Collections.Immutable;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector
{
	public void DeclareOpen(ImmutableArray<OpenCopy> copies)
	{
		foreach (var copy in copies)
		{
			_symbols.AddOpen(copy);
			Containment?.AddAccessors(copy.Members);
			bodies!.Await(copy.File, copy.Members);
			if (_symbolTable.DeclarationSymbols[copy.Owner] is not FileSymbol file)
				continue;
			
			foreach (var member in copy.Members)
				Modules.Place(file, _symbolTable.DeclarationSymbols[member]);
		}
		
		Declare([
			..copies.SelectMany<OpenCopy, Batch>(static copy => copy.Owner is FileNode
				? copy.Members.Select(member => new Batch(copy.File, member, [..member.OwnedDeclarations]))
				: [new(copy.File, copy.Owner, copy.Members, false) { Copy = copy }])
		]);
	}
	
	public void CheckOpen(IReadOnlyList<OpenCopy> copies)
	{
		AddImpliedConformances();
		CheckDeclarations(
			[..copies.Where(static copy => copy.Owner is FileNode).SelectMany(static copy => copy.Members)], () =>
			{
				foreach (var copy in copies.Where(static copy => copy.Owner is not FileNode))
					Check(copy);
			});
	}
	
	public void ListOpen(IDeclarationNode owner, IReadOnlyList<OpenCopy> copies, Func<object, bool> hides)
	{
		_symbols.ListOpen(owner, copies, hides);
		if (copies.All(static copy => copy.Cases.IsEmpty) ||
		    _symbolTable.DeclarationSymbols[owner] is not EnumSymbol enumType)
			return;
		
		using var frame = Own(enumType);
		var context = _declarations[enumType].Context;
		var cases = _typePool.GetCases(enumType);
		if (enumType.IsMatch)
			CollectMatchValues(cases, _typePool.GetMatchedType(enumType), context);
		else
			CollectCaseValues(cases, enumType, context, enumType.Node.TagType is { } tag
				? ResolveTagType(tag, context)
				: enumType.IsExternal
					? NativeSymbols.Int32
					: null);
	}
	
	private bool AreTogether(ImplSymbol? impl, ImplSymbol? other) =>
		bodies!.Templates.AreTogether(impl?.Node, other?.Node);
	
	private void Check(OpenCopy copy)
	{
		using var frame = Own(copy.Owner);
		switch (_symbolTable.DeclarationSymbols[copy.Owner])
		{
			case TraitSymbol:
				CheckMembers(copy.Members, "traits");
				break;
			
			case ImplSymbol:
				CheckMembers(copy.Members, "impl blocks");
				break;
			
			case RecordSymbol record:
				CheckForms(copy.Members);
				CheckDestructors(record, copy.Members);
				ReportConstructorConflicts([
					..record.Node.Members.Where(member => copy.Members.Any(added =>
						bodies!.Templates.AreTogether(member, added))),
					..copy.Members
				]);
				
				break;
			
			case EnumSymbol enumType:
				CheckForms(copy.Members);
				foreach (var enumCase in copy.CaseSymbols)
				{
					using var part = OwnPart(enumCase.Node);
					GetFormTypes(enumType, enumCase);
					CheckCase(enumType, enumCase);
				}
				
				break;
		}
	}
}