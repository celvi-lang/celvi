using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed record ConstantBody(ResolvedFunctionNode Node, bool IsValid)
{
	public Diagnostic? Problem { get; init; }
}

public sealed partial class TypePool
{
	private readonly Dictionary<FunctionSymbol, ConstantBody> _constantBodies = [];
	private readonly Dictionary<FunctionSymbol, Constant?> _foldedFunctions = [];
	private readonly Dictionary<FunctionSymbol, LoweredFunction> _constantSteps = [];
	private readonly Dictionary<FunctionInfo, LoweredFunction> _constantStepCopies = [];
	
	public Func<FunctionSymbol, ConstantBody?>? ConstantBodies { get; set; }
	
	public ConstantBody? GetConstantBody(FunctionSymbol function) => _constantBodies.GetValueOrDefault(function);
	
	public void RegisterConstantBody(ConstantBody body) => _constantBodies[body.Node.FunctionInfo.Symbol] = body;
	
	internal LoweredFunction GetConstantSteps(FunctionInfo function, Func<LoweredFunction> lower,
		Func<LoweredFunction, LoweredFunction> copy) => Track((AnswerKind.ConstantSteps, function), () =>
	{
		if (_constantStepCopies.TryGetValue(function, out var steps))
			return steps;
		
		if (!_constantSteps.TryGetValue(function.Symbol.Body, out var source))
			_constantSteps[function.Symbol.Body] = source = lower();
		
		return _constantStepCopies[function] = copy(source);
	});
	
	public bool TryGetFoldedFunction(FunctionSymbol function, out Constant? value) =>
		_foldedFunctions.TryGetValue(function, out value);
	
	public void RegisterFoldedFunction(FunctionSymbol function, Constant? value) => _foldedFunctions[function] = value;
	
	public bool IsConstantCall(FunctionInfo function) => function.Symbol is { IsConstant: true } or { Trait: null } ||
	                                                     function.TypeArguments is [var self, ..] &&
	                                                     IsConstantConformance(self,
		                                                     GetTraitType(function.Symbol.Trait!,
			                                                     GetTraitArguments(function)));
	
	public static bool FoldsAsConstant(FunctionSymbol function) =>
		function is { IsConstant: true, Kind: FunctionKind.Free, Parameters.IsEmpty: true, Trait: null } &&
		function.TypeParameters.IsEmpty;
}