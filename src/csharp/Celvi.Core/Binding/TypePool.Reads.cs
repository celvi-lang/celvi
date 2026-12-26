using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	public ReadLog? Reads
	{
		get => Open.Reads;
		set => Open.Reads = value;
	}
	
	public T Track<T>(AnswerKind kind, object key, Func<T> find, AnswerScope scope = AnswerScope.Whole) =>
		Reads is { } reads ? reads.Track(kind, key, find, scope) : find();
	
	public static void ExpandMembers(NamedTypeSymbol instance) => instance.Expand?.Invoke(instance);
	
	public void ReadMembers(TypeSymbol type, FieldView view)
	{
		if (type != Open.FindInnermost<NamedTypeSymbol>(AnswerKind.Members))
			Open.ReliesOn(AnswerKind.Members, type);
		
		if (Reads is not { } reads)
			return;
		
		IEnumerable<IDeclarationNode> lists = type is ModuleType module
			? module.Index.GetModules(module.Path)
				.SelectMany(static found => found.Files)
				.Select(static file => file.Syntax)
			: FieldView.GetDeclaration(type.OriginalDefinition) is IDeclarationNode declaration
				? [declaration]
				: [];
		
		foreach (var list in lists.Where(list => !view.Owners.Contains(list)))
			reads.Add(ReadKind.Members, list);
	}
	
	private void ReadLayout(TypeSymbol type)
	{
		Open.ReliesOn(AnswerKind.Members, type);
		if (Reads is not { } reads || FieldView.GetDeclaration(type.OriginalDefinition) is not IDeclarationNode node)
			return;
		
		reads.Add(ReadKind.Layout, node);
	}
	
	private void ReadConformance(TypeSymbol type, TraitSymbol trait) =>
		Reads?.Add(ReadKind.Conformance, trait.Node, type);
}