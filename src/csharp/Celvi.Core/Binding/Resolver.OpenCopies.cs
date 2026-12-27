using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private OpenCopy? checkedCopy;
	
	private void AddOpenRoot(TemplateNode? template, ResolutionContext context, TemplateBinding names,
		ImmutableArray<TemplateChoice> outer)
	{
		if (template is not null && outer.All(static choice => choice.Key is null))
			Expansion.OpenRoots.Add(new(context, names, expandingOwner!, outer.Add(new(template, null, null))));
	}
	
	public ImmutableArray<OpenCopy> CreateOpenCopies()
	{
		var roots = Templates.OpenRoots.ToList();
		Templates.OpenRoots.Clear();
		return [..roots.Select(root => InOwner(root.Owner, () => CreateOpenCopy(root)))];
	}
	
	private OpenCopy CreateOpenCopy(OpenRoot root)
	{
		var outer = Expansion;
		var expansion = Expansion = new();
		var previous = Diagnostics.Redirect(Templates.Diagnostics);
		var template = root.Choices[^1].Template;
		var context = root.Context with { Diagnostics = Diagnostics };
		var names = BindChoice(context, root.Choices[^1], root.Names);
		var output = CreateOutput(root.Owner, template);
		ExpandCopy(template, template, context with { Template = TemplateScope.Of(names) }, names, root.Choices,
			output);
		
		Diagnostics.Redirect(previous);
		var copy = new OpenCopy(root)
		{
			Members = [..output.Members],
			Cases = [..output.Cases],
			Traits = [..output.Traits]
		};
		
		foreach (var declaration in copy.Declarations)
			Register(declaration, copy);
		
		Expansion = outer;
		Keep(expansion);
		return copy;
	}
	
	private void Register(object declaration, OpenCopy copy)
	{
		Templates.OpenCopies[declaration] = copy;
		if (GetDeclaredName(declaration) is not { } name)
			return;
		
		if (Expansion.Locals.Find(entry => entry.Declaration == declaration) is not { Declaration: not null } local)
		{
			if (copy.Owner is RecordNode or EnumNode or ImplNode && declaration is not FieldNode)
				return;
			
			local = (copy.Choices, declaration, name);
			Expansion.Locals.Add(local);
		}
		
		if (copy.Owner is RecordNode && declaration is FieldNode or FunctionNode ||
		    copy.Owner is TraitNode && declaration is FunctionNode)
			Expansion.FormNames[declaration] = name;
		
		_localMembers.Find(member => member.Name.SourceLocation == local.Name.SourceLocation)?.Forms.Add(declaration);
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