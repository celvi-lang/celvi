using Celvi.Core.Binding.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedImplicitAddressExpressionNode node) => VisitNode(node.Place);
	
	private void ReportKeptAddresses()
	{
		_keptAddresses.Complete();
		foreach (var (value, diagnostics) in _returnedValues)
		{
			diagnostics.AddRange(_keptAddresses.FindLocals(value)
				.Select(static address => new Diagnostic(DiagnosticSeverity.Error, address.Syntax.SourceLocation,
					$"Cannot return {DescribeKept(address)}")));
		}
		
		_returnedValues.Clear();
		foreach (var (address, diagnostics) in _keptAddresses.FindStoredLocals())
			diagnostics.Add(new(DiagnosticSeverity.Error, address.Syntax.SourceLocation,
				$"Cannot keep {DescribeKept(address)}"));
	}
	
	private static string DescribeKept(IResolvedExpressionNode address) => address switch
	{
		ResolvedFStrExpressionNode { Text: null } => "templates with holes",
		ResolvedFStrExpressionNode => "templates of locals",
		ResolvedUnaryOpExpressionNode { Operand: var place } when
			KeptAddresses.FindRoot(place) is ResolvedTemporaryExpressionNode { Value: var value } &&
			IsConstantPlace(value) => "addresses of constants",
		_ => "addresses of locals"
	};
	
	private void RecordWritable(IResolvedExpressionNode place)
	{
		MarkChanged(place);
		if (_returns.TryPeek(out var lender))
			_keptAddresses.RecordWritable(lender.Function, place);
	}
}