using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedMutArgumentExpressionNode node) => new UnaryOpValue(node.Type,
			VisitPlace(node.Place), UnaryOperation.AddressOf, node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedImplicitAddressExpressionNode node)
		{
			var value = VisitPlace(node.Place);
			var place = IsPlaceValue(value)
				? value
				: HoldTemporary(value, "temporary", node.Place.Syntax.SourceLocation);
			
			return new UnaryOpValue(node.Type, place, UnaryOperation.AddressOf, node.Syntax.SourceLocation);
		}
		
		private UnaryOpValue LowerAddress(IResolvedExpressionNode argument, bool isHeld = false)
		{
			var value = VisitNode(argument);
			var location = argument.Syntax.SourceLocation;
			if (!IsPlaceValue(value))
				value = isHeld
					? HoldTemporary(value, "temporary", location)
					: StoreTemporary(value, "temporary", location);
			
			return new UnaryOpValue(_typePool.GetPointerType(argument.Type), value, UnaryOperation.AddressOf, location);
		}
	}
}