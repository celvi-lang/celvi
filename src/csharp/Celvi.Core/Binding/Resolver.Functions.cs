using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedDeclarationNode Visit(FunctionNode node) => ResolveFunction(node, node.Body);
	
	public IResolvedDeclarationNode Visit(ConstructorNode node) => ResolveFunction(node, node.Body);
	
	public IResolvedDeclarationNode Visit(DestructorNode node) => ResolveFunction(node, node.Body);
	
	public IResolvedDeclarationNode Visit(ExternalFunctionNode node)
	{
		var function = (FunctionSymbol)_symbolTable.DeclarationSymbols[node];
		var info = _typePool.GetSignature(function);
		return new ResolvedExternalFunctionNode(info, node);
	}
	
	private IEnumerable<IResolvedDeclarationNode> VisitFunctionMember(FunctionNode node)
	{
		if (node.Identifier.Type != TokenType.OpQuestion)
			return [VisitNode(node)];
		
		var function = (FunctionSymbol)_symbolTable.DeclarationSymbols[node];
		return ResolveQuestionDeclaration(function) is { } declaration ? [declaration] : [];
	}
	
	private ResolvedFunctionNode ResolveFunction(IDeclarationNode node, IStatementNode? body)
	{
		var function = (FunctionSymbol)_symbolTable.DeclarationSymbols[node];
		return _typePool.GetConstantBody(function)?.Node ?? ResolveFunction(function, node, body);
	}
	
	private ResolvedFunctionNode ResolveFunction(FunctionSymbol function, IDeclarationNode node, IStatementNode? body)
	{
		var info = _typePool.GetSignature(function);
		var resolutionContext = CurrentResolutionContext with
		{
			ContainingFunction = info,
			LocalScope = info.Scope,
			TypeParameters = function.DeclaredTypeParameters
		};
		
		_resolutionContexts.Push(resolutionContext);
		Containment?.Enter(node);
		if (node is FunctionNode { Identifier.Type: TokenType.KeywordPanic } panic)
			ReportPanicDeclaration(panic, info);
		
		var resolvedBody = body is null ? null : InferLocals(() => VisitNode(body));
		Containment?.Exit();
		_resolutionContexts.Pop();
		return new ResolvedFunctionNode(info, resolvedBody, node);
	}
	
	public IResolvedExpressionNode Visit(ReturnExpressionNode node)
	{
		if (CurrentResolutionContext.InlineReturn is { } inline)
			return ResolveInlineReturn(node, inline);
		
		if (CurrentResolutionContext.ContainingFunction is not { } function)
			return Error(node, "Cannot use 'ret' outside functions", type: null);
		
		if (function.Signature.ReturnType is NeverType)
		{
			var value = node.Value is { } returned ? VisitDiscarded(returned) : null;
			return value switch
			{
				{ Type: NeverType } => new ResolvedReturnExpressionNode(value, node),
				{ Type: InvalidType } => new ResolvedInvalidExpressionNode(node) { Parts = [value] },
				_ => Error(node, $"Cannot return from {DiagnosticReporter.DescribeFunction(function.Symbol)}",
					type: null)
			};
		}
		
		if (node.Value is not { } expression)
			return new ResolvedReturnExpressionNode(null, node);
		
		var returnType = function.Signature.ReturnType;
		MarkForwarded(function.Symbol, expression);
		if (returnType != NativeSymbols.Void)
			return new ResolvedReturnExpressionNode(VisitNode(expression, returnType), node);
		
		var discarded = VisitDiscarded(expression);
		if (IsInvalid(discarded))
			return new ResolvedInvalidExpressionNode(node) { Parts = [discarded] };
		
		if (discarded.Type is NeverType)
			return new ResolvedReturnExpressionNode(discarded, node);
		
		if (node.IsExpressionBody)
			return discarded;
		
		return Error(node, $"Cannot return a value from {DiagnosticReporter.DescribeFunction(function.Symbol)}", null,
			expression);
	}
}