using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly OrderedDictionary<IExpressionNode, IResolvedExpressionNode> _signatureExpressions =
		new(ReferenceEqualityComparer.Instance);
	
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
	
	public IEnumerable<IResolvedExpressionNode> FindSignatureExpressions(string path) => _signatureExpressions
		.Where(pair => pair.Key.SourceLocation.Source.FilePath == path)
		.Select(static pair => pair.Value);
	
	private IResolvedExpressionNode KeepSignatureExpression(IExpressionNode syntax, IResolvedExpressionNode resolved)
	{
		if (_recordName is not null)
			_signatureExpressions[syntax] = resolved;
		
		return resolved;
	}
	
	public IResolvedExpressionNode ResolveInitializer(IExpressionNode initializer, TypeSymbol? type,
		ResolutionContext context) =>
		KeepSignatureExpression(initializer, InCopy(context, () => InferLocals(() => VisitNode(initializer, type))));
	
	public Constant? EvaluateConstant(IExpressionNode expression, ResolutionContext context, TypeSymbol? targetType) =>
		InCopy(context, () =>
		{
			var result = KeepSignatureExpression(expression, VisitNode(expression, targetType));
			if (targetType is null || _evaluator.FindConstantError(result) is not { } error)
				return _evaluator.EvaluateRequired(result);
			
			Diagnostics.Add(error);
			return InvalidConstant.Instance;
		});
	
	private T InCopy<T>(ResolutionContext context, Func<T> resolve)
	{
		var copy = context.Template?.Binding;
		_resolutionContexts.Push(context);
		try
		{
			return _evaluator.InCopy(copy, (copy?.Conditions ?? []).Aggregate(resolve,
				(inner, condition) => () => WithNarrowings(condition.Condition, condition.Holds, inner)));
		}
		finally
		{
			_resolutionContexts.Pop();
		}
	}
	
	public ValueParameterUse? FindValueParameterUse(IExpressionNode expression, ResolutionContext context)
	{
		var answer = ResolveIn(context, () => Ask(() => VisitNode(expression, null)));
		UseNames(answer);
		return FindProjection(answer.Value) is { } projection
			? new(false, "", projection)
			: FindValueParameterUse(answer.Value, true);
	}
	
	private ValueParameterUse? FindValueParameterUse(IResolvedExpressionNode node, bool isArithmetic)
	{
		var text = node.Syntax.SourceLocation.GetText().ToString();
		if (_typePool.FindMetadataProjection(node) is { Projection.Subject: var subject })
			return new(isArithmetic, $"'{text}' depends on '{TypePool.FindTypeParameters(
				subject is MetadataListType list ? list.Described : subject).First().Name}'");
		
		switch (node)
		{
			case ResolvedValueParameterExpressionNode:
				return new(isArithmetic, $"'{text}' is a value parameter");
			
			case ResolvedTypeConstantExpressionNode { Owner: TypeParameterSymbol owner }:
				return new(isArithmetic, $"'{text}' depends on '{owner.Name}'");
			
			case ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { ConstantValue: ParametricConstant source } }:
				return FindValueParameterUse(source.Value, isArithmetic);
		}
		
		var keepsArithmetic = isArithmetic && node is ResolvedBinaryOpExpressionNode or ResolvedUnaryOpExpressionNode
			or ResolvedChainedExpressionNode or ResolvedHeldExpressionNode or ResolvedConversionExpressionNode;
		
		return ConstantEvaluator.GetOperands(node)
			.Select(operand => FindValueParameterUse(operand, keepsArithmetic))
			.FirstOrDefault(static use => use is not null);
	}
	
	private TypeParameterSymbol? FindProjection(IResolvedExpressionNode node) => node is ResolvedVarExpressionNode
	{
		Symbol: LocalVariableSymbol { ConstantValue: ParametricConstant source }
	}
		? FindProjection(source.Value)
		: _typePool.FindMetadataProjection(node);
}