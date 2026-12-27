using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public ConstantBody? ResolveBody(FunctionSymbol function)
	{
		if (_signatures.FindDeclarationContext(function) is not { } declaration)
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
			return InCopy(context, () => ResolveConstantBody(function));
		}
		finally
		{
			while (_resolutionContexts.Count > depth)
				_resolutionContexts.Pop();
		}
	}
	
	private ConstantBody ResolveConstantBody(FunctionSymbol function)
	{
		Containment?.Enter(function.Syntax);
		using var frame = new ErrorContainment.Scope(Containment);
		var answer = Gather(() => function.Syntax is ConstructorNode constructor
			? ResolveFunction(function, constructor, constructor.Body)
			: ResolveFunction(function, function.Syntax, ((FunctionNode)function.Syntax).Body));
		
		var node = Use(answer);
		if (function.IsConstant)
		{
			var isConstant = new ConstantBodyChecker(_typePool, Diagnostics).Check(node);
			return new(node, isConstant && !answer.HasErrors);
		}
		
		var checker = new ConstantBodyChecker(_typePool, new DiagnosticList());
		var isValid = checker.CheckDefault(node, function.Trait!);
		return new(node, isValid && !answer.HasErrors) { Problem = checker.FirstError };
	}
}