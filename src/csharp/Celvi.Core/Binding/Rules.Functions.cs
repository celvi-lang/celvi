using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedFunctionNode node)
	{
		if (node.Body is not IResolvedStatementNode statement)
			return;
		
		if (node.IsInline)
			_inlineDeclarations[node.FunctionInfo.Symbol] = node;
		
		Contain(node, () =>
		{
			_returns.Push((node.FunctionInfo.Signature.ReturnType, node.FunctionInfo.Symbol));
			_keptAddresses.RecordBody(node.FunctionInfo.Symbol, statement);
			VisitNode(statement);
			_returns.Pop();
			if (TypePool.FoldsAsConstant(node.FunctionInfo.Symbol))
				typePool.FoldFunction(node.FunctionInfo.Symbol);
		});
	}
	
	public void Visit(ResolvedReturnExpressionNode node)
	{
		if (node.HasUnknownTarget)
		{
			if (node.Value is { } discarded and not ResolvedInvalidExpressionNode)
				VisitUnreported(discarded);
			
			return;
		}
		
		if (deferLabels is not null)
			Diagnostics.Error(node.Syntax.SourceLocation, "Cannot use 'ret' in 'defer'");
		
		var (expected, function) = _returns.Peek();
		var actual = node.Value?.Type ?? NativeSymbols.Void;
		_keptAddresses.RecordReturn(function, node.Value);
		
		if (actual is not NeverType && !AreTypesCompatible(expected, actual))
			Diagnostics.Error(node.Syntax.SourceLocation, node.Value is null
				? $"{DiagnosticReporter.DescribeFunction(function, true)} must return a value"
				: $"Cannot return value of type '{actual.Name}': Expected type '{expected?.Name ?? "void"}'");
		
		if (node.Value is not { } value)
			return;
		
		_returnedValues.Add((value, currentDiagnostics));
		VisitConsumed(value);
	}
	
	private void VisitUnreported(IResolvedExpressionNode node)
	{
		var outer = currentDiagnostics;
		currentDiagnostics = [];
		var previous = Diagnostics.Redirect(currentDiagnostics);
		VisitNode(node);
		Diagnostics.Redirect(previous);
		currentDiagnostics = outer;
	}
	
	private bool AreTypesCompatible(TypeSymbol? expected, TypeSymbol? actual) => expected == actual;
}