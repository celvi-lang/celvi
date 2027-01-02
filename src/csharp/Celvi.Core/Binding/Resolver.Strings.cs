using System.Text;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<ResolvedInterpolatedStringExpressionNode, Answer<IResolvedExpressionNode>>
		_foldedStrings = [];
	
	public IResolvedExpressionNode Visit(InterpolatedStringExpressionNode node)
	{
		var values = node.Values.Select(value => VisitNode(value, null));
		if (node.Suffix is not { } suffix)
			return new ResolvedInterpolatedStringExpressionNode(values, node);
		
		Diagnostics.Error(suffix, $"Cannot use '{suffix.GetText()}' on interpolated strings");
		return new ResolvedInvalidExpressionNode(node) { Parts = [..values] };
	}
	
	private IResolvedExpressionNode FoldInterpolation(ResolvedInterpolatedStringExpressionNode node) =>
		AskOnce(_foldedStrings, node, () => FoldHoles(node));
	
	private IResolvedExpressionNode FoldHoles(ResolvedInterpolatedStringExpressionNode node)
	{
		if (node.Values.FirstOrDefault(static value => value.Type is NeverType) is { } endless)
			return endless;
		
		var syntax = node.Interpolation;
		var texts = new List<string> { syntax.Segments[0] };
		var segments = new List<string>();
		var parts = new List<IResolvedExpressionNode>();
		var isValid = true;
		for (var i = 0; i < node.Values.Length; i++)
		{
			if (FindTextPart(node.Values[i]) is { } part)
			{
				segments.Add(string.Concat(texts));
				texts.Clear();
				parts.Add(part);
			}
			else if (FoldString(node.Values[i]) is { } value)
				texts.Add(value);
			else
				isValid = false;
			
			if (syntax.Specs[i].Length > 0)
			{
				Diagnostics.Error(syntax.SpecLocations[i], "Cannot use format specs in constant strings");
				isValid = false;
			}
			
			texts.Add(syntax.Segments[i + 1]);
		}
		
		return isValid
			? JoinParts(node, segments, texts, parts)
			: new ResolvedInvalidExpressionNode(syntax) { Parts = node.Values };
	}
	
	private IResolvedExpressionNode JoinParts(ResolvedInterpolatedStringExpressionNode node, List<string> segments,
		List<string> texts, List<IResolvedExpressionNode> parts)
	{
		var syntax = node.Interpolation;
		if (parts.Count > 0)
			return new ResolvedMetadataExpressionNode(MetadataKind.Text, NativeSymbols.UntypedString, syntax)
			{
				Texts = [..segments, string.Concat(texts)],
				Parts = [..parts]
			};
		
		return JoinStrings(syntax, texts) is { } text
			? new ResolvedLiteralExpressionNode(NativeSymbols.UntypedString, text, syntax) { Parts = node.Values }
			: new ResolvedInvalidExpressionNode(syntax) { Parts = node.Values };
	}
	
	private IResolvedExpressionNode? FindTextPart(IResolvedExpressionNode value) => value switch
	{
		ResolvedMetadataExpressionNode
		{
			Kind: MetadataKind.TypeName or MetadataKind.ModulePath or MetadataKind.ItemName or MetadataKind.ItemIndex
			or MetadataKind.ListLength or MetadataKind.ArgumentValue or MetadataKind.Text
		} when ConstantText.Print(_evaluator.Evaluate(value)) is null => value,
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { ConstantValue: ParametricConstant parametric } } =>
			FindTextPart(parametric.Value),
		ResolvedInterpolatedStringExpressionNode interpolation when FoldInterpolation(interpolation) is
			ResolvedMetadataExpressionNode { Kind: MetadataKind.Text } text => text,
		_ => null
	};
	
	private string? FoldString(IResolvedExpressionNode value)
	{
		if (value is ResolvedInterpolatedStringExpressionNode interpolation)
			value = FoldInterpolation(interpolation);
		
		if (IsInvalid(value))
			return null;
		
		if (!IsString(value.Type) && value.Type is not (IntegerStorageType or UntypedIntegerType) &&
		    value.Type != NativeSymbols.Bool)
		{
			Diagnostics.Error(value.Syntax.SourceLocation, $"'{value.Type.Name}' is not a string");
			return null;
		}
		
		switch (_evaluator.EvaluateRequired(value))
		{
			case InvalidConstant:
				return null;
			
			case var constant when ConstantText.Print(constant) is { } text:
				return text;
			
			default:
				Diagnostics.Error(value.Syntax.SourceLocation,
					$"'{value.Syntax.SourceLocation.GetText()}' isn't a constant");
				
				return null;
		}
	}
	
	private static bool IsString(TypeSymbol type) => type is StringType or UntypedStringType or InterpolatedStringType;
	
	private IResolvedExpressionNode ConcatenateStrings(IExpressionNode node, Token op, IResolvedExpressionNode left,
		IResolvedExpressionNode right)
	{
		if (left.Type is StringType && right.Type is StringType && left.Type != right.Type)
			return Error(node,
				DiagnosticReporter.ReportBinaryOpMismatch(_operatorRegistry, left, op, right, node.SourceLocation));
		
		var leftText = FoldString(left);
		var rightText = FoldString(right);
		if (leftText is null || rightText is null || JoinStrings(node, [leftText, rightText]) is not { } text)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType) { Parts = [left, right] };
		
		return new ResolvedLiteralExpressionNode(NativeSymbols.UntypedString, text, node)
		{
			Parts = [left, right]
		};
	}
	
	private string? JoinStrings(IExpressionNode node, List<string> texts)
	{
		if (texts.Sum(static text => (long)Encoding.UTF8.GetByteCount(text)) <= ConstantEvaluator.MaxBytes)
			return string.Concat(texts);
		
		Diagnostics.Error(node.SourceLocation, ConstantEvaluator.TooLarge);
		return null;
	}
	
	private static ResolvedLiteralExpressionNode MaterializeString(ResolvedLiteralExpressionNode node, StringType type)
	{
		var bytes = Encoding.UTF8.GetBytes((string)node.Value!);
		object value = type == NativeSymbols.CStr
			? (byte[])[..bytes, 0]
			: new StrValue((ulong)bytes.Length, bytes);
		
		return new(type, value, node.Syntax) { Parts = node.Parts };
	}
}