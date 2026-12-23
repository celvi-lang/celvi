using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<object, TemplateScope> _templateScopes = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<TemplateNode, MetadataLoop?> _templateLoops = new(ReferenceEqualityComparer.Instance);
	private readonly Dictionary<MetadataLoop, Symbol> _templateNames = [];
	
	private readonly Dictionary<IExpressionNode, IResolvedExpressionNode> _templateConditions =
		new(ReferenceEqualityComparer.Instance);
	
	private readonly Dictionary<MetadataLoop, LocalVariableSymbol?> _templateIndexes = [];
	
	private IDeclarationNode? expandingOwner;
	
	public TemplateTable Templates { get; init; } = new();
	public TemplateTable Expansion { get; init; } = new();
	public Dictionary<IDeclarationNode, HashSet<IDeclarationNode>> TemplateReads { get; } = [];
	
	public bool IsStandIn(object declaration) =>
		declaration is IDeclarationNode node && Templates.StandInDeclarations.Contains(node);
	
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
		var outerOwner = expandingOwner;
		expandingOwner = owner;
		try
		{
			return BindChoices(context, choices);
		}
		finally
		{
			expandingOwner = outerOwner;
		}
	}
	
	private TemplateBinding BindChoices(ResolutionContext context, ImmutableArray<TemplateChoice> choices)
	{
		var binding = new TemplateBinding(_typePool);
		foreach (var (template, key, _) in choices)
		{
			if (template.Binding is not { } name)
			{
				binding = BindCondition(GetTemplateCondition(template, context, binding), binding, !template.IsElse);
				continue;
			}
			
			var loop = GetTemplateLoop(template, context, binding);
			if (loop is not null && key is null)
			{
				_formLoops.Add(loop);
				binding = binding.With(name.Text, GetTemplateName(loop, name),
					GetTemplateIndex(loop, template, context),
					loop);
				
				continue;
			}
			
			var item = loop is null
				? null
				: FindTemplateItems(loop, binding).FirstOrDefault(found =>
					Equals(GetItemKey(found), key));
			
			if (loop is null || item is null)
				throw new InvalidOperationException(
					$"No item of '{template.Source!.SourceLocation.GetText()}' matches its copy");
			
			binding = binding.With(name.Text, GetTemplateName(loop, name), loop, item,
				GetTemplateIndex(loop, template, context));
		}
		
		foreach (var (declared, declaration, local) in Templates.Locals)
		{
			if (declared.Length <= choices.Length && declared.SequenceEqual(choices.Take(declared.Length)) &&
			    declaration is IDeclarationNode node &&
			    _symbolTable.DeclarationSymbols.TryGetValue(node, out var symbol))
				binding.Locals[local.Text] = symbol;
		}
		
		return binding;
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
	
	public static bool HasTemplates(IDeclarationNode owner) => owner switch
	{
		FileNode file => file.WrittenDeclarations.Any(static declaration => declaration is TemplateNode),
		RecordNode record => record.WrittenMembers.Any(static member => member is TemplateNode),
		EnumNode enumNode => enumNode.WrittenMembers.Any(static member => member is TemplateNode),
		TraitNode trait => trait.WrittenMembers.Any(static member => member is TemplateNode) ||
		                   !trait.RequirementTemplates.IsEmpty,
		ImplNode impl => impl.WrittenMembers.Any(static member => member is TemplateNode),
		_ => false
	};
	
	public static void ResetTemplates(IDeclarationNode owner)
	{
		switch (owner)
		{
			case FileNode file:
				file.Declarations = [..file.WrittenDeclarations.Where(static node => node is not TemplateNode)];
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
	
	private readonly List<Action> _newForms = [];
	
	public void AddNewForms()
	{
		foreach (var add in _newForms)
			add();
	}
	
	public void ExpandTemplates(IDeclarationNode owner, ResolutionContext context)
	{
		var previous = Diagnostics.Redirect(Expansion.Diagnostics);
		Expansion.StandIns[owner] = [];
		try
		{
			ExpandOwner(owner, owner, context with { Diagnostics = Diagnostics }, new(_typePool), []);
		}
		finally
		{
			Diagnostics.Redirect(previous);
		}
	}
	
	private void ExpandOwner(IDeclarationNode owner, IDeclarationNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer)
	{
		var outerOwner = expandingOwner;
		expandingOwner = owner;
		try
		{
			ExpandMembers(owner, identity, context, names, outer);
		}
		finally
		{
			expandingOwner = outerOwner;
		}
	}
	
	private void ExpandMembers(IDeclarationNode owner, IDeclarationNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer)
	{
		var written = GetWritten(identity);
		switch (owner)
		{
			case FileNode file:
				file.Declarations = ExpandList(file.WrittenDeclarations, written, context, names, outer,
					new([], [], null, false) { AtTopLevel = true });
				
				break;
			
			case RecordNode record:
				var recordOutput = new TemplateOutput([], [], null, false);
				record.Members = ExpandList(record.WrittenMembers, written, context, names, outer, recordOutput);
				_newForms.Add(() =>
				{
					record.Forms = [..recordOutput.Forms];
					record.FormSlots = recordOutput.FormSlots;
				});
				
				break;
			
			case EnumNode enumNode:
				var output = new TemplateOutput([], [..enumNode.WrittenCases], enumNode.MatchedType, true);
				enumNode.Members = ExpandList(enumNode.WrittenMembers, written, context, names, outer, output);
				enumNode.Cases = [..output.Cases];
				enumNode.CaseForms = [..output.CaseForms];
				RejectForms(output.Forms);
				break;
			
			case TraitNode trait:
				var traitOutput = new TemplateOutput([], [], null, false);
				trait.Members = ExpandList(trait.WrittenMembers, written, context, names, outer, traitOutput);
				_newForms.Add(() =>
					trait.Forms = [..traitOutput.Forms.Where(static form => form is not ConstructorNode)]);
				
				RejectForms(traitOutput.Forms.Where(static form => form is ConstructorNode));
				
				var requirements = new TemplateOutput([], [], null, false) { InRequirements = true };
				var identities = ((TraitNode)identity).RequirementTemplates;
				for (var k = 0; k < trait.RequirementTemplates.Length; k++)
					Expand(trait.RequirementTemplates[k], identities[k], context, names, outer, requirements);
				
				trait.Requirements.Traits = [..trait.Requirements.WrittenTraits, ..requirements.Traits];
				_newForms.Add(() => trait.RequirementForms = [..requirements.RequirementForms]);
				break;
			
			case ImplNode impl:
				var implContext = context.ContainingType is null
					? context with { ContainingType = context.ResolveType(impl.Target) }
					: context;
				
				var implOutput = new TemplateOutput([], [], null, false);
				impl.Members = ExpandList(impl.WrittenMembers, written, implContext, names, outer, implOutput);
				_newForms.Add(() => impl.Forms = [..implOutput.Forms]);
				break;
		}
	}
	
	private void RejectForms(IEnumerable<IDeclarationNode> forms)
	{
		foreach (var form in forms)
			Diagnostics.Add(new(DiagnosticSeverity.Error, form.SourceLocation,
				"Cannot generate this declaration from type parameters"));
	}
	
	private static ImmutableArray<IDeclarationNode> GetWritten(IDeclarationNode owner) => owner switch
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
				Expand(template, (TemplateNode)identities[k], context, names, outer, output);
			else
				output.Members.Add(written[k]);
		}
		
		return [..output.Members];
	}
	
	public static Dictionary<IDeclarationNode, int> OrderByReads(List<IDeclarationNode> owners,
		Dictionary<IDeclarationNode, HashSet<IDeclarationNode>> reads, TemplateTable table)
	{
		var known = new HashSet<IDeclarationNode>(owners, ReferenceEqualityComparer.Instance);
		var edges = new Dictionary<IDeclarationNode, List<IDeclarationNode>>(ReferenceEqualityComparer.Instance);
		foreach (var owner in owners)
			edges[owner] =
			[
				..(reads.GetValueOrDefault(owner) ?? []).Select(read => FindOwner(read, known, table))
				.OfType<IDeclarationNode>().Where(read => read != owner)
			];
		
		var cyclic = owners.Where(owner => Reaches(owner, owner, edges)).ToList();
		foreach (var template in cyclic.SelectMany(GetWrittenTemplates)
			         .OrderBy(static template => template.FullPath, StringComparer.Ordinal)
			         .ThenBy(static template => template.Start))
			table.Diagnostics.Add(new(DiagnosticSeverity.Error, template.Keyword.SourceLocation,
				"Generated declarations depend on themselves"));
		
		var levels = new Dictionary<IDeclarationNode, int>(ReferenceEqualityComparer.Instance);
		foreach (var owner in cyclic)
			levels[owner] = 0;
		
		foreach (var owner in owners)
			FindLevel(owner);
		
		return levels;
		
		int FindLevel(IDeclarationNode owner)
		{
			if (levels.TryGetValue(owner, out var level))
				return level;
			
			return levels[owner] = edges[owner].Select(FindLevel).DefaultIfEmpty(-1).Max() + 1;
		}
	}
	
	private static IDeclarationNode? FindOwner(IDeclarationNode read, HashSet<IDeclarationNode> owners,
		TemplateTable table)
	{
		var current = read;
		while (!owners.Contains(current))
		{
			if (!table.Owners.TryGetValue(current, out var owner))
				return null;
			
			current = owner;
		}
		
		return current;
	}
	
	private static bool Reaches(IDeclarationNode from, IDeclarationNode target,
		Dictionary<IDeclarationNode, List<IDeclarationNode>> edges)
	{
		var seen = new HashSet<IDeclarationNode>(ReferenceEqualityComparer.Instance);
		var pending = new Stack<IDeclarationNode>(edges[from]);
		while (pending.TryPop(out var current))
		{
			if (current == target)
				return true;
			
			if (seen.Add(current))
				foreach (var next in edges[current])
					pending.Push(next);
		}
		
		return false;
	}
	
	private static IEnumerable<TemplateNode> GetWrittenTemplates(IDeclarationNode owner) => owner switch
	{
		FileNode file => file.WrittenDeclarations.OfType<TemplateNode>(),
		RecordNode record => record.WrittenMembers.OfType<TemplateNode>(),
		EnumNode enumNode => enumNode.WrittenMembers.OfType<TemplateNode>(),
		TraitNode trait => [..trait.WrittenMembers.OfType<TemplateNode>(), ..trait.RequirementTemplates],
		ImplNode impl => impl.WrittenMembers.OfType<TemplateNode>(),
		_ => []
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
	
	private void Expand(TemplateNode template, TemplateNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer, TemplateOutput output)
	{
		if (IsForm(identity, context, names))
		{
			ExpandForm(template, identity, outer, output);
			return;
		}
		
		if (outer.IsEmpty && (identity.Binding is null
			    ? !IsInvalid(GetTemplateCondition(identity, context, names))
			    : GetTemplateLoop(identity, context, names) is not null))
			Expansion.StandIns[expandingOwner!].Add(identity);
		
		if (template.Binding is not { } binding)
		{
			if (EvaluateCondition(identity, context, names) is not { } holds ||
			    (holds ? template : template.Else) is not { } branch)
				return;
			
			var branchIdentity = holds ? identity : identity.Else!;
			var held = BindCondition(GetTemplateCondition(identity, context, names), names, holds);
			ExpandCopy(branch, branchIdentity, context with { Template = TemplateScope.Of(held) }, held,
				outer.Add(new(branchIdentity, null, null)), output);
			
			return;
		}
		
		if (GetTemplateLoop(identity, context, names) is not { } loop)
			return;
		
		foreach (var item in FindTemplateItems(loop, names))
		{
			var bound = names.With(binding.Text, GetTemplateName(loop, binding), loop, item,
				GetTemplateIndex(loop, identity, context));
			
			ExpandCopy(template, identity, context with { Template = TemplateScope.Of(bound) }, bound,
				outer.Add(new(identity, GetItemKey(item), item.Name)), output);
		}
	}
	
	private void ExpandCopy(TemplateNode template, TemplateNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> choices, TemplateOutput output)
	{
		var tokens = template.SourceTokens.ToBuilder();
		foreach (var index in template.NameIndexes)
		{
			if (ComputeName(tokens[index], context) is not { } name)
				return;
			
			tokens[index] = new(TokenType.Identifier, tokens[index].SourceLocation, name);
		}
		
		var locals = TakeLocalNames(template, tokens);
		var parser = new FileParser(tokens.ToImmutable(), template.FileName, template.FullPath, template.Flags)
		{
			ExpandSplice = source => DescribeSplice(context, source),
			ExpandTypeSplice = source => DescribeTypeSplice(context, source)
		};
		
		var copy = ParseCopy(parser, template, output);
		if (template.IsElse)
			copy = copy?.Else;
		
		if (copy is null)
			return;
		
		AddLocalNames(copy, locals, choices);
		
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
			if (member is TemplateNode nested)
				Expand(nested, (TemplateNode)identity.Members[j], context, names, choices, output);
			else
			{
				output.Members.Add(member);
				Expansion.Add(member, choices, expandingOwner!, position++);
				if (output.AtTopLevel && HasTemplates(member))
					ExpandOwner(member, identity.Members[j], context, names, choices);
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
	
	private bool IsForm(TemplateNode identity, ResolutionContext context, TemplateBinding names)
	{
		var parameters = context.Trait?.TypeParameters ?? context.ImplBlock?.TypeParameters ??
			(context.ContainingType as NamedTypeSymbol)?.TypeParameters ?? [];
		
		if (parameters.IsEmpty)
			return false;
		
		if (identity.Binding is null)
			return GetTemplateCondition(identity, context, names) is var condition &&
			       parameters.Any(parameter => DependsOn(condition, parameter));
		
		return GetTemplateLoop(identity, context, names) is { } loop &&
		       parameters.Any(parameter => Mentions(loop.Described, parameter));
	}
	
	private void ExpandForm(TemplateNode template, TemplateNode identity, ImmutableArray<TemplateChoice> outer,
		TemplateOutput output)
	{
		var tokens = template.SourceTokens.ToBuilder();
		var originals = new Dictionary<SourceLocation, Token>();
		foreach (var index in template.NameIndexes)
		{
			originals[tokens[index].SourceLocation] = tokens[index];
			tokens[index] = new(TokenType.Identifier, tokens[index].SourceLocation, tokens[index].Text);
		}
		
		var locals = TakeLocalNames(template, tokens);
		var parser = new FileParser(tokens.ToImmutable(), template.FileName, template.FullPath, template.Flags)
		{
			ExpandSplice = source =>
				RejectSplice(source, "Cannot splice parameters in declarations generated from type parameters"),
			ExpandTypeSplice = source =>
				RejectSplice(source, "Cannot splice parameters in declarations generated from type parameters")
		};
		
		if (ParseCopy(parser, template, output) is not { } parsed)
			return;
		
		var copy = template.IsElse ? parsed.Else : parsed;
		var choices = outer.Add(new(identity, null, null));
		if (copy is not null)
			AddLocalNames(copy, locals, choices);
		
		for (var j = 0; j < copy?.Members.Length; j++)
		{
			if (copy.Members[j] is TemplateNode nested)
				ExpandForm(nested, (TemplateNode)identity.Members[j], choices, output);
			else if (copy.Members[j] is FieldNode or FunctionNode or GlobalNode or PropertyNode &&
			         GetFormName(copy.Members[j]) is var name &&
			         originals.TryGetValue(name.SourceLocation, out var original))
			{
				output.Forms.Add(copy.Members[j]);
				Expansion.Add(copy.Members[j], choices, expandingOwner!, j);
				Expansion.FormNames[copy.Members[j]] = original;
				output.FormSlots[copy.Members[j]] = output.Members.Count;
			}
			else if (copy.Members[j] is ConstructorNode constructor)
			{
				output.Forms.Add(constructor);
				Expansion.Add(constructor, choices, expandingOwner!, j);
				Expansion.FormNames[constructor] = constructor.Keyword;
				output.FormSlots[constructor] = output.Members.Count;
			}
			else
				Diagnostics.Add(new(DiagnosticSeverity.Error, copy.Members[j].SourceLocation,
					"Cannot generate this declaration from type parameters"));
		}
		
		if (!template.IsElse && template.Else is { } elseBranch && copy == parsed)
			ExpandForm(elseBranch, identity.Else!, outer, output);
		
		foreach (var enumCase in copy?.Cases ?? [])
		{
			if (enumCase.Else is { } elseKeyword)
				Diagnostics.Add(new(DiagnosticSeverity.Error, elseKeyword.SourceLocation,
					"Cannot generate 'else' cases"));
			else if (output.InEnum && originals.TryGetValue(enumCase.Identifier.SourceLocation, out var original))
			{
				output.CaseForms.Add(enumCase);
				Expansion.Add(enumCase, choices, expandingOwner!, output.CaseForms.Count);
				Expansion.FormNames[enumCase] = original;
			}
			else
				Diagnostics.Add(new(DiagnosticSeverity.Error, enumCase.Identifier.SourceLocation,
					"Cannot generate this declaration from type parameters"));
		}
		
		foreach (var trait in copy?.Traits ?? [])
		{
			if (output.InRequirements)
			{
				output.RequirementForms.Add(trait);
				Expansion.Add(trait, choices, expandingOwner!, output.RequirementForms.Count);
			}
			else
				Diagnostics.Add(new(DiagnosticSeverity.Error, trait.SourceLocation,
					"Cannot generate this declaration from type parameters"));
		}
	}
	
	private readonly HashSet<MetadataLoop> _formLoops = [];
	
	public bool Declares(IDeclarationNode declaration) => _signatures.MemberContexts.ContainsKey(declaration);
	
	private void ReportInstanceErrors(TypeSymbol type, SourceLocation location)
	{
		var errors = _typePool.TakeInstanceErrors(type);
		if (errors.Count == 0)
			return;
		
		Diagnostics.AddRange(errors.Select(error =>
			new Diagnostic(DiagnosticSeverity.Error, location, error.Message)));
		
		Journal(() =>
		{
			foreach (var (form, message) in errors)
				_typePool.AddInstanceError(type, form, message);
		});
	}
	
	public T Detach<T>(Func<T> resolve, List<Diagnostic> diagnostics)
	{
		var previous = Diagnostics.Redirect(diagnostics);
		var previousSignatures = _signatures.Diagnostics.Redirect(diagnostics);
		try
		{
			return Detach(resolve);
		}
		finally
		{
			Diagnostics.Redirect(previous);
			_signatures.Diagnostics.Redirect(previousSignatures);
		}
	}
	
	private T Detach<T>(Func<T> resolve)
	{
		var inference = (survey, settledTypes, settledSurvey);
		var targets = (storeTarget, placeTarget);
		var undo = (journal, openCheckpoints);
		(survey, settledTypes, settledSurvey) = (null, null, null);
		(storeTarget, placeTarget) = (null, null);
		(journal, openCheckpoints) = (null, 0);
		try
		{
			return _evaluator.Isolate(resolve);
		}
		finally
		{
			(survey, settledTypes, settledSurvey) = inference;
			(storeTarget, placeTarget) = targets;
			(journal, openCheckpoints) = undo;
		}
	}
	
	public IReadOnlyList<InstanceCopy> ExpandInstance(RecordSymbol instance)
	{
		var definition = (RecordSymbol)instance.Definition;
		var context = _signatures.MemberContexts[definition.Node];
		var copies = new List<InstanceCopy>();
		var functionNames = instance.Methods.Select(static method => method.Name).ToHashSet();
		var names = instance.Members.Where(static member => member is not MethodSymbol)
			.Select(static member => member.Name)
			.Concat(instance.StaticFields.Select(static global => global.Name))
			.Concat(instance.Properties.Select(static property => property.Name))
			.ToHashSet();
		
		var map = TypePool.CreateMap(definition.TypeParameters, instance.TypeArguments);
		var instanceBinding = new TemplateBinding(_typePool, map) { Instance = instance };
		
		var forms = definition.Node.Forms.Where(form => !Templates.StandInDeclarations.Contains(form));
		foreach (var (node, binding) in BindForms(forms, static form => form.SourceLocation, context, instanceBinding))
		{
			var form = _symbolTable.DeclarationSymbols[node];
			if (form is FunctionSymbol { Kind: FunctionKind.Constructor } constructor)
			{
				Add(CopyFunction(constructor, constructor.Name, binding), null);
				continue;
			}
			
			var formName = Templates.FormNames[node];
			if (ComputeName(formName, context with { Template = TemplateScope.Of(binding) }) is not { } name)
				continue;
			
			var isFree = form is FunctionSymbol
				? functionNames.Add(name) | !names.Contains(name)
				: !functionNames.Contains(name) & names.Add(name);
			
			if (!isFree)
			{
				_typePool.AddInstanceError(instance, formName.SourceLocation,
					$"'{name}' is declared more than once in '{instance.Name}'");
				
				continue;
			}
			
			switch (form)
			{
				case FieldSymbol field:
					Add(new FieldSymbol(name, field.Node, field.IsMutable) { Copy = binding },
						_typePool.Substitute(_signatures.GetFormType(field), binding.Substitution));
					
					break;
				
				case FunctionSymbol function:
					Add(new MethodSymbol(name, CopyFunction(function, name, binding)), null);
					break;
				
				case PropertySymbol property:
					Add(CopyProperty(property, name, binding, instance), null);
					break;
				
				case GlobalSymbol global:
					Add(new GlobalSymbol(global.Syntax, global.Visibility, name)
					{
						Definition = global,
						Copy = binding
					}, null);
					
					break;
			}
			
			continue;
			
			void Add(Symbol member, TypeSymbol? type) =>
				copies.Add(new(member, type, form, definition.Node.FormSlots[node], binding.Items));
		}
		
		var generated = copies.Select(static copy => copy.Member).ToList();
		ReportSameConstructors(instance, generated.OfType<FunctionSymbol>());
		ReportFunctionConflicts(instance, definition.Methods, generated.OfType<MethodSymbol>(), map);
		return copies;
	}
	
	private void ReportSameConstructors(TypeSymbol instance, IEnumerable<FunctionSymbol> constructors)
	{
		var seen = new List<FunctionSignature>();
		foreach (var constructor in constructors.Where(static function => function.Kind == FunctionKind.Constructor))
		{
			var signature = _signatures.GetFunctionInfo(constructor).Signature;
			if (seen.Any(other => SignatureCollector.HasSameParameters(other, signature)))
				_typePool.AddInstanceError(instance, Templates.FormNames[constructor.Syntax]
						.SourceLocation, $"'{instance.Name}.new' is declared more than once with the same signature");
			
			seen.Add(signature);
		}
	}
	
	private void ReportFunctionConflicts(TypeSymbol instance, IEnumerable<MethodSymbol> written,
		IEnumerable<MethodSymbol> copies, Dictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var seen = written.Select(method => (method.Name, Signature: SubstituteSignature(method))).ToList();
		foreach (var copy in copies)
		{
			var signature = SubstituteSignature(copy);
			var others = seen.Where(other => other.Name == copy.Name).Select(static other => other.Signature).ToList();
			if (others.Count > 0 && _signatures.DescribeConflict(copy.Name, signature, others,
				    copy.Function.Kind == FunctionKind.Method) is { } conflict)
				_typePool.AddInstanceError(instance, Templates.FormNames[copy.Function.Syntax].SourceLocation,
					conflict);
			
			seen.Add((copy.Name, signature));
		}
		
		FunctionSignature SubstituteSignature(MethodSymbol method) =>
			_typePool.SubstituteSignature(_signatures.GetFunctionInfo(method.Function).Signature, map);
	}
	
	private PropertySymbol CopyProperty(PropertySymbol form, string name, TemplateBinding binding, TypeSymbol owner)
	{
		var getter = form.Getter is FunctionAccessor { Function: var get } ? CopyFunction(get, name, binding) : null;
		var setter = form.Setter is FunctionAccessor { Function: var set } ? CopyFunction(set, name, binding) : null;
		var copy = new PropertySymbol(name)
		{
			Node = form.Node,
			Copy = binding,
			Visibility = form.Visibility,
			ContainingType = owner,
			Getter = getter is null ? form.Getter : new FunctionAccessor(getter),
			Setter = setter is null ? form.Setter : new FunctionAccessor(setter)
		};
		
		foreach (var accessor in new[] { getter, setter }.OfType<FunctionSymbol>())
			accessor.Property = copy;
		
		return copy;
	}
	
	private FunctionSymbol CopyFunction(FunctionSymbol form, string name, TemplateBinding binding)
	{
		var copy = new FunctionSymbol(name, form.Syntax, form.Visibility, form.ContainingFunction, form.Parameters,
			form.Kind)
		{
			DeclaredName = name,
			Form = form,
			Copy = TemplateScope.Of(binding),
			Trait = form.Trait,
			Impl = form.Impl,
			TypeParameters = form.TypeParameters,
			DeclaredTypeParameters = form.DeclaredTypeParameters,
			QualifiedName = form.QualifiedName
		};
		
		_signatures.RegisterCopy(copy, binding.Substitution);
		return copy;
	}
	
	public MemberCopies ExpandImpl(ImplSymbol impl, NamedTypeSymbol type)
	{
		var context = _signatures.MemberContexts[impl.Node];
		if (_typePool.BindBlock(impl, type.TypeArguments) is not { } arguments ||
		    arguments.Length != impl.TypeParameters.Length)
			return MemberCopies.Empty;
		
		var map = TypePool.CreateMap(impl.TypeParameters, arguments);
		
		var copies = new MemberCopies([], [], [], []);
		var traits = impl.Traits.Select(trait => (TraitType)_typePool.Substitute(trait, map)).ToList();
		var names = impl.Constants.Select(static constant => constant.Name)
			.Concat(impl.Properties.Select(static property => property.Name))
			.ToHashSet();
		
		var instance = new TemplateBinding(_typePool, map);
		foreach (var (form, binding) in BindForms(impl.Node.Forms, static form => form.SourceLocation, context,
			         instance))
			CopyImplForm(form, context with { Template = TemplateScope.Of(binding) }, binding, type, traits, names,
				copies);
		
		ReportSameConstructors(type, copies.Constructors);
		ReportFunctionConflicts(type, impl.Functions, copies.Functions, map);
		return copies;
	}
	
	private void CopyImplForm(IDeclarationNode node, ResolutionContext context, TemplateBinding binding,
		TypeSymbol type, List<TraitType> traits, HashSet<string> names, MemberCopies copies)
	{
		var form = _symbolTable.DeclarationSymbols[node];
		if (form is FunctionSymbol { Kind: FunctionKind.Constructor } constructor)
		{
			copies.Constructors.Add(CopyFunction(constructor, constructor.Name, binding));
			return;
		}
		
		var formName = Templates.FormNames[node];
		if (ComputeName(formName, context) is not { } name)
			return;
		
		if (traits.Count > 0 && !traits.Any(trait => GetTraitMemberNames(trait, form).Contains(name)))
			_typePool.AddInstanceError(type, formName.SourceLocation,
				$"'{name}' isn't a member of {string.Join(" or ", traits.Select(static t => $"'{t.Name}'"))}");
		
		if (form is not FunctionSymbol && !names.Add(name))
		{
			_typePool.AddInstanceError(type, formName.SourceLocation,
				$"'{name}' is declared more than once in '{type.Name}'");
			
			return;
		}
		
		switch (form)
		{
			case FunctionSymbol function:
				copies.Functions.Add(new MethodSymbol(name, CopyFunction(function, name, binding)));
				break;
			
			case PropertySymbol property:
				copies.Properties.Add(CopyProperty(property, name, binding, type));
				break;
			
			case GlobalSymbol global:
				copies.Constants.Add(new GlobalSymbol(global.Syntax, global.Visibility, name)
				{
					Definition = global,
					Copy = binding,
					Impl = global.Impl
				});
				
				break;
		}
	}
	
	private IEnumerable<string> GetTraitMemberNames(TraitType trait, Symbol form) => form switch
	{
		PropertySymbol => trait.Trait.Properties.Concat(_typePool.ExpandTrait(trait).Properties)
			.Select(static property => property.Name),
		GlobalSymbol => trait.Trait.Constants.Concat(_typePool.ExpandTrait(trait).Constants)
			.Select(static constant => constant.Name),
		_ => trait.Trait.Functions.Concat(_typePool.ExpandTrait(trait).Functions)
			.Select(static method => method.Name)
	};
	
	private readonly HashSet<TypeSymbol> _checkedInstances = [];
	
	private void CheckInstanceRequirements(TypeSymbol type)
	{
		if (type is not NamedTypeSymbol { IsGenericInstance: true } || !_checkedInstances.Add(type))
			return;
		
		var conformances = _typePool.FindConformances(type)
			.Where(static conformance => conformance.Deferred.Count > 0 || !conformance.Trait.Node.Forms.IsEmpty);
		
		_typePool.CheckCopyAttributes(type);
		foreach (var conformance in conformances)
		{
			var trait = _typePool.GetConformanceTrait(conformance, type);
			var unmet = _typePool.FindUnmetRequirements(type, conformance)
				.DistinctBy(static entry => entry.Requirement is FunctionSymbol { Property: { } property }
					? property
					: entry.Requirement);
			
			foreach (var (name, _) in unmet)
				_typePool.AddInstanceError(type, conformance.Location,
					$"'{DiagnosticReporter.DescribeType(type)}' needs '{trait.Name}.{name}'");
		}
	}
	
	private void ExpandImpls(TypeSymbol type)
	{
		if (type is not NamedTypeSymbol { IsGenericInstance: true } named)
			return;
		
		var impls = _typePool.Conformances
			.Select(static conformance => (conformance.Impl, conformance.Target))
			.Concat(_typePool.MemberBlocks.Select(static block => (Impl: (ImplSymbol?)block.Impl, block.Target)))
			.Where(entry => entry.Target is NamedTypeSymbol target && target.Definition == named.Definition)
			.Select(static entry => entry.Impl)
			.OfType<ImplSymbol>()
			.Distinct();
		
		foreach (var impl in impls)
			_typePool.ExpandImpl(impl, type);
	}
	
	public IReadOnlyList<CaseCopy> ExpandEnumInstance(EnumSymbol instance)
	{
		var definition = (EnumSymbol)instance.Definition;
		var context = _signatures.MemberContexts[definition.Node];
		var names = instance.Cases.Select(static enumCase => enumCase.Name).ToHashSet();
		var copies = new List<CaseCopy>();
		var instanceBinding = new TemplateBinding(_typePool,
			TypePool.CreateMap(definition.TypeParameters, instance.TypeArguments)) { Instance = instance };
		
		var matchedType = definition.IsMatch
			? _typePool.Substitute(_typePool.GetMatchedType(definition), instanceBinding.Substitution)
			: null;
		
		foreach (var (node, binding) in BindForms(definition.CaseForms.Select(static form => form.Node),
			         static node => node.Identifier.SourceLocation, context, instanceBinding))
		{
			var form = definition.CaseForms.First(form => form.Node == node);
			var copyContext = context with { Template = TemplateScope.Of(binding) };
			if (ComputeName(Templates.FormNames[form.Node], copyContext) is not { } name)
				continue;
			
			if (!names.Add(name))
			{
				_typePool.AddInstanceError(instance, Templates.FormNames[form.Node].SourceLocation,
					$"Case '{name}' is declared more than once in '{instance.Name}'");
				
				continue;
			}
			
			var copy = new EnumCaseSymbol(form.Node, definition.Cases.Length + copies.Count,
				form.Fields.Select(static field => new FieldSymbol(field.Name, field.Node, field.IsMutable)), name)
			{
				Type = instance,
				Copy = binding
			};
			
			copies.Add(matchedType is null
				? new(copy, [
					..form.Fields.Select(field =>
						_typePool.Substitute(_typePool.FindTypeOfMember(field) ?? NativeSymbols.Invalid,
							binding.Substitution))
				], [], binding.Items)
				: new(copy, [..form.Fields.Select(_ => matchedType)],
					EvaluateMatchCopy(instance, form, name, matchedType, binding), binding.Items));
		}
		
		if (instance.Cases.IsEmpty && copies.Count == 0)
			_typePool.AddInstanceError(instance, definition.Node.Identifier.SourceLocation,
				$"'{instance.Name}' needs at least one case");
		
		if (matchedType is not null)
			foreach (var message in _signatures.CheckMatchInstance(instance, matchedType,
			         [
				         ..definition.Cases.Select(enumCase => _typePool.GetMatchValues(definition, enumCase)),
				         ..copies.Select(static copy => copy.Values)
			         ]))
				_typePool.AddInstanceError(instance, definition.Node.Identifier.SourceLocation, message);
		
		return copies;
	}
	
	private ImmutableArray<BigInteger> EvaluateMatchCopy(EnumSymbol instance, EnumCaseSymbol form, string name,
		TypeSymbol matchedType, TemplateBinding binding)
	{
		var errors = new List<string>();
		var values = _signatures.EvaluateMatchCopy(form, name, matchedType, binding, errors);
		foreach (var error in errors)
			_typePool.AddInstanceError(instance, Templates.FormNames[form.Node].SourceLocation, error);
		
		return values;
	}
	
	public IReadOnlyList<TraitType> ExpandRequirements(TraitType trait)
	{
		var context = _signatures.MemberContexts[trait.Trait.Node];
		var required = new List<TraitType>();
		var instance = new TemplateBinding(_typePool, TypePool.CreateMap(trait.Trait.TypeParameters, trait.Arguments));
		foreach (var (form, binding) in BindForms(trait.Trait.Node.RequirementForms,
			         static form => form.SourceLocation, context, instance))
		{
			var copyContext = context with
			{
				Template = TemplateScope.Of(binding),
				TraitSelf = trait.Trait.Self,
				TraitPlace = CompletionPlace.Requirement
			};
			
			if (copyContext.ResolveTraitReference(form) is TraitType resolved)
				required.Add((TraitType)_typePool.Substitute(resolved, binding.Substitution));
		}
		
		return required;
	}
	
	public MemberCopies ExpandTrait(TraitType trait)
	{
		var context = _signatures.MemberContexts[trait.Trait.Node];
		var copies = new MemberCopies([], [], [], []);
		var instance = new TemplateBinding(_typePool, TypePool.CreateMap(trait.Trait.TypeParameters, trait.Arguments));
		var forms = trait.Trait.Node.Forms.Where(form => !Templates.StandInDeclarations.Contains(form));
		foreach (var (form, binding) in BindForms(forms, static form => form.SourceLocation, context, instance))
		{
			if (ComputeName(Templates.FormNames[form], context with { Template = TemplateScope.Of(binding) }) is
			    not { } name)
				continue;
			
			switch (_symbolTable.DeclarationSymbols[form])
			{
				case FunctionSymbol function:
					copies.Functions.Add(new MethodSymbol(name, CopyFunction(function, name, binding)));
					break;
				
				case PropertySymbol property:
					copies.Properties.Add(CopyProperty(property, name, binding, trait.Trait.Self));
					break;
				
				case GlobalSymbol global:
					copies.Constants.Add(new GlobalSymbol(global.Syntax, global.Visibility, name)
					{
						Definition = global,
						Copy = binding,
						Trait = global.Trait
					});
					
					break;
			}
		}
		
		return copies;
	}
	
	private IEnumerable<(TForm Form, TemplateBinding Binding)> BindForms<TForm>(IEnumerable<TForm> forms,
		Func<TForm, SourceLocation> locate, ResolutionContext context, TemplateBinding instance)
		where TForm : notnull => forms
		.SelectMany(form => BindForm(Templates.Choices[form], 0, context, instance, [])
			.Select(copy => (Form: form, copy.Binding, Place: copy.Place.Add(locate(form).Range.Start))))
		.OrderBy(static copy => copy.Place, _placeOrder)
		.Select(static copy => (copy.Form, copy.Binding));
	
	private static readonly Comparer<ImmutableArray<int>> _placeOrder =
		Comparer<ImmutableArray<int>>.Create(static (x, y) => x.AsSpan().SequenceCompareTo(y.AsSpan()));
	
	private IEnumerable<(TemplateBinding Binding, ImmutableArray<int> Place)> BindForm(
		ImmutableArray<TemplateChoice> choices, int index, ResolutionContext context, TemplateBinding binding,
		ImmutableArray<int> place)
	{
		if (index == choices.Length)
		{
			yield return (binding, place);
			yield break;
		}
		
		var (identity, key, _) = choices[index];
		var start = identity.SourceLocation.Range.Start;
		if (identity.Binding is not { } name)
		{
			if (EvaluateCondition(identity, context, binding) is not { } holds || holds == identity.IsElse)
				yield break;
			
			var held = BindCondition(GetTemplateCondition(identity, context, binding), binding, holds);
			foreach (var copy in BindForm(choices, index + 1, context, held, [..place, start, 0]))
				yield return copy;
			
			yield break;
		}
		
		if (GetTemplateLoop(identity, context, binding) is not { } loop)
			yield break;
		
		foreach (var item in FindTemplateItems(loop, binding)
			         .Where(item => key is null || Equals(GetItemKey(item), key)))
		{
			var bound = binding.With(name.Text, GetTemplateName(loop, name), loop, item,
				GetTemplateIndex(loop, identity, context));
			
			foreach (var copy in BindForm(choices, index + 1, context, bound, [..place, start, item.Index]))
				yield return copy;
		}
	}
	
	private static Token GetFormName(IDeclarationNode member) => member switch
	{
		FieldNode field => field.Identifier,
		FunctionNode function => function.Identifier,
		GlobalNode global => global.Identifier,
		PropertyNode property => property.Identifier,
		_ => throw new InvalidOperationException()
	};
	
	private static Dictionary<SourceLocation, Token> TakeLocalNames(TemplateNode template,
		ImmutableArray<Token>.Builder tokens)
	{
		var locals = new Dictionary<SourceLocation, Token>();
		foreach (var index in template.LocalNames.OrderDescending())
		{
			locals[tokens[index].SourceLocation] = tokens[index + 1];
			tokens.RemoveAt(index + 1);
		}
		
		return locals;
	}
	
	private void AddLocalNames(TemplateNode copy, Dictionary<SourceLocation, Token> locals,
		ImmutableArray<TemplateChoice> choices)
	{
		IEnumerable<object> declarations =
			[..copy.Members.Where(static member => member is not TemplateNode), ..copy.Cases];
		
		var written = expandingOwner is null ? [] : GetWritten(expandingOwner).Select(GetDeclaredName).OfType<Token>();
		var named = new List<Token>();
		foreach (var declaration in declarations)
		{
			if (GetDeclaredName(declaration) is not { } name || !locals.TryGetValue(name.SourceLocation, out var local))
				continue;
			
			Expansion.Locals.Add((choices, declaration, local));
			named.Add(local);
		}
		
		foreach (var clash in named.Concat(written).GroupBy(static name => name.Text).Where(group =>
			         group.Count() > 1 && group.Any(named.Contains)))
		{
			foreach (var name in clash)
				Diagnostics.Add(new(DiagnosticSeverity.Error, name.SourceLocation,
					$"'{name.Text}' names more than one member"));
		}
	}
	
	private FieldSymbol? FindLocalField(TypeSymbol type, string name) =>
		CurrentResolutionContext.Template?.FindLocal(name) is FieldSymbol field && Owns(type, field.Node, field)
			? field
			: null;
	
	private GlobalSymbol? FindLocalStatic(TypeSymbol type, string name) =>
		CurrentResolutionContext.Template?.FindLocal(name) is GlobalSymbol global && Owns(type, global.Syntax, global)
			? global
			: null;
	
	private MethodSymbol? FindLocalFunction(TypeSymbol type, MethodQuery query) =>
		query.Name is { } name && CurrentResolutionContext.Template?.FindLocal(name) is FunctionSymbol function &&
		Owns(type, function.Syntax, function)
			? new MethodSymbol(name, function)
			: null;
	
	private bool Owns(TypeSymbol type, object? declaration, Symbol member) => type switch
	{
		NamedTypeSymbol { Definition: RecordSymbol definition } when declaration is IDeclarationNode node &&
		                                                             IsForm(node) =>
			definition.Node.Forms.Contains(node),
		RecordSymbol record when declaration is IDeclarationNode node && IsForm(node) =>
			record.Node.Forms.Contains(node),
		RecordSymbol record when member is GlobalSymbol global => record.StaticFields.Contains(global),
		RecordSymbol record => record.Members.Any(found => found == member ||
		                                                   found is MethodSymbol method && method.Function == member),
		_ => false
	};
	
	public bool IsForm(object? declaration) => declaration is not null && Templates.FormNames.ContainsKey(declaration);
	
	private static Token? GetDeclaredName(object declaration) => declaration switch
	{
		FieldNode field => field.Identifier,
		FunctionNode function => function.Identifier,
		GlobalNode global => global.Identifier,
		PropertyNode property => property.Identifier,
		RecordNode record => record.Identifier,
		EnumNode enumNode => enumNode.Identifier,
		TraitNode trait => trait.Identifier,
		EnumCaseNode enumCase => enumCase.Identifier,
		_ => null
	};
	
	private SpliceExpansion RejectSplice(IExpressionNode source, string message)
	{
		Diagnostics.Add(new(DiagnosticSeverity.Error, source.SourceLocation, message));
		return new([], message);
	}
	
	private SpliceExpansion DescribeSplice(ResolutionContext context, IExpressionNode source)
	{
		if (context.FindSplicedFunction(source) is not var (function, offset))
			return RejectSplice(source, $"Cannot splice '{source.SourceLocation.GetText()}'");
		
		if (function.Signature.IsVariadic || function.Signature.HasVariadicParameter)
			return RejectSplice(source, "Cannot splice the parameters of variadic functions");
		
		return new(
			[
				..function.Symbol.Parameters.Skip(offset)
					.Select(static parameter => new SplicedParameter(parameter.Name))
			],
			null);
	}
	
	private SpliceExpansion DescribeTypeSplice(ResolutionContext context, IExpressionNode source) =>
		context.FindSplicedTypeParameters(source) is { } parameters
			? new([
				..parameters.Select(static parameter => new SplicedParameter(parameter.Name, parameter.Keywords,
					parameter.IsValue))
			], null)
			: RejectSplice(source, $"Cannot splice '{source.SourceLocation.GetText()}'");
	
	private static TemplateNode? ParseCopy(FileParser parser, TemplateNode template, TemplateOutput output)
	{
		if (output.InRequirements)
			return parser.ParseRequirementTemplateAt(template.Start);
		
		return output.AtTopLevel
			? parser.ParseTopLevelTemplateAt(template.Start)
			: parser.ParseTemplateAt(template.Start, output.MatchedType, output.InEnum);
	}
	
	private string? ComputeName(Token token, ResolutionContext context)
	{
		var index = 0;
		var expression = new ExpressionParser([token, new(TokenType.EndOfFile, token.SourceLocation)]).Parse(ref index);
		if (EvaluateConstant(expression, context, NativeSymbols.Str) is not StringConstant name)
			return null;
		
		var scanned = new Scanner(new StringSource(name.Text, "")).ScanToken(0);
		if (scanned.Token.Type == TokenType.Identifier && scanned.Token.Text == name.Text && !scanned.Token.IsDiscard)
			return name.Text;
		
		Diagnostics.Add(new(DiagnosticSeverity.Error, token.SourceLocation, $"'{name.Text}' is not a valid name"));
		return null;
	}
	
	private void ResolveTemplateHeaders(ImmutableArray<IDeclarationNode> written)
	{
		var previous = Diagnostics.Redirect([]);
		try
		{
			foreach (var template in written.OfType<TemplateNode>())
				ResolveTemplateHeader(template);
		}
		finally
		{
			Diagnostics.Redirect(previous);
		}
	}
	
	private void ResolveTemplateHeader(TemplateNode template)
	{
		var context = CurrentResolutionContext;
		if (template.Condition is { } condition)
			VisitNode(condition, NativeSymbols.Bool);
		else if (VisitNode(template.Source!, null) is ResolvedTypeOfExpressionNode { Type: MetadataListType list })
		{
			var loop = new MetadataLoop(list, template.Binding!.Value.Text)
			{
				View = ViewFields(list.Described)
			};
			
			if (loop.BindsType)
			{
				RecordName?.Invoke(template.Binding.Value, loop.ItemType);
				context = context with
				{
					ScopedTypes = [..context.ScopedTypes.IsDefault ? [] : context.ScopedTypes, loop.ItemType]
				};
			}
			else
			{
				_fieldTypeLoops[loop.ItemType] = loop;
				var variable = new LocalVariableSymbol(template.Binding.Value, _typePool.CreateLoopVariableType(loop),
					false) { IsLoopBinding = true };
				
				context = context with { LocalScope = CurrentScope.With(variable) };
			}
		}
		
		_resolutionContexts.Push(context);
		foreach (var nested in template.Members.OfType<TemplateNode>())
			ResolveTemplateHeader(nested);
		
		_resolutionContexts.Pop();
	}
	
	private MetadataLoop? GetTemplateLoop(TemplateNode template, ResolutionContext context, TemplateBinding outer)
	{
		if (_templateLoops.TryGetValue(template, out var cached))
			return cached;
		
		_resolutionContexts.Push(context with { Template = TemplateScope.Of(outer.Generic) });
		try
		{
			var source = VisitNode(template.Source!, null);
			if (source is not ResolvedTypeOfExpressionNode { Type: MetadataListType list })
			{
				if (!IsInvalid(source))
					Diagnostics.Add(new(DiagnosticSeverity.Error, template.Source!.SourceLocation,
						$"Cannot generate {DescribeGenerated(template)} from type '{source.Type.Name}'"));
				
				return _templateLoops[template] = null;
			}
			
			if (DependsOnSelf(template, source))
				return _templateLoops[template] = null;
			
			var loop = new MetadataLoop(list, template.Binding!.Value.Text) { View = ViewFields(list.Described) };
			_fieldTypeLoops[loop.ItemType] = loop;
			return _templateLoops[template] = loop;
		}
		finally
		{
			_resolutionContexts.Pop();
		}
	}
	
	private IResolvedExpressionNode GetTemplateCondition(TemplateNode template, ResolutionContext context,
		TemplateBinding outer)
	{
		var syntax = template.Condition!;
		if (_templateConditions.TryGetValue(syntax, out var condition))
			return condition;
		
		_resolutionContexts.Push(context with { Template = TemplateScope.Of(outer.Generic) });
		condition = VisitNode(syntax, NativeSymbols.Bool);
		if (DependsOnSelf(template, condition))
			condition = new ResolvedInvalidExpressionNode(syntax, NativeSymbols.Bool);
		
		_resolutionContexts.Pop();
		return _templateConditions[syntax] = condition;
	}
	
	private bool DependsOnSelf(TemplateNode template, IResolvedExpressionNode header)
	{
		if (CurrentResolutionContext.Trait is not { } trait || !DependsOn(header, trait.Self))
			return false;
		
		Diagnostics.Add(new(DiagnosticSeverity.Error, header.Syntax.SourceLocation,
			$"Cannot generate {DescribeGenerated(template)} from 'Self'"));
		
		return true;
	}
	
	private static bool DependsOn(IResolvedExpressionNode node, TypeParameterSymbol parameter) =>
		GetMentionedTypes(node).Any(type => type is not null && Mentions(GetDescribed(type), parameter)) ||
		ConstantEvaluator.GetOperands(node).Any(operand => DependsOn(operand, parameter));
	
	private static IEnumerable<TypeSymbol?> GetMentionedTypes(IResolvedExpressionNode node) => node switch
	{
		ResolvedMetadataExpressionNode metadata => [metadata.Type, metadata.Described, metadata.Tested],
		ResolvedIsExpressionNode test =>
		[
			test.Pattern.TestedType, test.Pattern.AttributeOwner, test.Pattern.PairLoop?.Described,
			test.Pattern.PairLoop?.Pairing!.Source.Described
		],
		ResolvedSizeOfExpressionNode size => [size.Target],
		ResolvedAlignOfExpressionNode alignment => [alignment.Target],
		_ => [node.Type]
	};
	
	private static TypeSymbol GetDescribed(TypeSymbol type) => type switch
	{
		TypeInfoType info => info.Described,
		MetadataListType list => list.Described,
		LoopItemType item => item.Loop.Described,
		_ => type
	};
	
	private bool? EvaluateCondition(TemplateNode template, ResolutionContext context, TemplateBinding outer)
	{
		var condition = GetTemplateCondition(template, context, outer);
		if (IsInvalid(condition))
			return null;
		
		return _evaluator.InCopy(outer, () =>
		{
			var error = _evaluator.FindConstantError(condition);
			if (error is null)
				switch (_evaluator.EvaluateRequired(condition))
				{
					case BoolConstant { Value: var value }:
						return value;
					
					case null when !outer.IsOpenInstance:
						error = new(DiagnosticSeverity.Error, condition.Syntax.SourceLocation,
							"The condition must be a constant");
						
						break;
				}
			
			if (error is not null)
				Diagnostics.Add(error);
			
			return (bool?)null;
		});
	}
	
	private TemplateBinding BindCondition(IResolvedExpressionNode condition, TemplateBinding outer, bool holds)
	{
		var tests = FindHeldTests(condition, holds).ToList();
		return outer.With(condition, holds,
			holds ? [..GetTrueBindings(condition), ..tests.SelectMany(static test => GetDeclaredTypes(test))] : [],
			tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(static test => test.Kind == MetadataKind.ArgumentIsValue)
				.Select(static test => test.Loop!.ItemType),
			tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(static test => test.Kind == MetadataKind.FunctionHasResult)
				.Select(static test => test.Loop!.ResultType),
			tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(NarrowsType)
				.Select(static test => (NarrowedOrigin(test), test.Tested!))
				.Concat(FindSameTypes(tests)),
			FindLengthFacts(condition, holds), FindConformances(tests),
			FindPairLoops(tests).Select(loop =>
				(loop, _typePool.FindPairedItem(loop, outer.Items, outer.Substitution)?.Item)));
	}
	
	private LocalVariableSymbol? GetTemplateIndex(MetadataLoop loop, TemplateNode template, ResolutionContext context)
	{
		if (template.Index is not { } index)
			return null;
		
		if (_templateIndexes.TryGetValue(loop, out var existing))
			return existing;
		
		_resolutionContexts.Push(context);
		try
		{
			return _templateIndexes[loop] = ResolveLoopIndex(index, loop);
		}
		finally
		{
			_resolutionContexts.Pop();
		}
	}
	
	private List<MetadataItem> FindTemplateItems(MetadataLoop loop, TemplateBinding outer) =>
		_typePool.FindItems(loop, _typePool.Substitute(loop.Described, outer.Substitution), outer.Items);
	
	private static string DescribeGenerated(TemplateNode template) =>
		template.IsRequirement ? "requirements" : "declarations";
	
	private Symbol GetTemplateName(MetadataLoop loop, Token binding)
	{
		if (_templateNames.TryGetValue(loop, out var existing))
			return existing;
		
		Symbol symbol = loop.BindsType
			? loop.ItemType
			: new LocalVariableSymbol(binding, _typePool.CreateLoopVariableType(loop), false) { IsLoopBinding = true };
		
		return _templateNames[loop] = symbol;
	}
}