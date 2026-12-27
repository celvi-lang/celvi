using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Collections;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.CodeGen;

internal sealed class ConstantReferences(TypePool typePool)
{
	private readonly OrderedSet<FunctionSymbol> _functions = [];
	private readonly HashSet<FunctionSymbol> _read = [];
	
	public IEnumerable<FunctionSymbol> Functions => _functions;
	
	public void Add(Constant constant)
	{
		if (constant is ParametricConstant parametric)
			AddSteps(typePool.LowerConstant(parametric));
		
		foreach (var reference in constant.FindFunctions())
			_functions.Add(reference.Function.Symbol);
	}
	
	private void AddSteps(LoweredFunction steps)
	{
		foreach (var value in steps.Blocks.SelectMany(Operands.In))
		{
			switch (value)
			{
				case FunctionReferenceValue reference:
					_functions.Add(reference.Function.Symbol);
					break;
				
				case GlobalValue { Global.Value: { } constant }:
					Add(constant);
					break;
				
				case CallValue call:
					AddBody(call.Function.Symbol);
					break;
			}
		}
	}
	
	private void AddBody(FunctionSymbol function)
	{
		if (_read.Add(function) && typePool.GetLoweredBody(function) is { } steps)
			AddSteps(steps);
	}
}