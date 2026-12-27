using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<object, TemplateScope> _templateScopes = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<(TemplateNode, IDeclarationNode?), MetadataLoop?> _templateLoops = [];
	private readonly Dictionary<MetadataLoop, Symbol> _templateNames = [];
	
	private IDeclarationNode? expandingOwner;
	
	public const string DependsOnThemselves = "Generated declarations depend on themselves";
	
	public TemplateTable Templates { get; init; } = new();
	private TemplateTable Expansion { get; set; } = new();
	
	public ResolutionContext WithTemplate(ResolutionContext context, object member)
	{
		if (!Templates.Choices.TryGetValue(member, out var choices))
			return context;
		
		if (!_templateScopes.TryGetValue(member, out var scope))
			_templateScopes[member] = scope = new(() => BindChoices(context, choices, Templates.Owners[member]));
		
		return context with { Template = scope };
	}
	
	private TemplateBinding BindChoices(ResolutionContext context, ImmutableArray<TemplateChoice> choices,
		IDeclarationNode owner)
	{
		return InOwner(owner, () => BindChoices(context, choices));
	}
	
	private T InOwner<T>(IDeclarationNode owner, Func<T> run)
	{
		var outer = expandingOwner;
		expandingOwner = owner;
		try
		{
			return run();
		}
		finally
		{
			expandingOwner = outer;
		}
	}
	
	private TemplateBinding BindChoices(ResolutionContext context, ImmutableArray<TemplateChoice> choices)
	{
		var binding = new TemplateBinding(_typePool);
		for (var i = 0; i < choices.Length; i++)
			binding = WithLocals(BindChoice(context, choices[i], binding), choices[..(i + 1)]);
		
		return binding;
	}
	
	private TemplateBinding WithLocals(TemplateBinding binding, ImmutableArray<TemplateChoice> choices)
	{
		List<LocalName> locals =
		[
			..Templates.Locals.Where(local => local.Choices.SequenceEqual(choices))
				.Select(local => FindLocalName(local.Declaration, local.Name)).OfType<LocalName>()
		];
		
		return locals.Count == 0 ? binding : binding.With(locals);
	}
	
	private TemplateBinding BindChoice(ResolutionContext context, TemplateChoice choice, TemplateBinding binding)
	{
		var (template, key, _) = choice;
		if (template.Binding is not { } name)
			return BindCondition(GetTemplateCondition(template, context, binding), binding, !template.IsElse);
		
		var loop = GetTemplateLoop(template, context, binding);
		if (loop is null)
			return BindInvalid(template, name, binding);
		
		if (key is null)
		{
			_formLoops.Add(loop);
			return binding.With(name.Text, GetTemplateName(loop, name), GetTemplateIndex(loop, template, context),
				loop);
		}
		
		if (FindTemplateItems(loop, binding).FirstOrDefault(found => Equals(GetItemKey(found), key)) is not { } item)
			throw new InvalidOperationException(
				$"No item of '{template.Source!.SourceLocation.GetText()}' matches its copy");
		
		return binding.With(name.Text, GetTemplateName(loop, name), loop, item,
			GetTemplateIndex(loop, template, context));
	}
	
	private static TemplateBinding BindInvalid(TemplateNode template, Token name, TemplateBinding binding)
	{
		binding = binding.With(name.Text, new LocalVariableSymbol(name, NativeSymbols.Invalid, false));
		return template.Index is { } index
			? binding.With(index.Name.Text, new LocalVariableSymbol(index.Name, NativeSymbols.Invalid, false))
			: binding;
	}
	
	private object GetItemKey(MetadataItem item)
	{
		var key = item.Declaration ?? item.Field?.Node ?? (object?)item.Case?.Node ?? GetDeclaration(item.Type);
		if (key is null)
			return item.Index;
		
		if (Templates.Origins.TryGetValue(key, out var origin))
			key = origin;
		
		var copy = item.Copy ?? item.Field?.Copy ?? item.Case?.Copy;
		return copy?.InstanceItems.Select(GetItemKey).ToImmutableArray() is { IsEmpty: false } items
			? new InstanceCopyKey(key, items)
			: key;
	}
	
	private static IDeclarationNode? GetDeclaration(TypeSymbol? type) => type switch
	{
		RecordSymbol { TypeArguments.IsEmpty: true } record => record.Node,
		EnumSymbol { TypeArguments.IsEmpty: true } enumType => enumType.Node,
		_ => null
	};
	
	public static bool HasTemplates(IDeclarationNode owner) => GetWrittenTemplates(owner).Any();
	
	private static void ResetTemplates(IDeclarationNode owner)
	{
		switch (owner)
		{
			case FileNode file:
				foreach (var loop in GetWrittenTemplates(file))
					ResetTemplates(loop);
				
				file.Declarations = default;
				break;
			
			case TemplateNode template:
				template.Copies = [];
				break;
			
			case RecordNode record:
				record.Members = [..record.WrittenMembers.Where(static member => member is not TemplateNode)];
				record.Forms = [];
				break;
			
			case EnumNode enumNode:
				enumNode.Members = [..enumNode.WrittenMembers.Where(static member => member is not TemplateNode)];
				enumNode.Cases = enumNode.WrittenCases;
				enumNode.CaseForms = [];
				break;
			
			case TraitNode trait:
				trait.Members = [..trait.WrittenMembers.Where(static member => member is not TemplateNode)];
				trait.Forms = [];
				trait.RequirementForms = [];
				trait.Requirements.Traits = trait.Requirements.WrittenTraits;
				break;
			
			case ImplNode impl:
				impl.Members = [..impl.WrittenMembers.Where(static member => member is not TemplateNode)];
				impl.Forms = [];
				break;
		}
	}
	
	private void ExpandTemplates(IDeclarationNode owner, IDeclarationNode container) =>
		Separate(Expansion.Diagnostics, () => InOwner(container, () =>
		{
			var context = WithTemplate(_signatures.MemberContexts[container] with { Diagnostics = Diagnostics }, owner);
			ExpandMembers(owner, Templates.Identities.GetValueOrDefault(owner, owner), context,
				context.Template?.Binding ?? new TemplateBinding(_typePool),
				Templates.Choices.GetValueOrDefault(owner, []));
			
			return true;
		}));
	
	private void ExpandMembers(IDeclarationNode owner, IDeclarationNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer)
	{
		var written = GetWritten(identity);
		switch (owner)
		{
			case TemplateNode template:
				var copies = CreateOutput(expandingOwner!, template);
				ExpandTemplate(template, (TemplateNode)identity, context, names, outer, copies);
				template.Copies = [..copies.Members];
				break;
			
			case RecordNode record:
				var recordOutput = new TemplateOutput([], [], null, false);
				record.Members = ExpandList(record.WrittenMembers, written, context, names, outer, recordOutput);
				record.Forms = [..recordOutput.Forms];
				record.FormSlots = recordOutput.FormSlots;
				break;
			
			case EnumNode enumNode:
				var output = new TemplateOutput([], [..enumNode.WrittenCases], enumNode.MatchedType, true);
				enumNode.Members = ExpandList(enumNode.WrittenMembers, written, context, names, outer, output);
				enumNode.Cases = [..output.Cases];
				enumNode.CaseForms = [..output.CaseForms];
				output.Forms.ForEach(form => RejectForm(form.SourceLocation));
				break;
			
			case TraitNode trait:
				var traitOutput = new TemplateOutput([], [], null, false);
				trait.Members = ExpandList(trait.WrittenMembers, written, context, names, outer, traitOutput);
				trait.Forms = [..traitOutput.Forms.Where(static form => form is not ConstructorNode)];
				foreach (var constructor in traitOutput.Forms.OfType<ConstructorNode>())
					RejectForm(constructor.SourceLocation);
				
				var requirements = new TemplateOutput([], [], null, false) { InRequirements = true };
				var identities = ((TraitNode)identity).RequirementTemplates;
				for (var k = 0; k < trait.RequirementTemplates.Length; k++)
					ExpandTemplate(trait.RequirementTemplates[k], identities[k], context, names, outer, requirements);
				
				trait.Requirements.Traits = [..trait.Requirements.WrittenTraits, ..requirements.Traits];
				trait.RequirementForms = [..requirements.RequirementForms];
				break;
			
			case ImplNode impl:
				var implContext = context.ContainingType is null
					? context with { ContainingType = context.ResolveType(impl.Target) }
					: context;
				
				var implOutput = new TemplateOutput([], [], null, false);
				impl.Members = ExpandList(impl.WrittenMembers, written, implContext, names, outer, implOutput);
				impl.Forms = [..implOutput.Forms];
				break;
		}
	}
	
	private static TemplateOutput CreateOutput(IDeclarationNode owner, TemplateNode template) =>
		new([], [], (owner as EnumNode)?.MatchedType, owner is EnumNode)
		{
			InRequirements = template.IsRequirement,
			AtTopLevel = owner is FileNode
		};
	
	private void RejectForm(SourceLocation location) => Diagnostics.Add(new(DiagnosticSeverity.Error, location,
		"Cannot generate this declaration from type parameters"));
	
	public static ImmutableArray<IDeclarationNode> GetWritten(IDeclarationNode owner) => owner switch
	{
		FileNode file => file.WrittenDeclarations,
		RecordNode record => record.WrittenMembers,
		EnumNode enumNode => enumNode.WrittenMembers,
		TraitNode trait => trait.WrittenMembers,
		ImplNode impl => impl.WrittenMembers,
		_ => []
	};
	
	private ImmutableArray<IDeclarationNode> ExpandList(ImmutableArray<IDeclarationNode> written,
		ImmutableArray<IDeclarationNode> identities, ResolutionContext context, TemplateBinding names,
		ImmutableArray<TemplateChoice> outer, TemplateOutput output)
	{
		for (var k = 0; k < written.Length; k++)
		{
			if (written[k] is TemplateNode template)
				ExpandTemplate(template, (TemplateNode)identities[k], context, names, outer, output);
			else
				output.Members.Add(written[k]);
		}
		
		return [..output.Members];
	}
	
	public static IEnumerable<TemplateNode> GetWrittenTemplates(IDeclarationNode owner) => owner switch
	{
		TemplateNode template => [template],
		TraitNode trait => [..trait.WrittenMembers.OfType<TemplateNode>(), ..trait.RequirementTemplates],
		_ => GetWritten(owner).OfType<TemplateNode>()
	};
	
	private sealed record TemplateOutput
	(
		List<IDeclarationNode> Members,
		List<EnumCaseNode> Cases,
		ITypeNode? MatchedType,
		bool InEnum
	)
	{
		public bool InRequirements { get; init; }
		public bool AtTopLevel { get; init; }
		public List<ITypeNode> Traits { get; } = [];
		public List<IDeclarationNode> Forms { get; } = [];
		public Dictionary<IDeclarationNode, int> FormSlots { get; } = new(ReferenceEqualityComparer.Instance);
		public List<EnumCaseNode> CaseForms { get; } = [];
		public List<ITypeNode> RequirementForms { get; } = [];
	}
	
	private void ExpandTemplate(TemplateNode template, TemplateNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer, TemplateOutput output)
	{
		var loop = identity.IsLoop ? GetTemplateLoop(identity, context, names) : null;
		var condition = identity.IsLoop ? null : GetTemplateCondition(identity, context, names);
		ReportHeader(identity);
		var isOpen = names.HasOpenLoops;
		if (!isOpen && IsForm(context, loop, condition))
		{
			ExpandForm(template, identity, context, names, outer, output);
			return;
		}
		
		if (condition is not null)
		{
			var holds = FindUsedBranch(identity, context, names, outer, isOpen);
			if (holds is null && isOpen)
			{
				AddOpenRoot(identity, context, names, outer);
				AddOpenRoot(identity.Else, context, names, outer);
			}
			
			if (holds is not { } isUsed || (isUsed ? template : template.Else) is not { } branch)
				return;
			
			var branchIdentity = isUsed ? identity : identity.Else!;
			var held = BindCondition(condition, names, isUsed);
			ExpandCopy(branch, branchIdentity, context with { Template = TemplateScope.Of(held) }, held,
				outer.Add(new(branchIdentity, null, null)), output);
			
			return;
		}
		
		if (loop is null || template.Binding is not { } binding)
			return;
		
		AddOpenRoot(identity, context, names, outer);
		if (isOpen)
			return;
		
		foreach (var item in FindTemplateItems(identity, loop, names))
		{
			var bound = names.With(binding.Text, GetTemplateName(loop, binding), loop, item,
				GetTemplateIndex(loop, identity, context));
			
			ExpandCopy(template, identity, context with { Template = TemplateScope.Of(bound) }, bound,
				outer.Add(new(identity, GetItemKey(item), item.Name)), output);
		}
	}
	
	private bool? FindUsedBranch(TemplateNode template, ResolutionContext context, TemplateBinding names,
		ImmutableArray<TemplateChoice> outer, bool isOpen)
	{
		if (isOpen && IsForm(context, null, GetTemplateCondition(template, context, names)))
			return null;
		
		var holds = EvaluateCondition(template, context, names, isOpen);
		if (holds is { } isUsed && (isUsed ? template.Else : template) is { } unused &&
		    outer.All(static choice => choice.Key is null))
			Expansion.UnusedBranches.Add((context.File.Syntax, unused.Body));
		
		return holds;
	}
	
	private void ExpandCopy(TemplateNode template, TemplateNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> choices, TemplateOutput output)
	{
		var parsed = names.HasOpenLoops
			? ParseCopy(template, output, static name => name.Text, SkipSplice, SkipSplice)
			: CheckHeader(identity, () => ParseCopy(template, output, name => ComputeName(name, context),
				source => DescribeSplice(context, source), source => DescribeTypeSplice(context, source)), null);
		
		if (parsed is not var (copy, locals) || !MatchesSource(copy, identity))
			return;
		
		AddLocalNames(copy, locals, choices);
		
		var isDirect = output.AtTopLevel && choices.All(static choice => !choice.Template.IsLoop);
		var position = 0;
		var cases = new Queue<EnumCaseNode>(copy.Cases);
		foreach (var trait in copy.Traits)
		{
			output.Traits.Add(trait);
			Expansion.Add(trait, choices, expandingOwner!, position++);
		}
		
		for (var j = 0; j < copy.Members.Length; j++)
		{
			var member = copy.Members[j];
			AddCasesBefore(member.SourceLocation.Range.Start);
			if (member is TemplateNode nested && !isDirect)
				ExpandTemplate(nested, (TemplateNode)identity.Members[j], context, names, choices, output);
			else
			{
				output.Members.Add(member);
				Expansion.Add(member, choices, expandingOwner!, position++);
				if (output.AtTopLevel && HasTemplates(member))
					Expansion.Identities[member] = identity.Members[j];
			}
		}
		
		AddCasesBefore(int.MaxValue);
		return;
		
		void AddCasesBefore(int end)
		{
			while (cases.TryPeek(out var enumCase) && enumCase.Identifier.SourceLocation.Range.Start < end)
			{
				output.Cases.Add(cases.Dequeue());
				Expansion.Add(enumCase, choices, expandingOwner!, position++);
			}
		}
	}
	
	private static bool IsForm(ResolutionContext context, MetadataLoop? loop, IResolvedExpressionNode? condition)
	{
		var parameters = context.Trait?.TypeParameters ?? context.ImplBlock?.TypeParameters ??
			(context.ContainingType as NamedTypeSymbol)?.TypeParameters ?? [];
		
		return parameters.Any(parameter => loop is not null && Mentions(loop.Described, parameter) ||
		                                   condition is not null && DependsOn(condition, parameter));
	}
	
	private static SpliceExpansion SkipSplice(IExpressionNode source) => new([], null, true);
	
	// After a syntax error, a copy can parse differently
	private static bool MatchesSource(TemplateNode copy, TemplateNode source) =>
		copy.Members.Select(static member => member is TemplateNode)
			.SequenceEqual(source.Members.Select(static member => member is TemplateNode));
	
	private void ExpandForm(TemplateNode template, TemplateNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer, TemplateOutput output)
	{
		var holds = identity.IsLoop || FindUsedBranch(identity, context, names, outer, true) is not { } isUsed
			? (bool?)null
			: isUsed;
		
		if (holds != false)
			ExpandFormBranch(template, identity, context, names, outer, output);
		
		if (holds != true && template.Else is { } otherwise)
			ExpandFormBranch(otherwise, identity.Else!, context, names, outer, output);
	}
	
	private void ExpandFormBranch(TemplateNode template, TemplateNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer, TemplateOutput output)
	{
		var originals = new Dictionary<SourceLocation, Token>();
		if (ParseCopy(template, output, TakeName, RejectSplices, RejectSplices) is not var (copy, locals) ||
		    !MatchesSource(copy, identity))
			return;
		
		var choice = new TemplateChoice(identity, null, null);
		var choices = outer.Add(choice);
		names = BindChoice(context, choice, names);
		context = context with { Template = TemplateScope.Of(names) };
		AddLocalNames(copy, locals, choices);
		for (var j = 0; j < copy.Members.Length; j++)
		{
			var member = copy.Members[j];
			if (member is TemplateNode nested)
				ExpandForm(nested, (TemplateNode)identity.Members[j], context, names, choices, output);
			else if (GetFormName(member) is { } original)
			{
				output.Forms.Add(member);
				Expansion.Add(member, choices, expandingOwner!, j);
				Expansion.FormNames[member] = original;
				output.FormSlots[member] = output.Members.Count;
			}
			else
				RejectForm(member.SourceLocation);
		}
		
		foreach (var enumCase in copy.Cases)
		{
			if (enumCase.Else is { } elseKeyword)
				Diagnostics.Error(elseKeyword.SourceLocation, "Cannot generate 'else' cases");
			else if (output.InEnum && originals.TryGetValue(enumCase.Identifier.SourceLocation, out var original))
			{
				output.CaseForms.Add(enumCase);
				Expansion.Add(enumCase, choices, expandingOwner!, output.CaseForms.Count);
				Expansion.FormNames[enumCase] = original;
			}
			else
				RejectForm(enumCase.Identifier.SourceLocation);
		}
		
		foreach (var trait in copy.Traits)
		{
			if (output.InRequirements)
			{
				output.RequirementForms.Add(trait);
				Expansion.Add(trait, choices, expandingOwner!, output.RequirementForms.Count);
			}
			else
				RejectForm(trait.SourceLocation);
		}
		
		return;
		
		string TakeName(Token written)
		{
			originals[written.SourceLocation] = written;
			return written.Text;
		}
		
		SpliceExpansion RejectSplices(IExpressionNode source) =>
			RejectSplice(source, "Cannot splice parameters in declarations generated from type parameters");
		
		Token? GetFormName(IDeclarationNode member) => member switch
		{
			ConstructorNode constructor => constructor.Keyword,
			FieldNode or FunctionNode or GlobalNode or PropertyNode when
				originals.TryGetValue(GetDeclaredName(member)!.Value.SourceLocation, out var original) => original,
			_ => null
		};
	}
	
	private readonly HashSet<MetadataLoop> _formLoops = [];
	
	public bool Declares(IDeclarationNode declaration) => _signatures.MemberContexts.ContainsKey(declaration);
}