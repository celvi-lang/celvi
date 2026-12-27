using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly record struct EarlyLook
	(
		IDeclarationNode Owner,
		string? Name = null,
		TypeSymbol? Type = null,
		TraitSymbol? Trait = null,
		Func<ImplSymbol, bool>? IsRelevant = null,
		MethodQuery? Member = null
	);
	
	private readonly record struct GeneratedImpl(OrderedSet<TraitSymbol>? Traits, TypeSymbol? Target, bool IsBlock);
	
	private readonly List<IDeclarationNode> _owners = [];
	private readonly HashSet<IDeclarationNode> _waiting = [];
	private readonly List<TemplateNode> _watchedLoops = [];
	private readonly Dictionary<IDeclarationNode, IDeclarationNode> _containers = [];
	private readonly Dictionary<IDeclarationNode, List<Diagnostic>> _ownerErrors = [];
	private readonly List<Action> _reports = [];
	private readonly Dictionary<IDeclarationNode, (AnswerKind Kind, object Key)> _blockers = [];
	private readonly Dictionary<IDeclarationNode, (AnswerKind Kind, object Key)> _assumptions = [];
	
	private readonly OrderedDictionary<(AnswerKind, object), OrderedSet<(EarlyLook Look, TemplateNode? Loop)>>
		_earlyLooks = [];
	
	private readonly Dictionary<IDeclarationNode, List<GeneratedImpl>> _generatedImpls = [];
	private string? searchedName;
	private bool isListingImpls;
	private bool isImplUnknown;
	private bool isCheckingAssumption;
	
	public bool IsGenerating => _waiting.Count > 0;
	
	public bool IsWaiting(IDeclarationNode owner) => _waiting.Contains(owner);
	
	public void Await(IDeclarationNode container, IEnumerable<IDeclarationNode> declarations)
	{
		foreach (var declaration in declarations.Where(HasTemplates))
		{
			_owners.Add(declaration);
			_waiting.Add(declaration);
			if (declaration is TemplateNode loop)
			{
				_watchedLoops.Add(loop);
				_containers[loop] = container;
			}
			else
				_symbolTable.DeclarationSymbols[declaration].Finish = () => Require(declaration);
		}
	}
	
	private IDeclarationNode GetContainer(IDeclarationNode owner) => _containers.GetValueOrDefault(owner) ?? owner;
	
	public void Generate()
	{
		for (var i = 0; i < _owners.Count; i++)
			Require(_owners[i]);
		
		var errors = _owners.SelectMany(owner => _ownerErrors[owner]).ToList();
		Templates.Diagnostics.AddRange(errors);
		if (errors.Count == 0)
			_reports.ForEach(static report => report());
		
		_owners.Clear();
		_reports.Clear();
	}
	
	private void Require(IDeclarationNode owner)
	{
		if (searchedName is { } name)
		{
			if (MayDeclare(owner, name))
				LookInto(new(owner, name));
			
			return;
		}
		
		if (!_waiting.Contains(owner))
			return;
		
		if (FindUnfinished(owner) is not { } entry)
			Finish(owner);
		else if (!IsLookingDirectly(owner))
			DependOn(entry);
	}
	
	private void Finish(IDeclarationNode owner) => Detach(() => Containment!.Separate(() =>
	{
		_signatures.FinishSteps();
		if (_waiting.Contains(owner))
			Generate(owner);
		
		return owner;
	}));
	
	public T Search<T>(string name, Func<T> find)
	{
		var outer = searchedName;
		searchedName = name;
		try
		{
			return find();
		}
		finally
		{
			searchedName = outer;
		}
	}
	
	private (AnswerKind Kind, object Key)? FindUnfinished(IDeclarationNode owner)
	{
		foreach (var kind in (ReadOnlySpan<AnswerKind>)[AnswerKind.Generated, AnswerKind.Header])
		{
			if (_typePool.Open.Contains(kind, owner))
				return (kind, owner);
		}
		
		return _blockers.TryGetValue(owner, out var blocker) && _typePool.Open.Contains(blocker.Kind, blocker.Key)
			? blocker
			: null;
	}
	
	private bool IsLookingDirectly(IDeclarationNode owner) => FindUnfinished(owner) is { } entry &&
	                                                          entry.Key == owner && _typePool.Open.GetAbove(entry)
		                                                          .All(static above =>
			                                                          above.Kind == AnswerKind.Template);
	
	private void DependOn((AnswerKind Kind, object Key) unfinished)
	{
		_typePool.Open.SeeUnfinished(unfinished);
		_typePool.Open.ReliesOn(unfinished.Kind, unfinished.Key);
	}
	
	private void Generate(IDeclarationNode owner)
	{
		var outer = Expansion;
		var expansion = Expansion = new();
		var (_, reports) = _typePool.Open.Hold(() => _typePool.Open.Enter(AnswerKind.Generated, owner, () =>
		{
			ExpandTemplates(owner, GetContainer(owner));
			return owner;
		}, out _));
		
		Expansion = outer;
		if (_typePool.Open.FindBlocker() is { } blocker)
		{
			_blockers[owner] = blocker;
			SettleAssumptions(owner, blocker);
			SetAside(owner);
			return;
		}
		
		var assumed = _typePool.Open.FindSeen();
		Keep(expansion);
		_ownerErrors[owner] = expansion.Diagnostics;
		_reports.AddRange(reports);
		_blockers.Remove(owner);
		_waiting.Remove(owner);
		if (!owner.OwnedDeclarations.All(static declaration => declaration is ImplNode or TemplateNode))
			_generatedImpls.Clear();
		
		if (GetContainer(owner) is FileNode file)
			file.Declarations = default;
		
		if (assumed is { } unfinished)
			_assumptions[owner] = unfinished;
		else
			StopWatching(owner);
		
		SettleAssumptions(owner, assumed);
		_signatures.DeclareGenerated(owner, GetContainer(owner));
		CheckEarlyLooks(owner);
	}
	
	private void Keep(TemplateTable expansion)
	{
		Templates.Merge(expansion);
		foreach (var (file, branch) in expansion.UnusedBranches)
			file.UnusedBranches.Add(branch);
	}
	
	private void SettleAssumptions(IDeclarationNode owner, (AnswerKind Kind, object Key)? outer)
	{
		foreach (var dependent in _assumptions.Where(pair => pair.Value == (AnswerKind.Generated, owner))
			         .Select(static pair => pair.Key).ToList())
		{
			if (outer is { } unfinished)
				_assumptions[dependent] = unfinished;
			else
			{
				_assumptions.Remove(dependent);
				StopWatching(dependent);
			}
		}
	}
	
	private void StopWatching(IDeclarationNode owner)
	{
		if (owner is TemplateNode loop)
			_watchedLoops.Remove(loop);
		else
			_symbolTable.DeclarationSymbols[owner].Finish = null;
	}
	
	private void SetAside(IDeclarationNode owner)
	{
		ResetTemplates(owner);
		_earlyLooks.Remove((AnswerKind.Generated, owner));
		foreach (var template in GetWrittenTemplates(Templates.Identities.GetValueOrDefault(owner, owner))
			         .SelectMany(ListNested))
		{
			_headerErrors.RemoveAll(entry => entry.Template == template && (entry.Owner ?? owner) == owner);
			foreach (var key in (ReadOnlySpan<IDeclarationNode?>)[owner, null])
			{
				_templateLoops.Remove((template, key));
				if (template.Condition is { } condition)
					_templateConditions.Remove((condition, key));
			}
		}
	}
	
	private static IEnumerable<TemplateNode> ListNested(TemplateNode template) =>
		template.Members.OfType<TemplateNode>().Concat(template.Else is { } otherwise ? [otherwise] : [])
			.SelectMany(ListNested).Prepend(template);
	
	private void CheckEarlyLooks(IDeclarationNode owner)
	{
		foreach (var loops in _earlyLooks.Values.SelectMany(static looks => looks)
			         .Where(entry => entry.Look.Owner == owner)
			         .ToLookup(static entry => entry.Look, static entry => entry.Loop))
		{
			if (FindGenerated(loops.Key) is { } found)
				_ownerErrors[owner].AddRange(loops.Select(loop => CreateCycleError(loop, found)));
		}
	}
	
	private Diagnostic CreateCycleError(TemplateNode? loop, IDeclarationNode found) => new(DiagnosticSeverity.Error,
		(loop ?? Templates.Choices[found][0].Template).Keyword.SourceLocation, DependsOnThemselves);
	
	private IDeclarationNode? FindGenerated(EarlyLook look)
	{
		var added = look.Owner.OwnedDeclarations.Where(Templates.Owners.ContainsKey).ToHashSet();
		if (look.Name is { } name)
			return added.FirstOrDefault(node => GetDeclaredName(node)?.Text == name);
		
		var type = look.Type!;
		if (look.IsRelevant is { } isRelevant)
			return _typePool.GetMemberBlocks(type.OriginalDefinition)
				.FirstOrDefault(impl => added.Contains(impl.Node) && isRelevant(impl))?.Node;
		
		if (look.Member is { } member)
			return _typePool.FindConformances(type).Where(conformance => Provides(conformance, type, member))
				.Select(static conformance => conformance.Impl)
				.Concat(_typePool.FindMemberBlocks(type).Where(block => Declares(block, type, member)))
				.FirstOrDefault(impl => impl is not null && added.Contains(impl.Node))?.Node;
		
		return _typePool.FindConformances(type, look.Trait!).Select(static conformance => conformance.Impl)
			.FirstOrDefault(impl => impl is not null && added.Contains(impl.Node))?.Node;
	}
	
	private bool Provides(Conformance conformance, TypeSymbol type, MethodQuery query)
	{
		var trait = _typePool.GetConformanceTrait(conformance, type);
		return conformance.Impl is { } impl && Declares(impl, type, query) || Declares(
			trait.Trait.Functions, trait.Trait.Properties, trait.Trait.Constants, _typePool.ExpandTrait(trait), query);
	}
	
	private bool Declares(ImplSymbol impl, TypeSymbol type, MethodQuery query) =>
		Declares(impl.Functions, impl.Properties, impl.Constants, _typePool.ExpandImpl(impl, type), query);
	
	private static bool Declares(IEnumerable<MethodSymbol> functions, IEnumerable<PropertySymbol> properties,
		IEnumerable<GlobalSymbol> constants, MemberCopies copies, MethodQuery query) =>
		functions.Concat(copies.Functions).Any(query.Finds) || query.Name is { } name &&
		(properties.Concat(copies.Properties).Any(property => property.Name == name) ||
		 constants.Concat(copies.Constants).Any(constant => constant.Name == name));
	
	private void LookInto(EarlyLook look)
	{
		var open = _typePool.Open;
		if (_waiting.Contains(look.Owner) && FindUnfinished(look.Owner) is null)
			open.Look(() => Finish(look.Owner));
		
		if (FindUnfinished(look.Owner) is not { } unfinished)
		{
			CheckAssumption(look);
			return;
		}
		
		open.SeeUnfinished(unfinished);
		if (!IsLookingDirectly(look.Owner))
			Note(look, unfinished);
	}
	
	private void CheckAssumption(EarlyLook look)
	{
		var open = _typePool.Open;
		if (isCheckingAssumption || !_assumptions.TryGetValue(look.Owner, out var assumed) ||
		    !open.Contains(assumed.Kind, assumed.Key))
			return;
		
		isCheckingAssumption = true;
		if (FindGenerated(look) is { } found)
			Expansion.Diagnostics.AddRange(_earlyLooks.GetValueOrDefault((AnswerKind.Generated, look.Owner), [])
				.Where(entry => entry.Look.Owner == assumed.Key).Select(static entry => entry.Loop)
				.Append(open.FindInnermost<TemplateNode>(AnswerKind.Template))
				.Select(loop => CreateCycleError(loop, found)));
		
		isCheckingAssumption = false;
	}
	
	private void Note(EarlyLook look, (AnswerKind Kind, object Key) unfinished)
	{
		var run = unfinished;
		var isInLoop = false;
		foreach (var entry in _typePool.Open.GetAbove(unfinished))
		{
			if (entry.Kind is AnswerKind.Generated or AnswerKind.Header)
				run = entry;
			else if (entry.Key is TemplateNode loop)
				isInLoop |= Add(loop);
		}
		
		if (!isInLoop)
			Add(null);
		
		return;
		
		bool Add(TemplateNode? loop)
		{
			_earlyLooks.GetOrAdd(run).Add((look, loop));
			return true;
		}
	}
	
	public void RequireName(string name, IEnumerable<FileSymbol> files)
	{
		if (_watchedLoops.Count == 0)
			return;
		
		var searched = files.Select(static file => file.Syntax).ToHashSet<IDeclarationNode>();
		foreach (var loop in _watchedLoops.Where(loop => searched.Contains(_containers[loop]) && MayDeclare(loop, name))
			         .ToList())
		{
			if (isListingImpls)
				isImplUnknown = true;
			else
				LookInto(new(loop, name));
		}
	}
	
	private static bool MayDeclare(IDeclarationNode owner, string name) =>
		GetWrittenTemplates(owner).Any(template => MayDeclare(template, name));
	
	private static bool MayDeclare(TemplateNode template, string name) =>
		template.Members.Concat<object>(template.Cases).Any(member => member is TemplateNode nested
			? MayDeclare(nested, name)
			: GetDeclaredName(member) is { } declared && MayBecome(declared, name)) ||
		template.Else is { } otherwise && MayDeclare(otherwise, name);
	
	private static bool MayBecome(Token written, string name)
	{
		var text = written.SourceLocation.GetText().ToString().Trim('"');
		var start = text.IndexOf('{');
		if (start < 0)
			return text == name;
		
		var end = text.LastIndexOf('}') + 1;
		return name.Length >= start + text.Length - end &&
		       name.StartsWith(text[..start], StringComparison.Ordinal) &&
		       name.EndsWith(text[end..], StringComparison.Ordinal);
	}
	
	public void RequireModule(IEnumerable<FileSymbol> files, FieldView view)
	{
		foreach (var loop in files.Select(static file => file.Syntax).Where(file => !view.Owners.Contains(file))
			         .SelectMany(GetWrittenTemplates))
			Require(loop);
	}
	
	private void RequireHeaders(Func<(AnswerKind Kind, object Key), bool> isRelevant)
	{
		foreach (var header in _typePool.Open.FindOuterHeaders().Where(isRelevant))
			DependOn(header);
	}
	
	public void RequireConstraints(TypeParameterSymbol parameter) =>
		RequireHeaders(header => _signatures.DeclaresParameter(header, parameter));
	
	public void RequireRequirements(TraitSymbol trait)
	{
		if (!isListingImpls)
			RequireHeaders(header => header == (AnswerKind.Header, trait.Node));
		
		if (trait.Node.RequirementTemplates.IsEmpty || !_waiting.Contains(trait.Node))
			return;
		
		if (isListingImpls)
			isImplUnknown = true;
		else if (FindUnfinished(trait.Node) is { } unfinished)
			DependOn(unfinished);
		else
			Finish(trait.Node);
	}
	
	public void RequireImplementations(TypeSymbol type, TraitSymbol trait) =>
		LookForImpls(type, impl => !impl.IsBlock && impl.Traits?.Contains(trait) != false,
			new() { Type = type, Trait = trait });
	
	private void RequireMember(TypeSymbol type, MethodQuery query)
	{
		if (IsGenerating)
			LookForImpls(type, static _ => true, new() { Type = type, Member = query });
	}
	
	public void RequireBlocks(TypeSymbol type, Func<ImplSymbol, bool> isRelevant) =>
		LookForImpls(type, static impl => impl.IsBlock, new() { Type = type, IsRelevant = isRelevant });
	
	private void LookForImpls(TypeSymbol type, Func<GeneratedImpl, bool> matches, EarlyLook look)
	{
		RequireHeaders(header => header is (AnswerKind.Header, ImplNode impl) && MayProvide(impl));
		foreach (var loop in _watchedLoops.Where(MayProvide).ToList())
			LookInto(look with { Owner = loop });
		
		return;
		
		bool MayProvide(IDeclarationNode owner) => ListImpls(owner).Any(impl => matches(impl) &&
			(impl.Target is null || impl.Target.OriginalDefinition == type.OriginalDefinition));
	}
	
	private List<GeneratedImpl> ListImpls(IDeclarationNode owner)
	{
		if (_generatedImpls.TryGetValue(owner, out var impls))
			return impls;
		
		_generatedImpls[owner] = impls = [];
		var outer = isListingImpls;
		isListingImpls = true;
		if (owner is ImplNode impl)
			ListImpl(impl, _signatures.MemberContexts[owner], [], impls);
		else if (owner is TemplateNode loop)
			ListImpls(loop, _signatures.MemberContexts[_containers[loop]], [], impls);
		
		isListingImpls = outer;
		return impls;
	}
	
	private void ListImpls(TemplateNode template, ResolutionContext context, ImmutableArray<string> bindings,
		List<GeneratedImpl> impls)
	{
		var inner = template.Binding is { } binding ? bindings.Add(binding.Text) : bindings;
		foreach (var member in template.Members)
		{
			if (member is TemplateNode nested)
				ListImpls(nested, context, inner, impls);
			else if (member is ImplNode impl)
				ListImpl(impl, context, inner, impls);
		}
		
		if (template.Else is { } elseBranch)
			ListImpls(elseBranch, context, bindings, impls);
	}
	
	private void ListImpl(ImplNode impl, ResolutionContext context, ImmutableArray<string> bindings,
		List<GeneratedImpl> impls)
	{
		TypeSymbol? target = null;
		if (GetPlainName(impl.Target) is { } name && !bindings.Contains(name) &&
		    impl.TypeParameters.All(parameter => parameter.Identifier.Text != name))
		{
			target = context.ResolveAll(name) as TypeSymbol;
			if (target is null)
				return;
		}
		
		if (impl.Traits.IsEmpty)
			impls.Add(new([], target, true));
		
		impls.AddRange(impl.Traits.Select(trait =>
			new GeneratedImpl(Find(trait) is TraitSymbol found ? FindImpliedTraits(found) : null, target, false)));
		
		return;
		
		Symbol? Find(ITypeNode type)
		{
			isImplUnknown = false;
			var symbol = GetPlainName(type) is { } trait && !bindings.Contains(trait)
				? context.ResolveAll(trait)
				: null;
			
			return isImplUnknown ? null : symbol;
		}
	}
	
	private OrderedSet<TraitSymbol>? FindImpliedTraits(TraitSymbol trait)
	{
		var implied = new OrderedSet<TraitSymbol>();
		var pending = new Stack<TraitSymbol>([trait]);
		isImplUnknown = false;
		while (pending.TryPop(out var current))
		{
			if (!implied.Add(current))
				continue;
			
			foreach (var required in _typePool.GetRequiredTraits(current))
				pending.Push(required.Trait);
		}
		
		return isImplUnknown ? null : implied;
	}
	
	private static string? GetPlainName(ITypeNode type) => type switch
	{
		IdentifierTypeNode identifier => identifier.Token.Text,
		GenericTypeNode { Qualifiers.IsEmpty: true } generic => generic.Identifier.Text,
		_ => null
	};
	
	public void Report(IReadOnlyCollection<Diagnostic> errors) => Detach(() =>
	{
		Diagnostics.AddRange(errors);
		return errors;
	});
}