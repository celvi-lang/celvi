using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedMutArgumentExpressionNode node)
	{
		RecordWritable(node.Place);
		
		if (FindMutPlaceError(node.Place) is { } error)
			Diagnostics.Add(node.OnlyMutOperator is { } name
				? new(DiagnosticSeverity.Error, error.SourceLocation,
					$"'{node.Place.Type.Name}' has no read-only '{name}'")
				: error);
		
		VisitNode(node.Place);
	}
	
	public void Visit(ResolvedAccessExpressionNode node) => VisitNode(node.Target);
	
	internal static bool IsLValue(IResolvedExpressionNode expression) => expression switch
	{
		ResolvedVarExpressionNode => true,
		ResolvedGlobalExpressionNode => true,
		ResolvedAccessExpressionNode { Member: FieldSymbol } e => IsLValue(e.Target),
		ResolvedIndexerExpressionNode { Target.Type: StringType } => true,
		ResolvedIndexerExpressionNode e => IsLValue(e.Target),
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar } => true,
		ResolvedAssignmentExpressionNode e => IsLValue(e.Left),
		ResolvedHeldExpressionNode e => IsLValue(e.Value),
		ResolvedConversionExpressionNode { Source.Type: FunctionType { Shared: { } shared } } e when
			e.Type == shared => IsLValue(e.Source),
		_ => false
	};
	
	internal static bool IsConstantPlace(IResolvedExpressionNode place) => place switch
	{
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { IsConstant: true } } => true,
		ResolvedGlobalExpressionNode { Symbol.IsConstant: true } => true,
		ResolvedAccessExpressionNode { Member: FieldSymbol } n => IsConstantPlace(n.Target),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } n => IsConstantPlace(n.Target),
		_ => false
	};
	
	internal static bool IsGetterCall(IResolvedExpressionNode node) => node is ResolvedFunctionCallExpressionNode
	{
		Function.Symbol: { Property.Getter: FunctionAccessor { Function: var getter } } function
	} && getter == function;
	
	internal static string DescribeUnstored(IResolvedExpressionNode place) =>
		IsGetterCall(place) ? "properties" : "unstored values";
	
	private static bool IsThroughPointer(IResolvedExpressionNode place) => place switch
	{
		ResolvedAccessExpressionNode n => IsThroughPointer(n.Target),
		ResolvedIndexerExpressionNode n => IsThroughPointer(n.Target),
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar } n => n.Operand is not ResolvedVarExpressionNode
		{
			Symbol: ParameterSymbol { Mode: ParameterMode.Mut } or LocalVariableSymbol { IsAlias: true }
		},
		_ => false
	};
	
	private static bool IsThroughReadOnlyPointer(IResolvedExpressionNode place) => place switch
	{
		ResolvedAccessExpressionNode { Member: FieldSymbol } n => IsThroughReadOnlyPointer(n.Target),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } n => IsThroughReadOnlyPointer(n.Target),
		ResolvedIndexerExpressionNode { Target.Type: PointerType { IsReadOnly: true } } => true,
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar, Operand.Type: var pointer } =>
			pointer is PointerType { IsReadOnly: true },
		_ => false
	};
	
	private static TypeSymbol? FindIndexedString(IResolvedExpressionNode place) =>
		place is ResolvedIndexerExpressionNode { Target.Type: StringType type } ? type : null;
	
	private static GlobalSymbol? FindGlobal(IResolvedExpressionNode place) => place switch
	{
		ResolvedGlobalExpressionNode node => node.Symbol,
		ResolvedAccessExpressionNode { Member: FieldSymbol } node => FindGlobal(node.Target),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } node => FindGlobal(node.Target),
		_ => null
	};
	
	private static string DescribeGlobals(GlobalSymbol global) =>
		$"{(global.ContainingType is null ? "module" : "static")} {(global.IsMutable ? "variables" : "values")}";
	
	private void CheckMutPlace(IResolvedExpressionNode place)
	{
		place = SkipHeld(place);
		MarkChanged(place);
		ReportIfAny(FindMutPlaceError(place));
	}
	
	private Diagnostic? FindMutPlaceError(IResolvedExpressionNode place)
	{
		if (place is not ResolvedAssignmentExpressionNode && IsLValue(place) &&
		    ReportUnwritable(place) is { } unwritable)
			return unwritable;
		
		var message = place switch
		{
			ResolvedAssignmentExpressionNode assignment =>
				IsDeferredWrite(assignment) && FindImmutableBinding(assignment.Left) is { } deferred
					? $"Cannot modify {DescribeImmutable(deferred)}"
					: null,
			_ when KeptAddresses.FindRoot(place) is ResolvedTemporaryExpressionNode => null,
			_ when !IsLValue(place) => $"Cannot modify {DescribeUnstored(place)}",
			ResolvedUnaryOpExpressionNode
				{
					Operand: ResolvedMetadataExpressionNode { Type: PointerType { IsReadOnly: true } }
				} => $"Cannot change '{place.Syntax.SourceLocation.GetText().ToString()}'",
			_ when IsThroughReadOnlyPointer(place) => "Cannot write through read-only pointers",
			_ when FindIndexedString(place) is { } text => $"Cannot modify through '{text.Name}'",
			_ when FindImmutableBinding(place) is { } binding => $"Cannot modify {DescribeImmutable(binding)}",
			_ => null
		};
		
		return message is null ? null : new Diagnostic(DiagnosticSeverity.Error, place.Syntax.SourceLocation, message);
	}
	
	private Diagnostic? ReportUnwritable(IResolvedExpressionNode place) => place switch
	{
		ResolvedAccessExpressionNode { Member: LoopFieldSymbol { IsWritable: false } } or
			ResolvedUnaryOpExpressionNode
			{
				Operand: ResolvedMetadataExpressionNode { Type: PointerType { IsReadOnly: true } }
			} =>
			new Diagnostic(DiagnosticSeverity.Error, place.Syntax.SourceLocation,
				$"Cannot change '{place.Syntax.SourceLocation.GetText().ToString()}'"),
		ResolvedAccessExpressionNode { Member: FieldSymbol field } node =>
			ReportUnwritable(node.Target.Type, field, GetMemberLocation(node.Syntax)) ?? ReportUnwritable(node.Target),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } node => ReportUnwritable(node.Target),
		ResolvedGlobalExpressionNode { Symbol: { ContainingType: { } owner } global } node =>
			modules.IsAccessible(owner, global.WriteVisibility, currentFile, currentType)
				? null
				: DiagnosticReporter.ReportReadOnly(GetMemberLocation(node.Syntax), global.Name,
					global.WriteVisibility),
		_ => null
	};
	
	private Diagnostic? ReportUnwritable(TypeSymbol owner, FieldSymbol field, SourceLocation location)
	{
		if (!modules.IsAccessible(owner, field.Visibility, currentFile, currentType))
			return DiagnosticReporter.ReportHidden(location, field.Name, field.Visibility, true);
		
		return modules.IsAccessible(owner, field.WriteVisibility, currentFile, currentType)
			? null
			: DiagnosticReporter.ReportReadOnly(location, field.Name, field.WriteVisibility);
	}
	
	private static SourceLocation GetMemberLocation(IExpressionNode syntax) =>
		syntax is AccessExpressionNode access ? access.Member.SourceLocation : syntax.SourceLocation;
}