using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedPropertyExpressionNode node) => throw new InvalidOperationException();
		
		public Value Visit(ResolvedPropertyAssignmentExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var receiver = node.Receiver is null ? null : LowerReceiver(node.Receiver);
			if (node.Compound is { } compound)
			{
				var valueIndex = node.Setter.DeclaredSignature.ParameterTypes.Length - 1;
				var args = LowerArguments([node.Right], compound, 1)
					.Select(value => value is MoveValue ? Consume(Hold(value, "operand")) : value)
					.ToList();
				
				receiver = receiver is null ? null : Flatten(receiver);
				var place = StoreTemporary(new CallValue(node.Getter, PassReceiver(node.Getter, receiver), location),
					"current");
				
				args.Insert(0, new UnaryOpValue(_typePool.GetPointerType(place.Type), place, UnaryOperation.AddressOf,
					location));
				
				Evaluate(new CallValue(compound, args, location));
				return new CallValue(node.Setter,
					[..PassReceiver(node.Setter, receiver), PassChainArgument(place, node.Setter, valueIndex)],
					location);
			}
			
			var right = Hold(Consume(VisitNode(node.Right)), "operand");
			receiver = receiver is null ? null : Flatten(receiver);
			var current = new CallValue(node.Getter, PassReceiver(node.Getter, receiver), location);
			var value = LowerBinOp(current, node.Operation!, right, location);
			return new CallValue(node.Setter, [..PassReceiver(node.Setter, receiver), value], location);
		}
		
		private Value LowerReceiver(IResolvedExpressionNode node)
		{
			var value = VisitPlace(node);
			return IsPlaceValue(value) ? value : StoreTemporary(value, "receiver");
		}
		
		private List<Value> PassReceiver(FunctionInfo accessor, Value? receiver)
		{
			if (receiver is null)
				return [];
			
			var signature = accessor.DeclaredSignature;
			var mode = signature.GetMode(0);
			if (mode != ParameterMode.Mut && GetPassing(mode) != Passing.Place)
				return [receiver];
			
			return
			[
				new UnaryOpValue(_typePool.GetPointerType(receiver.Type), receiver, UnaryOperation.AddressOf,
					receiver.SourceLocation)
			];
		}
	}
}