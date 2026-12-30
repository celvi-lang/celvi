using System.Collections;
using Celvi.Core;
using Celvi.Core.Text;

namespace Celvi.Diagnostics;

public readonly record struct DiagnosticTarget(Action<Diagnostic>? Listener, List<Diagnostic>? List = null);

public sealed class DiagnosticList : IEnumerable<Diagnostic>
{
	public int Count { get; private set; }
	public int ErrorCount => target.List is { } list ? list.Count(IsError) : errorCount;
	
	private readonly SortedList<LineColumnKey, List<Diagnostic>> _diagnostics = [];
	private readonly List<(LineColumnKey Key, Diagnostic Diagnostic)> _added = [];
	private DiagnosticTarget target;
	private int errorCount;
	
	public IDiagnosticGate? Gate { get; set; }
	
	public DiagnosticList() : this([])
	{
	}
	
	public DiagnosticList(IEnumerable<Diagnostic> diagnostics)
	{
		AddRange(diagnostics);
	}
	
	public DiagnosticTarget Redirect(List<Diagnostic>? list) => Redirect(new DiagnosticTarget(null, list));
	
	public DiagnosticTarget Redirect(DiagnosticTarget next)
	{
		var previous = target;
		target = next;
		return previous;
	}
	
	public void Add(Diagnostic diagnostic)
	{
		if (Gate?.Admit(diagnostic) == false)
			return;
		
		if (target != default)
		{
			target.Listener?.Invoke(diagnostic);
			target.List?.Add(diagnostic);
			return;
		}
		
		var key = new LineColumnKey(diagnostic.Line, diagnostic.Column);
		var bucket = _diagnostics.GetOrAdd(key);
		if (bucket.Exists(added => ReferenceEquals(added, diagnostic)))
			return;
		
		Gate?.Record(diagnostic);
		bucket.Add(diagnostic);
		_added.Add((key, diagnostic));
		Count++;
		
		if (IsError(diagnostic))
			errorCount++;
	}
	
	public void Error(SourceLocation location, string message) =>
		Add(new(DiagnosticSeverity.Error, location, message));
	
	public int Mark => target.List?.Count ?? _added.Count;
	
	public IEnumerable<Diagnostic> WithoutRepeats()
	{
		var misplaced = new HashSet<SourceLocation>();
		return this.Where(diagnostic => !diagnostic.IsMisplaced || misplaced.Add(diagnostic.SourceLocation));
	}
	
	public int CountErrorsSince(int mark) => ErrorsSince(mark).Count();
	
	public IEnumerable<Diagnostic> AddedSince(int mark) =>
		(target.List ?? _added.Select(static added => added.Diagnostic)).Skip(mark);
	
	public IEnumerable<Diagnostic> ErrorsSince(int mark) =>
		AddedSince(mark).Where(IsError);
	
	private static bool IsError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error;
	
	public void Rollback(int mark)
	{
		if (target.List is { } list)
		{
			list.RemoveRange(mark, list.Count - mark);
			return;
		}
		
		for (var i = _added.Count - 1; i >= mark; i--)
		{
			var (key, diagnostic) = _added[i];
			var bucket = _diagnostics[key];
			bucket.RemoveAt(bucket.Count - 1);
			if (bucket.Count == 0)
				_diagnostics.Remove(key);
			
			Count--;
			if (IsError(diagnostic))
				errorCount--;
		}
		
		_added.RemoveRange(mark, _added.Count - mark);
	}
	
	public void AddRange(params IEnumerable<Diagnostic> diagnostics)
	{
		foreach (var diagnostic in diagnostics)
			Add(diagnostic);
	}
	
	public IEnumerator<Diagnostic> GetEnumerator() => _diagnostics.Values.SelectMany(static d => d).GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	
	private readonly record struct LineColumnKey(int Line, int Column) : IComparable<LineColumnKey>
	{
		public int CompareTo(LineColumnKey other)
		{
			var lineComparison = Line.CompareTo(other.Line);
			if (lineComparison != 0)
				return lineComparison;
			
			return Column.CompareTo(other.Column);
		}
	}
}