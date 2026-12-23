using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<IDeclarationNode, List<(OrderedSet<TraitSymbol>? Traits, TypeSymbol? Target)>>
		_generatedImpls = new(ReferenceEqualityComparer.Instance);
	
	public TemplateExpansion ExpandOwner(IDeclarationNode owner, List<IDeclarationNode> owners)
	{
		Expansion = new();
		TemplateReads.Clear();
		if (_signatures.MemberContexts.TryGetValue(owner, out var context))
			ExpandTemplates(owner, context);
		
		return new(owner, Expansion,
			TemplateReads.ToDictionary(static pair => pair.Key, pair => FindReadOwners(owner, pair.Value, owners)),
			TemplateReads.Values.All(static reads => reads.All(static read => read.Kind != ReadKind.Failure)) &&
			Expansion.Diagnostics.All(static found => found.Severity != DiagnosticSeverity.Error));
	}
	
	private HashSet<IDeclarationNode> FindReadOwners(IDeclarationNode owner, IEnumerable<TemplateRead> reads,
		List<IDeclarationNode> owners)
	{
		var known = new HashSet<IDeclarationNode>(owners, ReferenceEqualityComparer.Instance);
		var found = new HashSet<IDeclarationNode>(ReferenceEqualityComparer.Instance);
		foreach (var read in reads)
		{
			if (read.Kind == ReadKind.Conformance)
				found.UnionWith(owners.Where(other => other != owner && MayGenerateConformance(other, read)));
			else if (read.Declaration is { } declaration && FindOwner(declaration, known) is { } other)
				found.Add(other);
		}
		
		return found;
	}
	
	private IDeclarationNode? FindOwner(IDeclarationNode declaration, HashSet<IDeclarationNode> owners)
	{
		var current = declaration;
		while (!owners.Contains(current))
		{
			if (!Templates.Owners.TryGetValue(current, out var owner))
				return null;
			
			current = owner;
		}
		
		return current;
	}
	
	private bool MayGenerateConformance(IDeclarationNode owner, TemplateRead read)
	{
		if (owner is TraitNode)
			return owner is TraitNode { RequirementTemplates.IsEmpty: false } && owner != read.Declaration;
		
		return GetGeneratedImpls(owner).Any(impl =>
			impl.Traits?.Any(trait => trait.Node == read.Declaration) != false &&
			(impl.Target is null || impl.Target.OriginalDefinition == read.Subject!.OriginalDefinition));
	}
	
	private List<(OrderedSet<TraitSymbol>? Traits, TypeSymbol? Target)> GetGeneratedImpls(IDeclarationNode owner)
	{
		if (_generatedImpls.TryGetValue(owner, out var impls))
			return impls;
		
		_generatedImpls[owner] = impls = [];
		if (_signatures.MemberContexts.TryGetValue(owner, out var context))
			foreach (var template in GetWrittenTemplates(owner))
				AddGeneratedImpls(template, context with { Diagnostics = new(), TrackInstance = null }, [], impls);
		
		return impls;
	}
	
	private void AddGeneratedImpls(TemplateNode template, ResolutionContext context, ImmutableArray<string> bindings,
		List<(OrderedSet<TraitSymbol>? Traits, TypeSymbol? Target)> impls)
	{
		var inner = template.Binding is { } binding ? bindings.Add(binding.Text) : bindings;
		foreach (var member in template.Members)
		{
			if (member is TemplateNode nested)
				AddGeneratedImpls(nested, context, inner, impls);
			
			if (member is not ImplNode impl)
				continue;
			
			var target = IsOutside(impl.Target) ? context.ResolveTypeName(impl.Target) as TypeSymbol : null;
			foreach (var trait in impl.Traits)
				impls.Add((IsOutside(trait) && context.ResolveTraitReference(trait) is TraitType resolved
					? GetImpliedTraits(resolved.Trait)
					: null, target));
		}
		
		if (template.Else is { } elseBranch)
			AddGeneratedImpls(elseBranch, context, bindings, impls);
		
		return;
		
		bool IsOutside(ITypeNode type) => GetFirstName(type) is { } name && !inner.Contains(name.Text);
	}
	
	private OrderedSet<TraitSymbol> GetImpliedTraits(TraitSymbol trait)
	{
		var implied = new OrderedSet<TraitSymbol>();
		var pending = new Stack<TraitSymbol>([trait]);
		while (pending.TryPop(out var current))
		{
			if (!implied.Add(current))
				continue;
			
			foreach (var required in _typePool.GetRequiredTraits(current))
				pending.Push(required.Trait);
		}
		
		return implied;
	}
	
	private static Token? GetFirstName(ITypeNode type) => type switch
	{
		IdentifierTypeNode identifier => identifier.Token,
		QualifiedTypeNode qualified => qualified.Parts[0],
		GenericTypeNode { Qualifiers: [var first, ..] } => first,
		GenericTypeNode generic => generic.Identifier,
		_ => null
	};
}