using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed class OpenQuestions
{
	private readonly List<(AnswerKind Kind, object Key)> _open = [];
	private readonly List<Action<StateSnapshot>> _saves = [];
	private readonly Dictionary<int, List<Action>> _temporary = [];
	private int lowestReliedOn = int.MaxValue;
	private int lastReliedOn = int.MaxValue;
	private ImmutableSortedSet<int> unfinished = [];
	private ImmutableSortedSet<int> lastUnfinished = [];
	private List<Action>? heldReports;
	private int lookDepth;
	
	public IDeclarations? Declarations { get; set; }
	public IBodies? Bodies { get; set; }
	public bool SawUnfinished => !lastUnfinished.IsEmpty;
	public bool SeesUnfinished => !unfinished.IsEmpty;
	
	internal void Add(Action<StateSnapshot> save) => _saves.Add(save);
	
	internal void Save(StateSnapshot snapshot)
	{
		foreach (var save in _saves)
			save(snapshot);
		
		snapshot.Save(_saves);
		snapshot.Save(_open);
		snapshot.Save(_temporary);
		snapshot.SaveValue(() => lowestReliedOn, value => lowestReliedOn = value);
		snapshot.SaveValue(() => lastReliedOn, value => lastReliedOn = value);
		snapshot.SaveValue(() => unfinished, value => unfinished = value);
		snapshot.SaveValue(() => lastUnfinished, value => lastUnfinished = value);
		snapshot.SaveValue(() => heldReports, value => heldReports = value);
		snapshot.SaveValue(() => lookDepth, value => lookDepth = value);
		snapshot.SaveValue(() => Declarations, value => Declarations = value);
		snapshot.SaveValue(() => Bodies, value => Bodies = value);
	}
	
	public bool Contains(AnswerKind kind, object key) => _open.Contains((kind, key));
	
	public int Count(AnswerKind kind, NamedTypeSymbol definition) => _open.Count(entry =>
		entry.Kind == kind && entry.Key is NamedTypeSymbol type && type.OriginalDefinition == definition);
	
	public int Count(GlobalSymbol constant) =>
		_open.Count(entry => entry.Key is TypeConstantUse use && use.Constant == constant);
	
	public bool IsInHeader => _open.Exists(IsHeader);
	
	private static bool IsRun((AnswerKind Kind, object Key) entry) =>
		entry.Kind is AnswerKind.Generated or AnswerKind.Header;
	
	private static bool IsHeader((AnswerKind Kind, object Key) entry) =>
		entry.Kind is AnswerKind.Header or AnswerKind.MemberHeaders;
	
	public List<(AnswerKind Kind, object Key)> FindOuterHeaders() =>
		_open[..(_open.FindLastIndex(static entry => entry.Kind == AnswerKind.Generated) + 1)].FindAll(IsHeader);
	
	public void ReportCycle(AnswerKind kind, object key)
	{
		var index = _open.IndexOf((kind, key));
		if (index >= lookDepth)
			Declarations!.ReportCycle(_open[index..]);
	}
	
	public void Look(Action look)
	{
		var outer = (lookDepth, lowestReliedOn);
		lookDepth = _open.Count;
		look();
		(lookDepth, lowestReliedOn) = outer;
	}
	
	public (AnswerKind Kind, object Key)? FindBlocker() => lastReliedOn < lookDepth ? _open[lastReliedOn] : null;
	
	public (AnswerKind Kind, object Key)? FindSeen() => SawUnfinished ? _open[lastUnfinished[0]] : null;
	
	public T? FindInnermost<T>(AnswerKind kind) where T : class =>
		_open.FindLast(entry => entry.Kind == kind && entry.Key is T).Key as T;
	
	public IEnumerable<(AnswerKind Kind, object Key)> GetAbove((AnswerKind Kind, object Key) entry) =>
		_open.Skip(_open.IndexOf(entry) + 1);
	
	public void SeeUnfinished((AnswerKind Kind, object Key) entry) =>
		unfinished = unfinished.Add(_open.IndexOf(entry));
	
	public void SeeUnfinished(ImmutableSortedSet<int> entries) => unfinished = unfinished.Union(entries);
	
	public ImmutableSortedSet<int> KeepForRun(Action forget)
	{
		_temporary.GetOrAdd(Math.Max(_open.FindLastIndex(IsRun), lastUnfinished[^1])).Add(forget);
		return lastUnfinished;
	}
	
	public bool ReliesOn(AnswerKind kind, object key)
	{
		var index = _open.IndexOf((kind, key));
		if (index < 0)
			return false;
		
		lowestReliedOn = Math.Min(lowestReliedOn, index);
		if (index < lookDepth)
			SeeUnfinished((kind, key));
		
		return true;
	}
	
	public T Answer<T>(AnswerKind kind, object key, Func<T> find, out bool isFinal)
	{
		if (!Bodies!.IsGenerating)
			return Enter(kind, key, () => Bodies.Detach(find), out isFinal);
		
		var errors = new List<Diagnostic>();
		var isAnswerFinal = false;
		var (answer, reports) = Hold(() =>
			Enter(kind, key, () => Bodies.Detach(find, null, errors), out isAnswerFinal));
		
		isFinal = isAnswerFinal;
		if (errors.Count > 0)
			reports.Add(() => Bodies.Report(errors));
		
		reports.ForEach(SawUnfinished ? Report : static report => report());
		return answer;
	}
	
	public (T Answer, List<Action> Reports) Hold<T>(Func<T> find)
	{
		var outer = heldReports;
		var reports = heldReports = [];
		try
		{
			return (find(), reports);
		}
		finally
		{
			heldReports = outer;
		}
	}
	
	public void Report(Action report)
	{
		if (heldReports is null)
			report();
		else
			heldReports.Add(report);
	}
	
	public T Enter<T>(AnswerKind kind, object key, Func<T> find, out bool isFinal) => Watch(() =>
	{
		_open.Add((kind, key));
		try
		{
			return find();
		}
		finally
		{
			_open.RemoveAt(_open.Count - 1);
			if (_temporary.Remove(_open.Count, out var ended))
				ended.ForEach(static forget => forget());
		}
	}, out isFinal);
	
	public T Watch<T>(Func<T> find, out bool isFinal)
	{
		var depth = _open.Count;
		var (outerReliedOn, outerUnfinished) = (lowestReliedOn, unfinished);
		(lowestReliedOn, unfinished) = (int.MaxValue, []);
		try
		{
			return find();
		}
		finally
		{
			(lastReliedOn, lastUnfinished) = (lowestReliedOn, unfinished.Remove(depth));
			isFinal = lowestReliedOn >= depth;
			lowestReliedOn = isFinal ? outerReliedOn : Math.Min(outerReliedOn, lowestReliedOn);
			unfinished = SawUnfinished ? outerUnfinished.Union(lastUnfinished) : outerUnfinished;
		}
	}
}