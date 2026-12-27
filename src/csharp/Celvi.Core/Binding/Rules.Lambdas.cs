using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedClosureExpressionNode node)
	{
		foreach (var capture in node.Captures)
		{
			if (!typePool.IsCopy(capture.Type) && capture is not ResolvedVarExpressionNode
			    {
				    Symbol: LocalVariableSymbol or ParameterSymbol { Mode: ParameterMode.Value }
			    })
				Diagnostics.Error(capture.Syntax.SourceLocation, $"Cannot copy '{capture.Type.Name}'");
		}
	}
}