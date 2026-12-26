using System.Collections.Immutable;
using Celvi.Core.Syntax;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private static readonly object _standIn = new();
	
	public static Dictionary<object, TemplateNode> AddStandIns(TemplateTable table)
	{
		var added = new Dictionary<object, TemplateNode>(ReferenceEqualityComparer.Instance);
		foreach (var (owner, templates) in table.StandIns)
		{
			var used = new HashSet<string>();
			foreach (var template in templates.OrderBy(static template => template.SourceLocation.Range.Start))
				AddStandIn(owner, template, template, [], table, used, added);
		}
		
		return added;
	}
	
	public static Action PreserveMembers(IDeclarationNode owner)
	{
		switch (owner)
		{
			case FileNode file:
				var declarations = file.Declarations;
				return () => file.Declarations = declarations;
			
			case RecordNode record:
				var (recordMembers, recordForms) = (record.Members, record.Forms);
				return () => (record.Members, record.Forms) = (recordMembers, recordForms);
			
			case EnumNode enumNode:
				var (enumMembers, cases, caseForms) = (enumNode.Members, enumNode.Cases, enumNode.CaseForms);
				return () => (enumNode.Members, enumNode.Cases, enumNode.CaseForms) = (enumMembers, cases, caseForms);
			
			case TraitNode trait:
				var (traitMembers, traitForms, traits, requirementForms) =
					(trait.Members, trait.Forms, trait.Requirements.Traits, trait.RequirementForms);
				
				return () => (trait.Members, trait.Forms, trait.Requirements.Traits, trait.RequirementForms) =
					(traitMembers, traitForms, traits, requirementForms);
			
			case ImplNode impl:
				var (implMembers, implForms) = (impl.Members, impl.Forms);
				return () => (impl.Members, impl.Forms) = (implMembers, implForms);
			
			default:
				return static () => { };
		}
	}
	
	private static void AddStandIn(IDeclarationNode owner, TemplateNode template, TemplateNode identity,
		ImmutableArray<TemplateChoice> outer, TemplateTable table, HashSet<string> used,
		Dictionary<object, TemplateNode> added)
	{
		if (ParseStandIn(owner, template, used, out var fixedNames, out var locals) is not var (parsed, copy))
			return;
		
		var choices = outer.Add(new(identity, identity.IsLoop ? null : _standIn, null));
		var root = choices[0].Template;
		for (var j = 0; j < copy?.Members.Length; j++)
		{
			var member = copy.Members[j];
			if (member is TemplateNode nested)
			{
				AddStandIn(owner, nested, (TemplateNode)identity.Members[j], choices, table, used, added);
				continue;
			}
			
			PlaceStandIn(owner, member, choices, table);
			added[member] = root;
			AddLocal(member, choices, fixedNames, locals, table);
			if (owner is not FileNode || !HasTemplates(member))
				continue;
			
			var nestedUsed = new HashSet<string>();
			var written = GetWrittenTemplates(identity.Members[j]).ToList();
			var copied = GetWrittenTemplates(member).ToList();
			for (var k = 0; k < copied.Count; k++)
				AddStandIn(member, copied[k], written[k], choices, table, nestedUsed, added);
		}
		
		foreach (var enumCase in copy?.Cases ?? [])
		{
			((EnumNode)owner).Cases = ((EnumNode)owner).Cases.Add(enumCase);
			table.Choices[enumCase] = choices;
			table.Owners[enumCase] = owner;
			added[enumCase] = root;
			AddLocal(enumCase, choices, fixedNames, locals, table);
		}
		
		if (copy is { Traits: [_, ..] traits } && owner is TraitNode trait)
		{
			trait.Requirements.Traits = trait.Requirements.Traits.AddRange(traits);
			foreach (var requirement in traits)
			{
				table.Choices[requirement] = choices;
				table.Owners[requirement] = owner;
				added[requirement] = root;
			}
		}
		
		if (!template.IsElse && template.Else is { } elseBranch && copy == parsed)
			AddStandIn(owner, elseBranch, identity.Else!, outer, table, used, added);
	}
	
	private static (TemplateNode Parsed, TemplateNode? Copy)? ParseStandIn(IDeclarationNode owner,
		TemplateNode template, HashSet<string> used, out Dictionary<SourceLocation, Token> fixedNames,
		out Dictionary<SourceLocation, Token> locals)
	{
		var tokens = template.SourceTokens.ToBuilder();
		var computed = new HashSet<SourceLocation>();
		foreach (var index in template.NameIndexes)
		{
			if (tokens[index].Type != TokenType.StringLiteral)
				computed.Add(tokens[index].SourceLocation);
			
			tokens[index] = new(TokenType.Identifier, tokens[index].SourceLocation, tokens[index].Text);
		}
		
		locals = TakeLocalNames(template, tokens);
		fixedNames = [];
		var first = ParseStandInTokens(owner, template, tokens);
		var copy = template.IsElse ? first?.Else : first;
		if (copy is null)
			return null;
		
		var renames = new Dictionary<SourceLocation, string>();
		foreach (var name in copy.Members.Where(static member => member is not TemplateNode)
			         .Concat<object>(copy.Cases).Select(GetDeclaredName).OfType<Token>())
		{
			var text = computed.Contains(name.SourceLocation) ? name.Text : name.Text + "'";
			while (!used.Add(text))
				text += "'";
			
			renames[name.SourceLocation] = text;
			if (!computed.Contains(name.SourceLocation))
				fixedNames[name.SourceLocation] = name;
		}
		
		for (var k = 0; k < tokens.Count; k++)
		{
			if (renames.TryGetValue(tokens[k].SourceLocation, out var renamed))
				tokens[k] = new(TokenType.Identifier, tokens[k].SourceLocation, renamed);
		}
		
		var parsed = ParseStandInTokens(owner, template, tokens);
		return parsed is null ? null : (parsed, template.IsElse ? parsed.Else : parsed);
	}
	
	private static TemplateNode? ParseStandInTokens(IDeclarationNode owner, TemplateNode template,
		ImmutableArray<Token>.Builder tokens)
	{
		var parser = new FileParser(tokens.ToImmutable(), template.FileName, template.FullPath, template.Flags)
		{
			ExpandSplice = static _ => new([], null, true),
			ExpandTypeSplice = static _ => new([], null, true)
		};
		
		var output = new TemplateOutput([], [], (owner as EnumNode)?.MatchedType, owner is EnumNode)
		{
			InRequirements = template.IsRequirement,
			AtTopLevel = owner is FileNode
		};
		
		return ParseCopy(parser, template, output);
	}
	
	private static void PlaceStandIn(IDeclarationNode owner, IDeclarationNode member,
		ImmutableArray<TemplateChoice> choices, TemplateTable table)
	{
		table.Choices[member] = choices;
		table.Owners[member] = owner;
		table.StandInDeclarations.Add(member);
		switch (owner)
		{
			case FileNode file:
				file.Declarations = file.Declarations.Add(member);
				break;
			
			case RecordNode record when member is FieldNode or FunctionNode:
				record.Forms = record.Forms.Add(member);
				table.FormNames[member] = GetDeclaredName(member)!.Value;
				break;
			
			case RecordNode record:
				record.Members = record.Members.Add(member);
				break;
			
			case EnumNode enumNode:
				enumNode.Members = enumNode.Members.Add(member);
				break;
			
			case TraitNode trait when member is FunctionNode:
				trait.Forms = trait.Forms.Add(member);
				table.FormNames[member] = GetDeclaredName(member)!.Value;
				break;
			
			case TraitNode trait:
				trait.Members = trait.Members.Add(member);
				break;
			
			case ImplNode impl:
				impl.Members = impl.Members.Add(member);
				break;
		}
	}
	
	private static void AddLocal(object declaration, ImmutableArray<TemplateChoice> choices,
		Dictionary<SourceLocation, Token> fixedNames, Dictionary<SourceLocation, Token> locals, TemplateTable table)
	{
		if (GetDeclaredName(declaration) is not { } name)
			return;
		
		if (locals.TryGetValue(name.SourceLocation, out var local))
			table.Locals.Add((choices, declaration, local));
		else if (fixedNames.TryGetValue(name.SourceLocation, out var original))
			table.Locals.Add((choices, declaration, original));
	}
}