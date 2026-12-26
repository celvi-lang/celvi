using System.Collections.Immutable;
using Celvi.Core.Collections;

namespace Celvi.Core.Binding;

public sealed class Question<TKey, TAnswer> where TKey : notnull
{
	private readonly OpenQuestions _open;
	private readonly AnswerKind _kind;
	private readonly Func<TKey, TAnswer> _find;
	private readonly Func<TKey, TAnswer> _cyclic;
	private readonly bool _reportsCycles;
	private readonly Dictionary<TKey, TAnswer> _answers = [];
	private readonly Dictionary<TKey, ImmutableSortedSet<int>> _unfinished = [];
	private int clearCount;
	
	public IReadOnlyCollection<TKey> Keys => _answers.Keys;
	
	public Question(OpenQuestions open, AnswerKind kind, Func<TKey, TAnswer> find, Func<TKey, TAnswer> cyclic,
		bool reportsCycles = false)
	{
		(_open, _kind, _find, _cyclic, _reportsCycles) = (open, kind, find, cyclic, reportsCycles);
		open.Add(Save);
	}
	
	public TAnswer Ask(TKey key)
	{
		if (_answers.TryGetValue(key, out var kept))
		{
			if (_unfinished.TryGetValue(key, out var seen))
				_open.SeeUnfinished(seen);
			
			return kept;
		}
		
		if (_open.ReliesOn(_kind, key))
		{
			if (_reportsCycles)
				_open.ReportCycle(_kind, key);
			
			return _cyclic(key);
		}
		
		return Find(key);
	}
	
	private TAnswer Find(TKey key)
	{
		var clearsBefore = clearCount;
		var answer = _open.Answer(_kind, key, () => _find(key), out var isFinal);
		if (!_reportsCycles && !isFinal || clearsBefore != clearCount)
			return answer;
		
		Keep(key, answer);
		if (_open.SawUnfinished)
			_unfinished[key] = _open.KeepForRun(() => EndRun(key));
		
		return answer;
	}
	
	private void EndRun(TKey key)
	{
		if (_unfinished.ContainsKey(key))
			Forget(key);
	}
	
	public void Keep(TKey key, TAnswer answer)
	{
		_answers[key] = answer;
		_unfinished.Remove(key);
	}
	
	public void Forget(TKey key)
	{
		_answers.Remove(key);
		_unfinished.Remove(key);
	}
	
	public void Clear()
	{
		_answers.Clear();
		_unfinished.Clear();
		clearCount++;
	}
	
	private void Save(StateSnapshot snapshot)
	{
		snapshot.Save(_answers);
		snapshot.Save(_unfinished);
		snapshot.SaveValue(() => clearCount, value => clearCount = value);
	}
}