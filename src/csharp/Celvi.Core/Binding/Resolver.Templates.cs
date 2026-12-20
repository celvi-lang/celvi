using System.Collections.Immutable;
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
		
		return binding;
	}
	
	private object GetItemKey(MetadataItem item)
	{
		var key = item.Declaration ?? item.Field?.Node ?? (object?)item.Case?.Node ?? GetDeclaration(item.Type);
		if (key is null)
			return item.Index;
		
		return Templates.Origins.TryGetValue(key, out var origin) ? origin : key;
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
				break;
			
			case EnumNode enumNode:
				enumNode.Members = [..enumNode.WrittenMembers.Where(static member => member is not TemplateNode)];
				enumNode.Cases = enumNode.WrittenCases;
				break;
			
			case TraitNode trait:
				trait.Members = [..trait.WrittenMembers.Where(static member => member is not TemplateNode)];
				trait.Requirements.Traits = trait.Requirements.WrittenTraits;
				break;
			
			case ImplNode impl:
				impl.Members = [..impl.WrittenMembers.Where(static member => member is not TemplateNode)];
				break;
		}
	}
	
	public void ExpandTemplates(IDeclarationNode owner, ResolutionContext context)
	{
		var previous = Diagnostics.Redirect(Expansion.Diagnostics);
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
				record.Members = ExpandList(record.WrittenMembers, written, context, names, outer,
					new([], [], null, false));
				
				break;
			
			case EnumNode enumNode:
				var output = new TemplateOutput([], [..enumNode.WrittenCases], enumNode.MatchedType, true);
				enumNode.Members = ExpandList(enumNode.WrittenMembers, written, context, names, outer, output);
				enumNode.Cases = [..output.Cases];
				break;
			
			case TraitNode trait:
				trait.Members = ExpandList(trait.WrittenMembers, written, context, names, outer,
					new([], [], null, false));
				
				var requirements = new TemplateOutput([], [], null, false) { InRequirements = true };
				var identities = ((TraitNode)identity).RequirementTemplates;
				for (var k = 0; k < trait.RequirementTemplates.Length; k++)
					Expand(trait.RequirementTemplates[k], identities[k], context, names, outer, requirements);
				
				trait.Requirements.Traits = [..trait.Requirements.WrittenTraits, ..requirements.Traits];
				break;
			
			case ImplNode impl:
				var implContext = context.ContainingType is null
					? context with { ContainingType = context.ResolveType(impl.Target) }
					: context;
				
				impl.Members = ExpandList(impl.WrittenMembers, written, implContext, names, outer,
					new([], [], null, false));
				
				break;
		}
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
	}
	
	private void Expand(TemplateNode template, TemplateNode identity, ResolutionContext context,
		TemplateBinding names, ImmutableArray<TemplateChoice> outer, TemplateOutput output)
	{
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
		
		var parser = new FileParser(tokens.ToImmutable(), template.FileName, template.FullPath, template.Flags);
		var copy = ParseCopy(parser, template, output);
		if (template.IsElse)
			copy = copy?.Else;
		
		if (copy is null)
			return;
		
		var position = 0;
		foreach (var trait in copy.Traits)
		{
			output.Traits.Add(trait);
			Expansion.Add(trait, choices, expandingOwner!, position++);
		}
		
		for (var j = 0; j < copy.Members.Length; j++)
		{
			var member = copy.Members[j];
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
		
		foreach (var enumCase in copy.Cases)
		{
			output.Cases.Add(enumCase);
			Expansion.Add(enumCase, choices, expandingOwner!, position++);
		}
	}
	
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
			
			if (loop.Kind is MetadataListKind.Types or MetadataListKind.TypeArguments)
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
		ResolvedIsExpressionNode test => [test.Pattern.TestedType, test.Pattern.AttributeOwner],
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
			if (_evaluator.FindConstantError(condition) is not { } error)
				return _evaluator.EvaluateRequired(condition) is BoolConstant { Value: var value } ? value : null;
			
			Diagnostics.Add(error);
			return (bool?)null;
		});
	}
	
	private static TemplateBinding BindCondition(IResolvedExpressionNode condition, TemplateBinding outer, bool holds)
	{
		var tests = FindHeldTests(condition, holds).ToList();
		return outer.With(condition, holds,
			holds ? [..GetTrueBindings(condition), ..tests.SelectMany(static test => GetDeclaredTypes(test))] : [],
			tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(static test => test.Kind == MetadataKind.ArgumentIsValue)
				.Select(static test => test.Loop!.ItemType));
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
		
		Symbol symbol = loop.Kind is MetadataListKind.Types or MetadataListKind.TypeArguments
			? loop.ItemType
			: new LocalVariableSymbol(binding, _typePool.CreateLoopVariableType(loop), false) { IsLoopBinding = true };
		
		return _templateNames[loop] = symbol;
	}
}