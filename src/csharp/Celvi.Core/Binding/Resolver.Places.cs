using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private static IResolvedExpressionNode AsPlace(IResolvedExpressionNode node) =>
		node is ResolvedFunctionCallExpressionNode { PlaceOperator: not null, Type: PointerType }
			? ReadThrough(node)
			: node;
	
	private static ResolvedUnaryOpExpressionNode ReadThrough(IResolvedExpressionNode pointer) =>
		new(pointer, new NativeImpl(TokenType.OpStar, ((PointerType)pointer.Type).BaseType), pointer.Syntax);
	
	private IResolvedExpressionNode ResolveDereference(TokenType opType, IResolvedExpressionNode operand,
		IExpressionNode node) => operand.Type switch
	{
		PointerType { BaseType: { } baseType } => baseType == NativeSymbols.Void
			? Error(node, "Cannot dereference untyped pointers")
			: ReadPointee(operand, new ResolvedUnaryOpExpressionNode(operand, new NativeImpl(opType, baseType), node)),
		var type when (FindDereference(type, ParameterMode.Value) ?? FindDereference(type, ParameterMode.Mut)) is
			{ } dereference => IsAmbiguousOperator(type, dereference)
				? Error(node, DescribeAmbiguousOperator("*", type))
				: AsPlace(CallOperator(operand, dereference, node, PlaceOperator.Dereference)),
		var type when GetOperators(type, TokenType.OpStar).Where(static method => method.HasReceiver).ToList() is
			{ Count: > 0 } hidden => Error(node, ReportHiddenMember(node.SourceLocation, "*", hidden)),
		_ => Error(node, $"Cannot dereference type '{operand.Type.Name}'")
	};
	
	private bool IsWritablePlace(IResolvedExpressionNode place) => place switch
	{
		ResolvedVarExpressionNode { Symbol: var variable } => IsWritable(variable),
		ResolvedGlobalExpressionNode { Symbol: var global } => global.IsMutable &&
		                                                       (global.ContainingType is not { } owner ||
		                                                        CanAccess(owner, global.WriteVisibility)),
		ResolvedAccessExpressionNode { Member: LoopFieldSymbol { IsWritable: false } } => false,
		ResolvedAccessExpressionNode { Member: FieldSymbol field, Target: var target } =>
			CanAccess(target.Type is PointerType pointer ? pointer.BaseType : target.Type, field.WriteVisibility) &&
			(target.Type is PointerType through ? !through.IsReadOnly : IsWritablePlace(target)),
		ResolvedIndexerExpressionNode { Target: { Type: ArrayType } target } => IsWritablePlace(target),
		ResolvedIndexerExpressionNode { Target.Type: PointerType pointer } => !pointer.IsReadOnly,
		ResolvedIndexerExpressionNode { Target.Type: StringType } => false,
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedFunctionCallExpressionNode { Type: PointerType { IsReadOnly: false } }
		} => true,
		ResolvedUnaryOpExpressionNode
			{
				Operation.Op: TokenType.OpStar, Operand: ResolvedFunctionCallExpressionNode call
			}
			when FindReader(call) is { } reader => CanWriteThrough(call, reader),
		ResolvedFunctionCallExpressionNode call when FindReader(call) is { } reader =>
			CanWriteThrough(call, reader),
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { IsAlias: true } binding }
		} => binding.IsMutBinding,
		ResolvedAssignmentExpressionNode assignment => IsWritablePlace(assignment.Left),
		ResolvedTemporaryExpressionNode => false,
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar, Operand.Type: var pointer } =>
			pointer is PointerType { IsReadOnly: false },
		_ => true
	};
	
	private bool IsAddressable(IResolvedExpressionNode place) => place switch
	{
		ResolvedVarExpressionNode or ResolvedGlobalExpressionNode or ResolvedTemporaryExpressionNode
			or ResolvedHeldExpressionNode => true,
		ResolvedAccessExpressionNode { Member: FieldSymbol } e => e.Target.Type is PointerType ||
		                                                          IsAddressable(e.Target),
		ResolvedIndexerExpressionNode { Target.Type: StringType or PointerType } => true,
		ResolvedIndexerExpressionNode e => IsAddressable(e.Target),
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedConversionExpressionNode
			{
				Source: ResolvedImplicitAddressExpressionNode { Place: var erased }
			}
		} => IsAddressable(erased),
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar } => true,
		ResolvedFunctionCallExpressionNode call when FindReader(call) is { } reader =>
			FindPlaceOperator(call.Arguments[0].Type, reader.GetOperator(), ParameterMode.Mut) is not null &&
			IsAddressableReceiver(call),
		ResolvedAssignmentExpressionNode e => IsAddressable(e.Left),
		ResolvedConversionExpressionNode { Source.Type: FunctionType { Shared: { } shared } } e when
			e.Type == shared => IsAddressable(e.Source),
		_ => false
	};
	
	private bool IsAddressableReceiver(ResolvedFunctionCallExpressionNode call) => call.Arguments switch
	{
		[ResolvedMutArgumentExpressionNode argument, ..] => IsAddressable(argument.Place),
		[{ Type: PointerType }, ..] => true,
		[var receiver, ..] => IsAddressable(receiver),
		_ => false
	};
	
	private bool CanWriteThrough(ResolvedFunctionCallExpressionNode call, PlaceOperator reader) =>
		FindPlaceOperator(call.Arguments[0].Type, reader.GetOperator(), ParameterMode.Mut) is not null &&
		IsWritablePlace(call.Arguments[0]);
	
	private static bool IsPlaceSyntax(IExpressionNode node) =>
		node is VarExpressionNode or AccessExpressionNode or IndexerExpressionNode
			or UnaryOpExpressionNode { Op.Type: TokenType.OpStar };
	
	private static TypeSymbol? GetMutTarget(TypeSymbol? parameterType, ParameterMode mode) =>
		mode == ParameterMode.Mut && parameterType is PointerType { BaseType: var declared } ? declared : null;
	
	private bool IsMutPlaceOf(IResolvedExpressionNode place, TypeSymbol declared) =>
		place.Type == declared || AsPlace(place).Type == declared ||
		declared is DynType dyn && CanErase(AsPlace(place).Type, dyn);
	
	private TypeSymbol? GetDereferenceTarget(TypeSymbol type) => FindDereferences(type)
		.Select(dereference => GetFunctionInfo(dereference, type).Signature.ReturnType)
		.Select(static result => result is PointerType pointer ? pointer.BaseType : result)
		.FirstOrDefault();
	
	private IEnumerable<MethodSymbol> FindDereferences(TypeSymbol type) => FindPlaceOperators(type, TokenType.OpStar);
	
	private IEnumerable<MethodSymbol> FindPlaceOperators(TypeSymbol type, TokenType op) => GetOperators(type, op)
		.Where(method => method.HasReceiver && CanAccess(type, method.Function));
	
	private MethodSymbol? FindDereference(TypeSymbol type, ParameterMode mode) =>
		FindPlaceOperator(type, TokenType.OpStar, mode);
	
	private MethodSymbol? FindIndexer(TypeSymbol type, ParameterMode mode) =>
		FindPlaceOperator(type, TokenType.OpOpenBracket, mode);
	
	private MethodSymbol? FindPlaceOperator(TypeSymbol type, TokenType op, ParameterMode mode) =>
		FindPlaceOperators(type, op).FirstOrDefault(method => TakesReceiver(method, type, mode));
	
	private bool IsAmbiguousOperator(TypeSymbol type, MethodSymbol method) =>
		method.Function.Operator is { } op &&
		FindPlaceOperators(type, op).Count(other => TakesReceiver(other, type, ReceiverMode(method, type))) > 1;
	
	private ParameterMode ReceiverMode(MethodSymbol method, TypeSymbol type) =>
		GetFunctionInfo(method, type).Signature.GetMode(0);
	
	private static string DescribeAmbiguousOperator(string name, TypeSymbol type) =>
		$"Operation '{name}' on '{type.Name}' is ambiguous";
	
	private bool TakesReceiver(MethodSymbol method, TypeSymbol type, ParameterMode mode) =>
		GetFunctionInfo(method, type).Signature.GetMode(0) is var actual &&
		(actual == mode || mode.IsReadOnly() && actual.IsReadOnly());
	
	private ResolvedFunctionCallExpressionNode CallOperator(IResolvedExpressionNode receiver, MethodSymbol method,
		IExpressionNode syntax, PlaceOperator? place = null)
	{
		var info = GetFunctionInfo(method, receiver.Type);
		TrackFunctionUse(info, syntax);
		return new ResolvedFunctionCallExpressionNode(info, [CreateReceiver(receiver, info, place)], syntax)
		{
			PlaceOperator = place
		};
	}
	
	private IResolvedExpressionNode MakeWritable(IResolvedExpressionNode place)
	{
		switch (place)
		{
			case ResolvedAccessExpressionNode { Member: LoopFieldSymbol { Loop.CaseLoop: not null } }:
				return place;
			
			case ResolvedAccessExpressionNode { Member: FieldSymbol } node:
			{
				var target = MakeWritable(node.Target);
				return target == node.Target
					? node
					: new ResolvedAccessExpressionNode(target, node.Member, node.Type, node.Syntax);
			}
			
			case ResolvedIndexerExpressionNode node:
			{
				var target = MakeWritable(node.Target);
				return target == node.Target
					? node
					: new ResolvedIndexerExpressionNode(node.Type, target, node.Index, node.Syntax);
			}
			
			case ResolvedUnaryOpExpressionNode
			{
				Operation.Op: TokenType.OpStar,
				Operand: ResolvedFunctionCallExpressionNode call
			} when FindReader(call) is { } reader:
				return WriteThrough(place, call, reader);
			
			case ResolvedFunctionCallExpressionNode call when FindReader(call) is { } reader:
				return WriteThrough(place, call, reader);
			
			default:
				EndCaseNarrowing(place);
				return place;
		}
	}
	
	private PlaceOperator? FindReader(ResolvedFunctionCallExpressionNode call) =>
		call is { PlaceOperator: { } op, Arguments: [var receiver, ..] } &&
		FindPlaceOperator(receiver.Type, op.GetOperator(), ParameterMode.Value)?.Function == call.Function.Symbol
			? op
			: null;
	
	private IResolvedExpressionNode WriteThrough(IResolvedExpressionNode place, ResolvedFunctionCallExpressionNode call,
		PlaceOperator op)
	{
		var name = op.GetName();
		var receiver = call.Arguments[0];
		if (FindPlaceOperator(receiver.Type, op.GetOperator(), ParameterMode.Mut) is { } writer)
		{
			if (IsAmbiguousOperator(receiver.Type, writer))
				return Retain(call, Error(call.Syntax, DescribeAmbiguousOperator(name, receiver.Type), place.Type));
			
			var info = InstantiateLike(GetFunctionInfo(writer, receiver.Type), call.Function);
			TrackFunctionUse(info, call.Syntax);
			return AsPlace(new ResolvedFunctionCallExpressionNode(info,
				[CreateReceiver(receiver, info, op), ..call.Arguments.Skip(1)], call.Syntax) { PlaceOperator = op });
		}
		
		var hidden = GetOperators(receiver.Type, op.GetOperator())
			.Where(method => method.HasReceiver && TakesReceiver(method, receiver.Type, ParameterMode.Mut))
			.ToList();
		
		if (hidden.Count > 0)
			Diagnostics.Add(DiagnosticReporter.ReportReadOnly(call.Syntax.SourceLocation, name,
				hidden.Max(static method => method.Function.Visibility)));
		
		return place;
	}
}