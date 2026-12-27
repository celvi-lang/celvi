using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Instantiation;
using Celvi.Core.Interpretation;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed record ConstantBody(ResolvedFunctionNode Node, bool IsValid)
{
	public Diagnostic? Problem { get; init; }
	
	public static ConstantBody CreateInvalid(FunctionSymbol function) =>
		new(new(FunctionInfo.CreateInvalid(function), null, function.Syntax), false);
}

public sealed partial class TypePool
{
	public ConstantBody? GetConstantBody(FunctionSymbol function) =>
		function.Body is var written && (written.IsConstant || IsTraitDefault(written))
			? _constantBodies.Ask(written)
			: null;
	
	public Constant? FoldFunction(FunctionSymbol function) => _foldedFunctions.Ask(function);
	
	internal LoweredFunction? GetConstantSteps(FunctionInfo function) => _constantSteps.Ask(function);
	
	internal LoweredFunction? GetLoweredBody(FunctionSymbol function) => _loweredBodies.Ask(function.Body);
	
	internal LoweredFunction LowerConstant(ParametricConstant constant) =>
		RunnableSteps.Lower(constant.Value, Declarations!.Evaluator, this);
	
	private LoweredFunction? LowerBody(FunctionSymbol function) =>
		GetConstantBody(function) is { } body ? RunnableSteps.Lower(body.Node, Declarations!.Evaluator, this) : null;
	
	private LoweredFunction? CopySteps(FunctionInfo function) =>
		_loweredBodies.Ask(function.Symbol.Body) is { } steps
			? FunctionCopier.CopyToInterpret(steps, function, CopyScope.Of(function, this), this)
			: null;
	
	public bool IsConstantCall(FunctionInfo function) => function.Symbol is { IsConstant: true } or { Trait: null } ||
	                                                     function.TypeArguments is [var self, ..] &&
	                                                     IsConstantConformance(self,
		                                                     GetTraitType(function.Symbol.Trait!,
			                                                     GetTraitArguments(function)));
	
	public static bool FoldsAsConstant(FunctionSymbol function) =>
		function is { IsConstant: true, Kind: FunctionKind.Free, Parameters.IsEmpty: true, Trait: null } &&
		function.TypeParameters.IsEmpty;
}