using System.Collections.Immutable;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed class OpenView(TemplateTable templates)
{
	public List<Conformance> Conformances { get; } = [];
	public List<(ImplSymbol Impl, TypeSymbol Target)> Blocks { get; } = [];
	public List<(TraitSymbol Trait, object Form, TraitType Required)> Requirements { get; } = [];
	public OpenCopy? Copy { get; set; }
	public bool ChangesImpls { get; set; }
	
	public bool Hides(object? declaration) =>
		Copy is { } copy && TemplateTable.Exclude(copy.Choices, templates.GetChoices(declaration));
	
	public IEnumerable<TraitType> GetRequirements(TraitSymbol trait) => Requirements
		.Where(entry => entry.Trait == trait && !Hides(entry.Form))
		.Select(static entry => entry.Required);
	
	private bool IsOwn(ImplSymbol? impl) =>
		Copy is { } copy && TemplateTable.IsWithin(copy.Choices, templates.GetChoices(impl?.Node));
	
	public List<T> Arrange<T>(IEnumerable<T> written, IEnumerable<T> open, Func<T, ImplSymbol?> getImpl,
		Func<T, T, bool> repeats)
	{
		var (own, others) = (new List<T>(), new List<T>());
		foreach (var entry in open.Where(entry => !Hides(getImpl(entry)?.Node)))
			(IsOwn(getImpl(entry)) ? own : others).Add(entry);
		
		own.AddRange(written.Where(entry => !Hides(getImpl(entry)?.Node)));
		foreach (var entry in others)
		{
			if (!own.Any(kept => repeats(kept, entry)))
				own.Add(entry);
		}
		
		return own;
	}
}

public sealed partial class TypePool
{
	private OpenView? openView;
	
	private IReadOnlyList<Conformance> Blankets =>
		WithOpen(_blanketConformances, static conformance => conformance.IsBlanket);
	
	private IReadOnlyList<(ImplSymbol Impl, TypeSymbol Target)> Blocks => FindOpenView() is { } view
		? view.Arrange(_memberBlocks, view.Blocks, static block => block.Impl, static (_, _) => false)
		: _memberBlocks;
	
	public void CheckOpen(OpenView view, OpenCopy? copy, Action check)
	{
		openView = view;
		view.Copy = copy;
		view.ChangesImpls = view.Conformances.Count > 0 || view.Blocks.Count > 0 || view.Requirements.Count > 0 ||
		                    _conformances.Any(conformance => view.Hides(conformance.Impl?.Node)) ||
		                    _memberBlocks.Any(block => view.Hides(block.Impl.Node));
		
		if (view.ChangesImpls)
			ClearConstraints();
		
		Open.Enter(AnswerKind.OpenCopy, view, () =>
		{
			check();
			return view;
		}, out _);
		
		openView = null;
	}
	
	public void AddOpenRequirement(TraitSymbol trait, object form, TraitType required)
	{
		ClearConstraints();
		openView!.Requirements.Add((trait, form, required));
		openView.ChangesImpls = true;
	}
	
	private OpenView? FindOpenView()
	{
		if (openView is not { ChangesImpls: true } view)
			return null;
		
		Open.SeeUnfinished((AnswerKind.OpenCopy, view));
		return view;
	}
	
	private IReadOnlyList<Conformance> WithOpen(IReadOnlyList<Conformance> written,
		Func<Conformance, bool> isRelevant) => FindOpenView() is { } view
		? view.Arrange(written, view.Conformances.Where(isRelevant), static conformance => conformance.Impl,
			MayRepeat)
		: written;
	
	private static bool MayRepeat(Conformance conformance, Conformance other) =>
		conformance.Trait == other.Trait && conformance.Target == other.Target &&
		conformance.Arguments.SequenceEqual(other.Arguments) &&
		GetTargetArguments(conformance).Zip(GetTargetArguments(other)).All(static pair =>
			pair.First == pair.Second || pair.First is TypeParameterSymbol || pair.Second is TypeParameterSymbol);
	
	private static ImmutableArray<TypeSymbol> GetTargetArguments(Conformance conformance) =>
		conformance.Impl?.TargetArguments ?? [];
}