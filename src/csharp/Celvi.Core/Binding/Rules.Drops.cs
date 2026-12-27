using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedDropStatementNode node)
	{
		var target = node.Target;
		if (!IsThroughPointer(target) || FindPlaceOwner(target) is not null)
			Diagnostics.Error(target.Syntax.SourceLocation, "Cannot use 'drop' except through pointers");
		else if (IsThroughReadOnlyPointer(target))
			Diagnostics.Error(target.Syntax.SourceLocation, "Cannot move through read-only pointers");
		else if (target.Type is not DynType && !typePool.NeedsDrop(target.Type))
			Diagnostics.Error(target.Syntax.SourceLocation, $"'{target.Type.Name}' has no destructor");
		
		VisitNode(target);
	}
}