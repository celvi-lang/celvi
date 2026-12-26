using Celvi.Core.Collections;

namespace Celvi.Core.Binding;

public sealed class Question<TKey, TAnswer> where TKey : notnull
{
	private readonly OpenQuestions _open;
	private readonly AnswerKind _kind;
	private readonly Func<TKey, TAnswer> _find;
	private readonly Func<TKey, TAnswer> _cyclic;
	private readonly bool _reportsCycles;
	private readonly Func<TKey, AnswerScope>? _scope;
	private readonly Dictionary<TKey, TAnswer> _answers = [];
	private int clearCount;
	
	public IReadOnlyCollection<TKey> Keys => _answers.Keys;
	
	public Question(OpenQuestions open, AnswerKind kind, Func<TKey, TAnswer> find, Func<TKey, TAnswer> cyclic,
		bool reportsCycles = false, Func<TKey, AnswerScope>? scope = null)
	{
		(_open, _kind, _find, _cyclic, _reportsCycles, _scope) = (open, kind, find, cyclic, reportsCycles, scope);
		open.Add(Save);
	}
	
	public TAnswer Ask(TKey key)
	{
		if (_answers.TryGetValue(key, out var kept))
		{
			_open.Reads?.Recall(_kind, key);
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
		var answer = _open.Answer(_kind, key, () => _find(key), _scope?.Invoke(key) ?? AnswerScope.Whole,
			out var isFinal);
		
		if ((_reportsCycles || isFinal) && clearsBefore == clearCount)
			_answers[key] = answer;
		
		return answer;
	}
	
	public void Keep(TKey key, TAnswer answer) => _answers[key] = answer;
	
	public void Forget(TKey key) => _answers.Remove(key);
	
	public void Clear()
	{
		_answers.Clear();
		clearCount++;
	}
	
	private void Save(StateSnapshot snapshot)
	{
		snapshot.Save(_answers);
		snapshot.SaveValue(() => clearCount, value => clearCount = value);
	}
}