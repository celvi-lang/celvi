using System.Collections.Immutable;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(SizeOfExpressionNode node) => ResolveLayout(node, node.Target, false);
	
	public IResolvedExpressionNode Visit(AlignOfExpressionNode node) => ResolveLayout(node, node.Target, true);
	
	private IResolvedExpressionNode ResolveLayout(IExpressionNode node, IExpressionNode targetNode, bool isAlignment)
	{
		TypeSymbol target;
		ImmutableArray<IResolvedExpressionNode> parts = [];
		if (CurrentResolutionContext.TryResolveExpressionAsType(targetNode) is { } type)
			target = RequireTypeArguments(type, targetNode);
		else if (IsOverloadedType(targetNode))
			return Error(node, $"'{targetNode.SourceLocation.GetText()}' needs generic arguments", targetNode);
		else
		{
			var value = AsPlace(MaterializeAsDefault(VisitNode(targetNode)));
			parts = [value];
			if (value.Type is DynType)
			{
				var address = TakeImplicitAddress(value);
				return new ResolvedConversionExpressionNode(address,
					new DynLayoutConversion(address.Type, isAlignment), node);
			}
			
			if (TypePool.IsMetadataType(value.Type))
				return Error(node, $"Cannot use '{value.Type.Name}' at run time", targetNode);
			
			target = value.Type;
		}
		
		if (TypePool.FindValueDyn(target) is { } dyn)
			return Error(node, $"Cannot use '{dyn.Name}' by value");
		
		if (TypePool.ContainsTypeParameters(target))
			return isAlignment
				? new ResolvedAlignOfExpressionNode(target, node) { Parts = parts }
				: new ResolvedSizeOfExpressionNode(target, node) { Parts = parts };
		
		if (target is NeverType)
			return Error(node, $"'{target.Name}' has no {(isAlignment ? "alignment" : "size")}");
		
		if (IsInvalid(target) || _typePool.FindSize(target) is not { } size)
			return new ResolvedInvalidExpressionNode(node) { Parts = parts };
		
		var bits = isAlignment ? size.CountAlignmentBits(_pointerBitSize) : size.CountBits(_pointerBitSize);
		return new ResolvedLiteralExpressionNode(NativeSymbols.UIntSize, (bits + 7) / 8, node) { Parts = parts };
	}
}