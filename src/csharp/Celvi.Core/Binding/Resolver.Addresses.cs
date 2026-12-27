using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private IResolvedExpressionNode ResolveAddressOf(IResolvedExpressionNode operand, UnaryOpExpressionNode node)
	{
		if (HasAddress(operand))
			return TakeAddress(operand, node);
		
		if (!IsTemporary(operand))
			return Error(node.Operand, $"Cannot take the address of {Rules.DescribeUnstored(operand)}");
		
		var open = FindOpenPlace(operand) ??
		           DeclareIfOpen(node, new(node.Op.Type, node.Operand.SourceLocation), node.Operand, operand);
		
		operand = MaterializeAsDefault(operand);
		if (open is null && IsInvalid(operand))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var place = HoldValue(operand);
		if (open is not null)
			survey!.Bind(place, open);
		
		return TakeAddress(place, node);
	}
	
	private bool HasAddress(IResolvedExpressionNode place) =>
		IsAddressable(place) && !Rules.IsConstantPlace(place);
	
	private static bool IsTemporary(IResolvedExpressionNode value) =>
		value.Type is not (NeverType or DynType) && !ReadsPlace(value);
	
	private static bool ReadsPlace(IResolvedExpressionNode value) => value switch
	{
		ResolvedPropertyExpressionNode or ResolvedPropertyAssignmentExpressionNode => true,
		ResolvedFunctionCallExpressionNode call => call.PlaceOperator is not null || Rules.IsGetterCall(call),
		ResolvedAccessExpressionNode access => access.Member is not FieldSymbol || ReadsPlace(access.Target),
		ResolvedIndexerExpressionNode indexer => ReadsPlace(indexer.Target),
		ResolvedAssignmentExpressionNode assignment => ReadsPlace(assignment.Left),
		_ => false
	};
	
	private static IResolvedExpressionNode HoldValue(IResolvedExpressionNode place) => place switch
	{
		ResolvedAccessExpressionNode { Member: FieldSymbol } n =>
			new ResolvedAccessExpressionNode(HoldValue(n.Target), n.Member, n.Type, n.Syntax),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } n =>
			new ResolvedIndexerExpressionNode(n.Type, HoldValue(n.Target), n.Index, n.Syntax),
		_ => new ResolvedTemporaryExpressionNode(place, place.Syntax)
	};
	
	private ResolvedUnaryOpExpressionNode TakeAddress(IResolvedExpressionNode place, IExpressionNode syntax)
	{
		if (!HasAddress(place))
			place = HoldValue(MaterializeAsDefault(place));
		
		var isWritable = IsWritablePlace(place);
		if (isWritable)
			place = MakeWritable(place);
		
		var type = _typePool.GetPointerType(place.Type, !isWritable);
		return new ResolvedUnaryOpExpressionNode(place, new NativeImpl(TokenType.OpAt, type), syntax);
	}
	
	private ResolvedImplicitAddressExpressionNode TakeImplicitAddress(IResolvedExpressionNode place) =>
		new(place, _typePool.GetPointerType(place.Type, true), place.Syntax);
	
	private IResolvedExpressionNode StoreTemporary(IResolvedExpressionNode receiver) =>
		!IsAddressable(receiver) && IsTemporary(receiver)
			? HoldValue(MaterializeAsDefault(receiver))
			: receiver;
}