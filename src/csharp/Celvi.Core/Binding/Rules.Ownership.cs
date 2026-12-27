using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedOwnExpressionNode node)
	{
		var location = node.Value.Syntax.SourceLocation;
		var place = SkipAssignment(node.Value);
		if (!IsLValue(place))
			Diagnostics.Error(location, $"Cannot move {DescribeUnstored(place)}");
		else if (FindGlobal(place) is { } global)
			Diagnostics.Error(location, $"Cannot move {DescribeGlobals(global)}");
		else if (!typePool.IsCopy(node.Value.Type) && (FindLoopFieldOwner(place) ?? FindPlaceOwner(place)) is { } owner)
			Diagnostics.Error(location, $"Cannot move values out of '{owner.Name}'");
		else if (!typePool.IsCopy(node.Value.Type) && IsThroughReadOnlyPointer(place))
			Diagnostics.Error(location, "Cannot move through read-only pointers");
		else if (isInWhenCall && !typePool.IsCopy(node.Value.Type) && IsThroughPointer(place))
			Diagnostics.Error(location, "Cannot move through pointers in calls to 'when' functions");
		else if (!typePool.IsCopy(node.Value.Type) && ReportUnwritable(place) is { } unwritable)
			Diagnostics.Add(unwritable);
		
		VisitNode(node.Value);
	}
	
	private void VisitConsumed(IResolvedExpressionNode value)
	{
		VisitNode(value);
		CheckConsumed(value);
	}
	
	private void VisitConsumed(IEnumerable<IResolvedExpressionNode> values)
	{
		foreach (var value in values)
			VisitConsumed(value);
	}
	
	private void CheckConsumed(IResolvedExpressionNode value)
	{
		value = SkipHeld(value);
		ReportRedundantOwn(value);
		var place = SkipAssignment(value);
		if (value is ResolvedOwnExpressionNode || !IsLValue(place) || typePool.IsCopy(value.Type))
			return;
		
		if (FindGlobal(place) is { } global)
			Diagnostics.Error(value.Syntax.SourceLocation, $"Cannot move {DescribeGlobals(global)}");
		else if ((FindLoopFieldOwner(place) ?? FindPlaceOwner(place)) is { } owner)
			Diagnostics.Error(value.Syntax.SourceLocation, $"Cannot move values out of '{owner.Name}'");
		else if (IsThroughPointer(place))
			Diagnostics.Error(value.Syntax.SourceLocation, $"Cannot move '{value.Type.Name}' values implicitly");
		else if (ReportUnwritable(place) is { } unwritable)
			Diagnostics.Add(unwritable);
	}
	
	private void ReportRedundantOwn(IResolvedExpressionNode value)
	{
		if (value is ResolvedOwnExpressionNode { Syntax: OwnExpressionNode syntax } owned &&
		    IsOwnedLocally(owned.Value))
			Diagnostics.Add(DiagnosticFix.Redundant(syntax.Keyword.SourceLocation));
	}
	
	private static bool IsOwnedLocally(IResolvedExpressionNode place) => place switch
	{
		ResolvedAccessExpressionNode { Member: FieldSymbol } node =>
			node.Target.Type is not RecordSymbol { HasDestructor: true } && IsOwnedLocally(node.Target),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } node => IsOwnedLocally(node.Target),
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { IsAlias: false } } or
			ResolvedVarExpressionNode { Symbol: ParameterSymbol { Mode: ParameterMode.Value } } => true,
		_ => false
	};
	
	private static TypeSymbol? FindLoopFieldOwner(IResolvedExpressionNode place) =>
		place is ResolvedAccessExpressionNode { Member: LoopFieldSymbol, Target: var target } &&
		!IsThroughPointer(target)
			? target.Type
			: null;
	
	private static TypeSymbol? FindPlaceOwner(IResolvedExpressionNode place) => place switch
	{
		ResolvedAccessExpressionNode n => FindPlaceOwner(n.Target),
		ResolvedIndexerExpressionNode n => FindPlaceOwner(n.Target),
		ResolvedUnaryOpExpressionNode
		{
			Operand: ResolvedFunctionCallExpressionNode { PlaceOperator: not null } call
		} => call.Function.Signature.GetDeclaredType(0),
		_ => null
	};
	
	private static IResolvedExpressionNode SkipAssignment(IResolvedExpressionNode value) =>
		value is ResolvedAssignmentExpressionNode assignment ? assignment.Left : value;
	
	private static IResolvedExpressionNode SkipHeld(IResolvedExpressionNode node) =>
		node is ResolvedHeldExpressionNode held ? held.Value : node;
}