using Celvi.Core.Collections;

namespace Celvi.Core.Binding;

public sealed class OpenQuestions
{
	private readonly List<(AnswerKind Kind, object Key)> _open = [];
	private readonly List<Action<StateSnapshot>> _saves = [];
	private int lowestReliedOn = int.MaxValue;
	
	public ReadLog? Reads { get; set; }
	public IDeclarations? Declarations { get; set; }
	public IBodies? Bodies { get; set; }
	
	internal void Add(Action<StateSnapshot> save) => _saves.Add(save);
	
	internal void Save(StateSnapshot snapshot)
	{
		foreach (var save in _saves)
			save(snapshot);
		
		snapshot.Save(_saves);
		snapshot.Save(_open);
		snapshot.SaveValue(() => lowestReliedOn, value => lowestReliedOn = value);
		snapshot.SaveValue(() => Reads, value => Reads = value);
		snapshot.SaveValue(() => Declarations, value => Declarations = value);
		snapshot.SaveValue(() => Bodies, value => Bodies = value);
	}
	
	public bool Contains(AnswerKind kind, object key) => _open.Contains((kind, key));
	
	public void ReportCycle(AnswerKind kind, object key) =>
		Declarations!.ReportCycle(_open[_open.IndexOf((kind, key))..]);
	
	public T? FindInnermost<T>(AnswerKind kind) where T : class =>
		_open.FindLast(entry => entry.Kind == kind && entry.Key is T).Key as T;
	
	public bool ReliesOn(AnswerKind kind, object key)
	{
		var index = _open.IndexOf((kind, key));
		if (index < 0)
			return false;
		
		lowestReliedOn = Math.Min(lowestReliedOn, index);
		return true;
	}
	
	public T Answer<T>(AnswerKind kind, object key, Func<T> find, AnswerScope scope, out bool isFinal)
	{
		var answer = () => Bodies!.Detach(find);
		return Enter(kind, key, Reads is { } reads ? () => reads.Track(kind, key, answer, scope) : answer, out isFinal);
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
		}
	}, out isFinal);
	
	public T Watch<T>(Func<T> find, out bool isFinal)
	{
		var depth = _open.Count;
		var outer = lowestReliedOn;
		lowestReliedOn = int.MaxValue;
		try
		{
			return find();
		}
		finally
		{
			isFinal = lowestReliedOn >= depth;
			lowestReliedOn = isFinal ? outer : Math.Min(outer, lowestReliedOn);
		}
	}
}