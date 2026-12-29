using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedStatementNode Visit(BlockStatementNode node)
	{
		Diagnostics.AddRange(DiagnosticReporter.ReportDuplicates(
			node.StatementNodes.OfType<VarStatementNode>().Select(static v => v.Identifier),
			static name => $"'{name}' is declared more than once in this scope"));
		
		_resolutionContexts.Push(CurrentResolutionContext);
		var statements = VisitStatements(node, 0);
		_resolutionContexts.Pop();
		
		return new ResolvedBlockStatementNode(statements, node);
	}
	
	public IResolvedStatementNode Visit(ExpressionStatementNode node) => new ResolvedExpressionStatementNode(
		node.DiscardsValue
			? MaterializeAsDefault(VisitDiscarded(node.ExpressionNode))
			: VisitDiscarded(node.ExpressionNode), node);
	
	private List<IResolvedStatementNode> VisitStatements(BlockStatementNode block, int start)
	{
		var statements = new List<IResolvedStatementNode>();
		for (var i = start; i < block.StatementNodes.Length; i++)
		{
			var statement = VisitNode(block.StatementNodes[i]);
			if (block.StatementNodes[i] is IfStatementNode && statement is not ResolvedIfStatementNode &&
			    Exits(statement))
			{
				statements.Add(statement);
				return statements;
			}
			
			if (i + 1 < block.StatementNodes.Length &&
			    statement is ResolvedIfStatementNode { Else: null } exiting && MayExit(exiting.Then) &&
			    (FindHeldTests(exiting.Condition, false).Any(Narrows) ||
			     FindLengthFacts(exiting.Condition, false).Any() ||
			     FindKnownTests(exiting.Condition, false)
				     .Any(known => IsReadOnlyTest(known) || IsTypeArgumentTest(known))))
			{
				var rest = WithNarrowings(exiting.Condition, false, () =>
				{
					_resolutionContexts.Push(CurrentResolutionContext with
					{
						LocalScope = CurrentScope.With(GetBindings(exiting.Condition, false))
					});
					
					var remaining = VisitStatements(block, i + 1);
					_resolutionContexts.Pop();
					return remaining;
				});
				
				statements.Add(new ResolvedIfStatementNode(exiting.Condition, exiting.Then,
					new ResolvedBlockStatementNode(rest, block), exiting.Syntax));
				
				return statements;
			}
			
			statements.Add(statement);
		}
		
		return statements;
	}
	
	private bool MayExit(IResolvedStatementNode statement)
	{
		var last = statement is ResolvedBlockStatementNode { Statements: [.., var inner] } ? inner : statement;
		if (last is ResolvedExpressionStatementNode { Expression: var expression } && IsInvalid(expression))
			return true;
		
		return Exits(last) || Containment?.HasSyntaxErrors(last.Syntax) == true;
	}
	
	private static bool Exits(IResolvedStatementNode statement) => statement switch
	{
		ResolvedBlockStatementNode { Statements: [.., var last] } => Exits(last),
		ResolvedExpressionStatementNode { Expression: var expression } =>
			expression is ResolvedReturnExpressionNode or ResolvedBreakExpressionNode
				or ResolvedContinueExpressionNode ||
			expression.Type is NeverType,
		ResolvedIfStatementNode { Else: { } otherwise } node => Exits(node.Then) && Exits(otherwise),
		_ => false
	};
	
	private void ReportWholeBody(IStatementNode body)
	{
		if (body is VarStatementNode declaration)
			Diagnostics.Error(declaration.SourceLocation, "Cannot use declarations as whole bodies");
		else if (body is DeferStatementNode deferred)
			Diagnostics.Error(deferred.SourceLocation, "Cannot use 'defer' as whole bodies");
	}
	
	private IResolvedStatementNode VisitInScope(IStatementNode node, IEnumerable<LocalVariableSymbol?> bindings)
	{
		_resolutionContexts.Push(CurrentResolutionContext with { LocalScope = CurrentScope.With(bindings) });
		var result = VisitNode(node);
		_resolutionContexts.Pop();
		return result;
	}
	
	private IResolvedExpressionNode VisitInScope(IExpressionNode node, IEnumerable<LocalVariableSymbol?> bindings,
		Expectation expectation = default)
	{
		_resolutionContexts.Push(CurrentResolutionContext with { LocalScope = CurrentScope.With(bindings) });
		var result = VisitExpected(node, expectation);
		_resolutionContexts.Pop();
		return result;
	}
}