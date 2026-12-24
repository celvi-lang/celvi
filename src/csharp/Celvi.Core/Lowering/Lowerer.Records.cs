using Celvi.Core.Binding.Nodes;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedRecordExpressionNode node)
		{
			if (node.Fields.IsEmpty)
				return new ZeroValue(node.Type);
			
			var sourceLocation = node.Syntax.SourceLocation;
			var values = LowerOperands([..node.Fields.Select(static f => f.Value)], static _ => Passing.Consume);
			var resultSymbol = CreateTempSymbol(node.Type, ".record");
			Declare(resultSymbol, new ZeroValue(node.Type), sourceLocation, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, node.Type), sourceLocation);
			foreach (var ((field, _), fieldValue) in node.Fields.Zip(values))
				Assign(new AccessValue(fieldValue.Type, result, field, sourceLocation), fieldValue, sourceLocation);
			
			return result;
		}
		
		public Value Visit(ResolvedAccessExpressionNode node) => new AccessValue(node.Type,
			MaterializeTemporary(VisitNode(node.Target)), node.Member, node.Syntax.SourceLocation);
	}
}