using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedAtomicExpressionNode node)
	{
		if (node.Access is not (AtomicAccess.Load or AtomicAccess.Fence) && FindAtomicWriteError(node) is { } error)
			Diagnostics.Add(error);
		
		if (node.Pointer is { } pointer)
			VisitNode(pointer);
		
		if (node.Expected is { } expected)
			VisitNode(expected);
		
		if (node.Value is { } value)
			VisitNode(value);
	}
	
	private Diagnostic? FindAtomicWriteError(ResolvedAtomicExpressionNode node)
	{
		if (node is not { Pointer: { } pointer, Syntax: AtomicExpressionNode { Place: { } place } })
			return null;
		
		if (pointer is ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpAt, Operand: var target } &&
		    pointer.Syntax == place)
			return FindWriteError(target, false);
		
		return pointer.Type is PointerType { IsReadOnly: true }
			? WriteError(place, "Cannot write through read-only pointers")
			: null;
	}
}