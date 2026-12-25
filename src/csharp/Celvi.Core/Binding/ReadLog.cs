using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public enum ReadKind
{
	Members,
	Layout,
	Conformance,
	Failure
}

public readonly record struct TemplateRead(ReadKind Kind, IDeclarationNode? Declaration, TypeSymbol? Subject);

public enum AnswerKind
{
	Size,
	Facts,
	Completion,
	Signature,
	Constant,
	Global,
	DefaultArgument,
	ConstantBody,
	ConstantSteps,
	FoldedFunction,
	Attributes,
	Template
}

public enum AnswerScope
{
	Whole,
	Constant,
	Completion
}

public sealed class ReadLog
{
	private readonly Dictionary<object, Answer> _answers = [];
	private readonly Stack<Answer> _open = [];
	
	public void Add(ReadKind kind, IDeclarationNode? declaration = null, TypeSymbol? subject = null)
	{
		if (_open.TryPeek(out var open) && open.Scope != AnswerScope.Completion)
			open.Reads.Add(new(kind, declaration, subject));
	}
	
	public void Recall(object key)
	{
		if (_answers.TryGetValue(key, out var answer))
			Link(answer);
	}
	
	public T Track<T>(object key, Func<T> find, AnswerScope scope = AnswerScope.Whole)
	{
		if (!_answers.TryGetValue(key, out var answer))
			_answers[key] = answer = new(scope);
		
		Link(answer);
		_open.Push(answer);
		try
		{
			return find();
		}
		finally
		{
			_open.Pop();
		}
	}
	
	public void Ignore(Action act)
	{
		_open.Push(new(AnswerScope.Completion));
		act();
		_open.Pop();
	}
	
	public HashSet<TemplateRead> Gather(Action act)
	{
		var root = new Answer(AnswerScope.Whole);
		_open.Push(root);
		try
		{
			act();
		}
		finally
		{
			_open.Pop();
		}
		
		var reads = new HashSet<TemplateRead>();
		var seen = new HashSet<Answer> { root };
		var pending = new Stack<Answer>([root]);
		while (pending.TryPop(out var answer))
		{
			reads.UnionWith(answer.Reads);
			foreach (var link in answer.Links.Where(seen.Add))
				pending.Push(link);
		}
		
		return reads;
	}
	
	private void Link(Answer answer)
	{
		if (_open.TryPeek(out var open) &&
		    (open.Scope != AnswerScope.Completion || answer.Scope == AnswerScope.Constant))
			open.Links.Add(answer);
	}
	
	private sealed class Answer(AnswerScope scope)
	{
		public AnswerScope Scope { get; } = scope;
		public HashSet<TemplateRead> Reads { get; } = [];
		public HashSet<Answer> Links { get; } = [];
	}
}