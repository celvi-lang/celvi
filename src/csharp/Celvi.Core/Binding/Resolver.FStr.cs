using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<(ResolvedInterpolatedStringExpressionNode, FStrType), Answer<IResolvedExpressionNode>>
		_templates = [];
	
	private bool HolesConform(ResolvedInterpolatedStringExpressionNode node, FStrType type)
	{
		return node.Values.All(hole => IsInvalid(hole) ||
		                               CanConvertToDyn(
			                               hole.Type is UntypedType ? GetDefaultType(hole) : AsPlace(hole).Type,
			                               type.Value));
	}
	
	private IResolvedExpressionNode CreateTemplate(ResolvedInterpolatedStringExpressionNode node, FStrType type) =>
		AskOnce(_templates, (node, type), () => ConvertHoles(node, type));
	
	private IResolvedExpressionNode ConvertHoles(ResolvedInterpolatedStringExpressionNode node, FStrType type)
	{
		var syntax = node.Interpolation;
		var values = new List<IResolvedExpressionNode>(node.Values.Length);
		foreach (var hole in node.Values)
		{
			var value = hole.Type is UntypedType ? MaterializeAsDefault(hole) : hole;
			if (IsInvalid(value))
				continue;
			
			if (CanConvertToDyn(AsPlace(value).Type, type.Value))
				values.Add(TakeErasedAddress(ConvertToDyn(AsPlace(value), type.Value)));
			else
				Diagnostics.Error(hole.Syntax.SourceLocation,
					$"'{AsPlace(value).Type.Name}' doesn't implement '{type.Value.TraitName}'");
		}
		
		var texts = new List<string> { syntax.Segments[0] };
		for (var i = 0; i < syntax.Specs.Length; i++)
		{
			texts.Add(syntax.Specs[i]);
			texts.Add(syntax.Segments[i + 1]);
		}
		
		return values.Count == node.Values.Length
			? new ResolvedFStrExpressionNode(type, texts, values, null, syntax)
			: new ResolvedInvalidExpressionNode(syntax, type);
	}
	
	private ResolvedFStrExpressionNode CreateTextTemplate(IResolvedExpressionNode text, FStrType type) =>
		_evaluator.Evaluate(text) is StringConstant constant
			? new ResolvedFStrExpressionNode(type, [constant.Text], [], null, text.Syntax)
			: new ResolvedFStrExpressionNode(type, [], [], text, text.Syntax);
}