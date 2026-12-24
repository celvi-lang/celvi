using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private Value LowerDynAddress(IResolvedExpressionNode node)
		{
			var place = LowerScrutinee(node);
			var address = Operand(new UnaryOpValue(_typePool.GetPointerType(place.Type), place,
				UnaryOperation.AddressOf,
				place.SourceLocation));
			
			PlaceOperands([address], place.SourceLocation);
			return address;
		}
		
		private static ConversionValue TestDyn(Value address, ResolvedPattern pattern) =>
			new(address, new DynTestConversion(address.Type, pattern.TestedType!), address.SourceLocation);
		
		private void BindDyn(Value address, ResolvedPattern pattern)
		{
			if (pattern.TypeBinding is not { } binding)
				return;
			
			var location = binding.Identifier.SourceLocation;
			Declare(binding, new ConversionValue(address, new DynCastConversion(address.Type, binding.Type), location),
				location, CurrentScopeId);
		}
	}
}