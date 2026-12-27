using System.Diagnostics.CodeAnalysis;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private sealed record RecordedName(Token Name, Symbol Symbol);
	
	private sealed record TestNameUse(SourceLocation Definition);
	
	private sealed record TypeConstantRequest(FunctionSymbol Owner, TypeConstantUse Use);
	
	private sealed record AtomicRequest(FunctionSymbol Owner, AtomicRequirement Requirement);
	
	[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Local", Justification = "Compared by record equality")]
	private sealed record HeldTest(IResolvedExpressionNode Condition, bool Holds, HeldTest? Outer);
	
	[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Local", Justification = "Compared by record equality")]
	private readonly record struct Circumstances
	(
		IExpressionNode Node,
		Expectation Expectation,
		IExpressionNode? StoreTarget,
		IExpressionNode? PlaceTarget,
		bool IsFallback,
		HeldTest? HeldTests,
		ResolutionContext Context
	);
	
	private sealed class KeptAnswers
	{
		public Dictionary<Circumstances, Answer<IResolvedExpressionNode>> Expressions { get; } = [];
		public Dictionary<(LambdaExpressionNode, FunctionType, ResolutionContext), LambdaFrame> Lambdas { get; } = [];
		public Dictionary<IndexerExpressionNode, Answer<TypeSymbol?>> Types { get; } = [];
		public bool IsEmpty => Expressions.Count == 0 && Lambdas.Count == 0 && Types.Count == 0;
	}
	
	private readonly record struct CaptureUse(LambdaFrame Frame, LocalVariableSymbol Binding, VarExpressionNode Use);
	
	private readonly record struct CaseRow(ArrayExpressionNode Row, bool IsOpen);
	
	private readonly Dictionary<string, OrderedDictionary<SourceLocation, (Token Name, Symbol Symbol)>> _triedNames =
		[];
	
	private Findings? findings;
	private KeptAnswers keptAnswers = new();
	private HeldTest? heldTests;
	private int trialCount;
	
	private Answer<T> Ask<T>(Func<T> resolve)
	{
		trialCount++;
		var answer = Gather(resolve);
		trialCount--;
		return answer;
	}
	
	private Answer<T> Gather<T>(Func<T> resolve)
	{
		var outer = findings;
		var visited = _visited.Count;
		var found = findings = new();
		found.Listen(Diagnostics);
		found.Listen(CurrentResolutionContext.Diagnostics);
		var value = resolve();
		found.Parts = _visited[visited..];
		_visited.RemoveRange(visited, _visited.Count - visited);
		found.StopListening();
		findings = outer;
		return new(value, found);
	}
	
	private T Use<T>(Answer<T> answer)
	{
		_visited.AddRange(answer.Findings.Parts);
		if (!answer.Findings.IsEmpty)
			Note(answer.Findings);
		
		return answer.Value;
	}
	
	private T AskOnce<TKey, T>(Dictionary<TKey, Answer<T>> answers, TKey key, Func<T> resolve) where TKey : notnull
	{
		if (!answers.TryGetValue(key, out var answer))
			answers[key] = answer = Gather(resolve);
		
		return Use(answer);
	}
	
	private void UseNames<T>(Answer<T> answer) =>
		UseOnly(answer, static finding => finding is Symbol or RecordedName or TestNameUse);
	
	private void UseOnly<T>(Answer<T> answer, Func<object, bool> isKept)
	{
		var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
		foreach (var finding in answer.Findings.Find<object>().Where(isKept).Where(seen.Add))
			Note(finding);
	}
	
	private T Separate<T>(List<Diagnostic>? errors, Func<T> resolve)
	{
		var outer = (findings, trialCount, keptAnswers);
		var previous = Diagnostics.Redirect(errors);
		(findings, trialCount, keptAnswers) = (null, 0, new());
		try
		{
			return resolve();
		}
		finally
		{
			(findings, trialCount, keptAnswers) = outer;
			Diagnostics.Redirect(previous);
		}
	}
	
	private IResolvedExpressionNode VisitOnce(IExpressionNode node)
	{
		if (trialCount == 0 && keptAnswers.Expressions.Count == 0 || node is not (CallExpressionNode or
			    AccessExpressionNode or IndexerExpressionNode or ArrayExpressionNode or LambdaExpressionNode or
			    MatchExpressionNode or BinaryOpExpressionNode))
			return VisitAnew();
		
		var circumstances = new Circumstances(node, CurrentExpectation, storeTarget, placeTarget,
			_resolvingFallbacks.Contains(node), heldTests, CurrentResolutionContext);
		
		if (keptAnswers.Expressions.TryGetValue(circumstances, out var kept))
		{
			var value = Use(kept);
			return survey?.GetTracked(value) is { IsEmpty: false } ? survey.Copy(value) : value;
		}
		
		return trialCount == 0 ? VisitAnew() : AskOnce(keptAnswers.Expressions, circumstances, VisitAnew);
		
		IResolvedExpressionNode VisitAnew() => ((IExpressionNodeVisitor<IResolvedExpressionNode>)this).Visit(node);
	}
	
	private void ForgetAnswers()
	{
		if (_expectations.Count == 0 && !keptAnswers.IsEmpty)
			keptAnswers = new();
	}
	
	public IEnumerable<(Token Name, Symbol Symbol)> FindTriedNames(string path) =>
		_triedNames.TryGetValue(path, out var names) ? names.Values : [];
	
	private void Record(Token name, Symbol symbol)
	{
		if (_recordName is null)
			return;
		
		if (findings is not null)
			_triedNames.GetOrAdd(name.SourceLocation.Source.FilePath).TryAdd(name.SourceLocation, (name, symbol));
		
		Note(new RecordedName(name, symbol));
	}
	
	private TypeSymbol? KeepType(IndexerExpressionNode node, Func<TypeSymbol?> resolve) =>
		AskOnce(keptAnswers.Types, node, resolve);
	
	private void Note(object finding)
	{
		if (findings is { } open)
			open.Add(finding);
		else
			Apply(finding);
	}
	
	private void Apply(object finding)
	{
		switch (finding)
		{
			case Findings nested:
				nested.Apply(Apply);
				break;
			
			case FoundDiagnostic(var list, var diagnostic):
				list.Add(diagnostic);
				break;
			
			case LocalVariableSymbol local:
				UsedLocals.Add(local);
				break;
			
			case Symbol declaration:
				MarkDeclarationUsed(declaration);
				break;
			
			case RecordedName(var name, var symbol):
				_recordName!.Invoke(name, symbol);
				break;
			
			case TestNameUse(var definition):
				_signatures.UsedTestNames.Add(definition);
				break;
			
			case FunctionInfo function:
				_importedFunctions.TryAdd(function.Symbol, function);
				break;
			
			case ResolvedFunctionNode lambda:
				_lambdas.Add(lambda);
				_signatures.UseLambda(lambda.FunctionInfo);
				break;
			
			case GenericUse use:
				_genericUses.Add(use);
				break;
			
			case Instantiation instantiation:
				_instantiations.Add(instantiation);
				break;
			
			case TypeConstantRequest(var owner, var use):
				_typePool.AddTypeConstantUse(owner, use);
				break;
			
			case AtomicRequest(var owner, var requirement):
				_typePool.AddAtomicRequirement(owner, requirement);
				break;
			
			case SizeCheck check:
				_typePool.SizeChecks.Add(check);
				break;
			
			case InstanceErrors(var type, var owner, var errors):
				if (_typePool.TakeInstanceErrors(type))
					ReportOwned(owner, errors);
				
				break;
		}
	}
	
	private void ReportOwned(ErrorContainment.Owner owner, IEnumerable<Diagnostic> errors)
	{
		using var frame = Own(owner);
		Diagnostics.AddRange(errors);
	}
}