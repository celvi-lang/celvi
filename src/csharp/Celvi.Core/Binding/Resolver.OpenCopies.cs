using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Syntax;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private OpenCopy? checkedCopy;
	
	private void AddOpenRoot(TemplateNode template, ResolutionContext context, ImmutableArray<TemplateChoice> outer)
	{
		if (outer.All(static choice => !choice.Template.IsLoop))
			Expansion.OpenRoots.Add(new(template, context.File.Syntax, expandingOwner!, outer));
	}
	
	public List<OpenCopy> CreateOpenCopies()
	{
		var copies = new List<OpenCopy>();
		foreach (var root in Templates.OpenRoots)
			AddOpenCopy(root.Root, root, copies);
		
		return copies;
	}
	
	private void AddOpenCopy(TemplateNode template, OpenCopy outer, List<OpenCopy> copies)
	{
		var tokens = template.SourceTokens.ToBuilder();
		foreach (var index in template.NameIndexes)
			tokens[index] = new(TokenType.Identifier, tokens[index].SourceLocation, tokens[index].Text);
		
		var locals = TakeLocalNames(template, tokens);
		var parser = new FileParser(tokens.ToImmutable(), template.FileName, template.FullPath, template.Flags)
		{
			ExpandSplice = static _ => new([], null, true),
			ExpandTypeSplice = static _ => new([], null, true)
		};
		
		var parsed = ParseCopy(parser, template,
			new([], [], (outer.Owner as EnumNode)?.MatchedType, outer.Owner is EnumNode)
			{
				InRequirements = template.IsRequirement,
				AtTopLevel = outer.Owner is FileNode
			});
		
		if ((template.IsElse ? parsed?.Else : parsed) is not { } found)
			return;
		
		var copy = new OpenCopy(outer.Root, outer.File, outer.Owner, outer.Choices.Add(new(template, null, null)))
		{
			Members = [..found.Members.Where(static member => member is not TemplateNode)],
			Cases = found.Cases,
			Traits = found.Traits
		};
		
		copies.Add(copy);
		foreach (var declaration in copy.Declarations)
			Register(declaration, copy, locals);
		
		for (var i = 0; i < found.Members.Length; i++)
		{
			var nested = found.Members[i] is TemplateNode
				? copy
				: new(copy.Root, copy.File, found.Members[i], copy.Choices);
			
			foreach (var branch in GetWrittenTemplates(template.Members[i])
				         .SelectMany(static written => (TemplateNode?[])[written, written.Else]).OfType<TemplateNode>())
				AddOpenCopy(branch, nested, copies);
		}
	}
	
	private void Register(object declaration, OpenCopy copy, Dictionary<SourceLocation, Token> locals)
	{
		Templates.OpenCopies[declaration] = copy;
		Templates.Choices[declaration] = copy.Choices;
		Templates.Owners[declaration] = copy.Owner;
		if (GetDeclaredName(declaration) is not { } name)
			return;
		
		var local = locals.GetValueOrDefault(name.SourceLocation, name);
		if (local == name && copy.Owner is RecordNode or EnumNode or ImplNode && declaration is not FieldNode)
			return;
		
		Templates.Locals.Add((copy.Choices, declaration, local));
		if (copy.Owner is RecordNode && declaration is FieldNode or FunctionNode ||
		    copy.Owner is TraitNode && declaration is FunctionNode)
			Templates.FormNames[declaration] = name;
		
		if (copy.Choices.Any(static choice => choice.Template.IsLoop))
			_localMembers.Find(member => member.Name.SourceLocation == local.SourceLocation)?.Forms.Add(declaration);
	}
	
	public ResolvedFileNode Resolve(OpenCopy copy)
	{
		checkedCopy = copy;
		try
		{
			return Resolve(copy.File);
		}
		finally
		{
			checkedCopy = null;
		}
	}
	
	private IEnumerable<IDeclarationNode> GetChecked(IDeclarationNode owner, IEnumerable<IDeclarationNode> members)
	{
		if (checkedCopy is not { } copy)
			return members;
		
		if (copy.Owner == owner)
			return copy.Members.Where(member => owner is not RecordNode || member is not FieldNode);
		
		return owner is FileNode ? [copy.Owner] : members;
	}
}