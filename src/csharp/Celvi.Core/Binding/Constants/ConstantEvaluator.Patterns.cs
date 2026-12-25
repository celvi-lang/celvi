using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	private Constant? FoldIs(ResolvedIsExpressionNode node)
	{
		var value = Fold(node.Value);
		if (value is null or InvalidConstant)
			return value;
		
		return MatchPattern(node.Pattern, value) is { } matches ? BoolConstant.From(matches) : null;
	}
	
	private bool? MatchPattern(ResolvedPattern pattern, Constant value)
	{
		if (pattern.Test is { } test)
			return (Within(scope.Bind(pattern.Subject!, value), () => Fold(test)) as BoolConstant)?.Value;
		
		if (pattern is { Record: not null, TestedType: null })
		{
			for (var i = 0; i < pattern.Fields.Length; i++)
			{
				if (pattern.Elements[i] is not { } element)
					continue;
				
				if (GetField(value, FindField(value.Type, pattern.Fields[i])) is not { } field ||
				    MatchPattern(element, field) is not { } matches)
					return null;
				
				if (!matches)
					return false;
			}
			
			return true;
		}
		
		if (pattern.Case is not { } enumCase || value.Type is not EnumSymbol enumType ||
		    Arithmetic.GetTag(value) is not { } tag)
			return null;
		
		if (tag != typePool.GetCaseValue(enumType, enumCase))
			return false;
		
		for (var i = 0; i < pattern.Elements.Length; i++)
		{
			if (pattern.Elements[i] is { } element && MatchPattern(element, GetPayload(value, enumCase, i)) is not true)
				return MatchPattern(element, GetPayload(value, enumCase, i));
		}
		
		return true;
	}
	
	private Constant? FoldMatch(ResolvedMatchExpressionNode node)
	{
		var value = Fold(node.Value);
		if (value is null or InvalidConstant)
			return value;
		
		foreach (var arm in node.Arms)
		{
			if (MatchArm(arm, value) is not { } matches)
				return null;
			
			if (matches)
				return Fold(arm.Value);
		}
		
		return null;
	}
	
	private bool? MatchArm(ResolvedMatchExpressionArm arm, Constant value)
	{
		foreach (var pattern in arm.Patterns)
		{
			if (pattern.HasBindings || MatchPattern(pattern, value) is not { } matches)
				return null;
			
			if (matches)
				return MatchGuard(arm);
		}
		
		return arm.Patterns.IsEmpty ? MatchGuard(arm) : false;
	}
	
	private bool? MatchGuard(ResolvedMatchExpressionArm arm) =>
		arm.Guard is null ? true : (Fold(arm.Guard) as BoolConstant)?.Value;
}