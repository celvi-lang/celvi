using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedConstructorCallExpressionNode node)
		{
			var sourceLocation = node.Syntax.SourceLocation;
			var arguments = LowerArguments(node.Arguments, node.Function, 1);
			
			var resultSymbol = CreateTempSymbol(node.Type, ".cons__mem");
			Declare(resultSymbol, new ZeroValue(node.Type), sourceLocation, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, node.Type), sourceLocation);
			
			var selfType = node.Function.Signature.ParameterTypes[0];
			var self = new UnaryOpValue(selfType, result, UnaryOperation.AddressOf, sourceLocation);
			
			GetOrMakeBlock();
			Append(new ConstructInstruction(result, new(node.Function, [self, ..arguments], sourceLocation)));
			return result;
		}
		
		public Value Visit(ResolvedNewExpressionNode node) => new NewValue(node.Type, node.Syntax.SourceLocation);
	}
}