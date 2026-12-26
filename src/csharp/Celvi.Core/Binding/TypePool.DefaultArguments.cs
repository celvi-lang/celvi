using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	public InstanceValue GetDefault(FunctionInfo function, int index)
	{
		var value = function.Signature.Defaults[index];
		if (value is not ParametricConstant { Value: var expression })
			return new(SubstituteConstant(value, TemplateScope.CreateMap(function)));
		
		if (!function.IsOpen && TemplateScope.FindCopy(function.Symbol) is not { HasOpenLoops: true })
			return _defaultArguments.Ask((function, index));
		
		return new(new ParametricConstant(new ResolvedDefaultArgumentExpressionNode(function, index,
			Substitute(expression.Type, TemplateScope.CreateMap(function)), expression.Syntax)));
	}
	
	private InstanceValue FindDefault((FunctionInfo Function, int Index) key)
	{
		var (function, index) = key;
		var value = (ParametricConstant)function.Signature.Defaults[index];
		var map = TemplateScope.CreateMap(function);
		return FindInstanceValue(value, Substitute(value.Value.Type, map), map, TemplateScope.FindCopy(function.Symbol),
			function.File, false);
	}
	
	public static ParameterSymbol GetDefaultedParameter(FunctionInfo function, int index) =>
		function.Symbol.Parameters[function.Signature.RequiredCount + index];
	
	private static InstanceValue CreateCyclicDefault((FunctionInfo Function, int Index) key)
	{
		var parameter = GetDefaultedParameter(key.Function, key.Index);
		return new(InvalidConstant.Instance, new($"'{parameter.Name}' depends on its own default", parameter.Definition)
		{
			File = key.Function.File, IsReported = true, IsCyclic = true
		});
	}
}