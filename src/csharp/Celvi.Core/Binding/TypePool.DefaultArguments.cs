using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<(FunctionInfo Function, int Index), InstanceValue> _defaultArguments = [];
	
	public InstanceValue GetDefault(FunctionInfo function, int index)
	{
		var value = function.Signature.Defaults[index];
		var map = TemplateScope.CreateMap(function);
		if (value is not ParametricConstant { Value: var expression })
			return new(SubstituteConstant(value, map));
		
		var type = Substitute(expression.Type, map);
		var copy = TemplateScope.FindCopy(function.Symbol);
		if (function.IsOpen || copy is { HasOpenLoops: true })
			return new(new ParametricConstant(new ResolvedDefaultArgumentExpressionNode(function, index, type,
				expression.Syntax)));
		
		var key = (AnswerKind.DefaultArgument, function, index);
		if (_defaultArguments.TryGetValue((function, index), out var existing))
		{
			Reads?.Recall(key);
			return existing;
		}
		
		return _defaultArguments[(function, index)] = Track(key,
			() => FindInstanceValue(value, type, map, copy, function.File, false));
	}
}