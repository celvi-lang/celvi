using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public readonly record struct Answer<T>(T Value, Findings Findings)
{
	public bool HasErrors => Findings.HasErrors;
}

public sealed record FoundDiagnostic(DiagnosticList List, Diagnostic Diagnostic)
{
	public bool IsError => Diagnostic.Severity == DiagnosticSeverity.Error;
}

public sealed record InstanceErrors(TypeSymbol Type, ErrorContainment.Owner Owner, IReadOnlyList<Diagnostic> Errors);

public sealed record SizeCheck
(
	TypeSymbol Type,
	SourceLocation Location,
	FunctionSymbol? Owner,
	ErrorContainment.Owner ErrorOwner
);

public sealed class Findings
{
	public static Findings None { get; } = new();
	
	private readonly List<object> _items = [];
	private readonly List<(DiagnosticList List, DiagnosticTarget Outer)> _listened = [];
	
	public bool HasErrors { get; private set; }
	public bool IsApplied { get; private set; }
	public bool IsEmpty => _items.Count == 0;
	public IReadOnlyList<IResolvedExpressionNode> Parts { get; set; } = [];
	
	public IEnumerable<Diagnostic> Errors => Find<object>().SelectMany(static item => item switch
	{
		FoundDiagnostic { IsError: true, Diagnostic: var error } => [error],
		InstanceErrors instance => instance.Errors,
		_ => []
	});
	
	public void Listen(DiagnosticList list)
	{
		if (!_listened.Exists(listened => listened.List == list))
			_listened.Add((list, list.Redirect(new DiagnosticTarget(diagnostic =>
				Add(new FoundDiagnostic(list, diagnostic))))));
	}
	
	public void StopListening()
	{
		foreach (var (list, outer) in Enumerable.Reverse(_listened))
			list.Redirect(outer);
		
		_listened.Clear();
	}
	
	public void Add(object item)
	{
		_items.Add(item);
		HasErrors |= item is InstanceErrors or FoundDiagnostic { IsError: true } or Findings { HasErrors: true };
	}
	
	public void Apply(Action<object> apply)
	{
		if (IsApplied)
			return;
		
		IsApplied = true;
		_items.ForEach(apply);
	}
	
	public IReadOnlyList<T> Find<T>()
	{
		var found = new List<T>();
		Collect(found, new(ReferenceEqualityComparer.Instance));
		return found;
	}
	
	private void Collect<T>(List<T> found, HashSet<Findings> seen)
	{
		if (!seen.Add(this))
			return;
		
		foreach (var item in _items)
		{
			if (item is Findings inner)
				inner.Collect(found, seen);
			else if (item is T match)
				found.Add(match);
		}
	}
}