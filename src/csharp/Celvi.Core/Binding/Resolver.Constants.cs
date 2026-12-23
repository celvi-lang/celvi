using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly HashSet<FunctionSymbol> _resolvingBodies = [];
	
	private ConstantBody? ResolveConstantBody(FunctionSymbol function) =>
		_typePool.Track((AnswerKind.ConstantBody, function.Body), () => FindConstantBody(function.Body));
	
	private ConstantBody? FindConstantBody(FunctionSymbol function)
	{
		if (_typePool.GetConstantBody(function) is { } body)
			return body;
		
		if (!function.IsConstant && !TypePool.IsTraitDefault(function) ||
		    _signatures.FindDeclarationContext(function) is not { } declaration ||
		    !_resolvingBodies.Add(function))
			return null;
		
		var depth = _resolutionContexts.Count;
		try
		{
			_resolutionContexts.Push(CreateFileContext(declaration.File) with
			{
				ContainingType = declaration.ContainingType,
				Trait = declaration.Trait
			});
			
			if (declaration.ImplBlock is { } impl)
				_resolutionContexts.Push(WithImplBlock(CurrentResolutionContext, impl,
					_signatures.GetImplTarget(impl)));
			
			var context = CurrentResolutionContext with { Template = declaration.Template };
			Detach(() => InCopy(context, () => function.Syntax switch
			{
				FunctionNode node => ResolveFunction(node, node.Body),
				ConstructorNode node => ResolveFunction(node, node.Body),
				_ => null
			}));
		}
		finally
		{
			while (_resolutionContexts.Count > depth)
				_resolutionContexts.Pop();
			
			_resolvingBodies.Remove(function);
		}
		
		return _typePool.GetConstantBody(function);
	}
	
	private void RegisterConstantBody(ResolvedFunctionNode node, int mark)
	{
		var isChecked = new ConstantBodyChecker(_typePool, Diagnostics).Check(node);
		_typePool.RegisterConstantBody(new(node, isChecked && Diagnostics.CountErrorsSince(mark) == 0));
	}
	
	private void RegisterDefaultBody(ResolvedFunctionNode node, TraitSymbol trait, int mark)
	{
		var checker = new ConstantBodyChecker(_typePool, new DiagnosticList());
		var isChecked = checker.CheckDefault(node, trait);
		_typePool.RegisterConstantBody(new(node, isChecked && Diagnostics.CountErrorsSince(mark) == 0)
		{
			Problem = checker.FirstError
		});
	}
}