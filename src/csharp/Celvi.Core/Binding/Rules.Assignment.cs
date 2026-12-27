using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedAssignmentExpressionNode node)
	{
		MarkChanged(node.Left);
		if (_returns.TryPeek(out var writer))
			_keptAddresses.RecordStore(writer.Function, node, currentDiagnostics);
		
		if (FindWriteError(node.Left, IsDeferredWrite(node)) is { } error)
			Diagnostics.Add(error);
		else if (node.IsOwnStore)
			CheckOwnStore(node);
		
		if (node.Op.Type is TokenType.OpSlashEqual or TokenType.OpPercentEqual)
			ReportIfAny(evaluator.FindZeroDivisor(node.Right));
		
		VisitNode(node.Left);
		VisitNode(node.Right);
		if (node.Operation is not null)
			return;
		
		CheckConsumed(node.Right);
	}
	
	private void CheckOwnStore(ResolvedAssignmentExpressionNode node)
	{
		var own = (OwnExpressionNode)((BinaryOpExpressionNode)node.Syntax).Left;
		if (node.Operation is not null)
			Diagnostics.Error(own.Keyword.SourceLocation, "Cannot use 'own' on compound assignments");
		else if (!IsThroughPointer(node.Left) || FindPlaceOwner(node.Left) is not null)
			Diagnostics.Error(own.SourceLocation, "Cannot assign with 'own' except through pointers");
		else if (node.Type is not InvalidType && !typePool.NeedsDrop(node.Type))
			Diagnostics.Add(DiagnosticFix.Redundant(own.Keyword.SourceLocation));
	}
	
	private Diagnostic? FindWriteError(IResolvedExpressionNode place, bool isDeferredWrite)
	{
		if (place is ResolvedAccessExpressionNode { Member: PropertySymbol { Setter: null } })
			return WriteError(place.Syntax, "Cannot reassign read-only properties");
		
		if (!IsLValue(place))
			return WriteError(place.Syntax, $"Cannot assign to {DescribeUnstored(place)}");
		
		if (ReportUnwritable(place) is { } unwritable)
			return unwritable;
		
		if (IsThroughReadOnlyPointer(place))
			return WriteError(place.Syntax, "Cannot write through read-only pointers");
		
		if (FindIndexedString(place) is { } text)
			return WriteError(place.Syntax, $"Cannot write through '{text.Name}'");
		
		return !isDeferredWrite && FindImmutableBinding(place) is { } binding
			? WriteError(place.Syntax, DescribeImmutableWrite(place, binding))
			: null;
	}
	
	private static Diagnostic WriteError(IExpressionNode place, string message) =>
		new(DiagnosticSeverity.Error, place.SourceLocation, message);
	
	private static VariableSymbol? FindImmutableBinding(IResolvedExpressionNode place) => place switch
	{
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { IsMutable: false } local } => local,
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedVarExpressionNode
			{
				Symbol: LocalVariableSymbol { IsAlias: true, IsMutBinding: false } local
			}
		} => local,
		ResolvedVarExpressionNode { Symbol: ParameterSymbol { Mode: ParameterMode.Imm } parameter } => parameter,
		ResolvedGlobalExpressionNode { Symbol: { IsMutable: false } global } => global,
		ResolvedAccessExpressionNode { Member: FieldSymbol } e => FindImmutableBinding(e.Target),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } e => FindImmutableBinding(e.Target),
		_ => null
	};
	
	private static bool IsDeferredWrite(ResolvedAssignmentExpressionNode node) =>
		node is { Left: ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { IsDeferred: true } } };
	
	private static string DescribeImmutableWrite(IResolvedExpressionNode place, VariableSymbol binding) =>
		binding switch
		{
			LocalVariableSymbol { IsDeferred: true } when place is not ResolvedVarExpressionNode =>
				"Cannot assign parts of values",
			_ => $"Cannot reassign {DescribeImmutable(binding)}"
		};
	
	private static string DescribeImmutable(VariableSymbol binding) => binding switch
	{
		LocalVariableSymbol { Captured: ParameterSymbol { Mode: ParameterMode.Mut } self } =>
			$"captured copies of '{self.Name}'",
		LocalVariableSymbol { Captured: { } captured } => DescribeImmutable(captured),
		LocalVariableSymbol { IsLoopBinding: true } => "read-only loop variables",
		LocalVariableSymbol { IsPatternBinding: true } => "read-only pattern bindings",
		ParameterSymbol => "read-only parameters",
		_ => "values"
	};
}