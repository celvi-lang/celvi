using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<NamedTypeSymbol, InstanceMembers> _instanceMembers = [];
	private readonly List<NamedTypeSymbol> _expandingInstances = [];
	private int openQuestion = int.MaxValue;
	private int openQuestionCount;
	
	public ReadLog? Reads
	{
		get;
		set => SizeTable.Reads = field = value;
	}
	
	public T Track<T>(object key, Func<T> find, AnswerScope scope = AnswerScope.Whole) =>
		Reads is { } reads ? reads.Track(key, find, scope) : find();
	
	public (T Answer, bool DependsOnSelf) Ask<T>(Func<T> question)
	{
		var outer = openQuestion;
		openQuestion = int.MaxValue;
		var answer = question();
		var asked = openQuestion;
		var innermost = _expandingInstances.Count - 1;
		openQuestion = asked < innermost ? Math.Min(outer, asked) : outer;
		return (answer, asked <= innermost);
	}
	
	public static void ExpandMembers(NamedTypeSymbol instance) => instance.Expand?.Invoke(instance);
	
	public void ReadMembers(TypeSymbol type, FieldView view)
	{
		if (_expandingInstances.Count > 0 && type != _expandingInstances[^1])
			AskExpanding(type);
		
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
		
		reads.Recall((AnswerKind.Completion, type));
	}
	
	private void ReadLayout(TypeSymbol type)
	{
		AskExpanding(type);
		if (Reads is not { } reads || FieldView.GetDeclaration(type.OriginalDefinition) is not IDeclarationNode node)
			return;
		
		reads.Add(ReadKind.Layout, node);
		reads.Recall((AnswerKind.Completion, type));
	}
	
	private void ReadConformance(TypeSymbol type, TraitSymbol trait) =>
		Reads?.Add(ReadKind.Conformance, trait.Node, type);
	
	private void AskExpanding(TypeSymbol type)
	{
		if (type is not NamedTypeSymbol named || _expandingInstances.IndexOf(named) is not (>= 0 and var index))
			return;
		
		openQuestion = Math.Min(openQuestion, index);
		openQuestionCount++;
	}
}