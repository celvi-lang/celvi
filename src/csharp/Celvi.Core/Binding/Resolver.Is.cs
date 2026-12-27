using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(IsExpressionNode node)
	{
		if (node.Value is TypeOfExpressionNode)
			return RejectTypeOfTest(node, node.Value);
		
		if (TryResolvePairing(node) is { } pairing)
			return pairing;
		
		if ((ResolveTestedType(node.Value) ?? (node.Pattern.Hash is null ? null : ResolveTestedTrait(node.Value))) is
		    { } tested)
			return ResolveAttributeTest(node, null, tested);
		
		var value = ResolveMatchedValue(node.Value);
		if (node.Pattern.Hash is { } hash && !IsDescription(value.Type))
			return Error(node, $"'{node.Value.SourceLocation.GetText()}' has no attributes", NativeSymbols.Bool,
				hash.SourceLocation);
		
		if ((TryResolveCaseTest(node, value) ?? TryResolveMetadataTest(node, value)) is { } metadataTest)
			return metadataTest;
		
		value = HoldForBindings(value, [node.Pattern]);
		var isMut = BindsPointers(node.Pattern) && IsWritableSource(value);
		value = TakeOwnership(value, node.Value, isMut, [node.Pattern]);
		var ownsValue = OwnsValue(value);
		if (ResolveTopPattern(node.Pattern, value.Type, isMut, ownsValue) is { } pattern)
			return new ResolvedIsExpressionNode(value, pattern, isMut || pattern.HasMutBindings, ownsValue, node);
		
		return new ResolvedInvalidExpressionNode(node, NativeSymbols.Bool)
		{
			Bindings = [..CreateBindings(node.Pattern, isMut, ownsValue).OfType<LocalVariableSymbol>()]
		};
	}
}