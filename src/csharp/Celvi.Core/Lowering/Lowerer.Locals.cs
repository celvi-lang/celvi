using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public void Visit(ResolvedVarStatementNode node)
		{
			BeginScope(node.Syntax.SourceLocation, ScopeKind.Statement);
			var value = node switch
			{
				{ Symbol: { IsConstant: true, ConstantValue: { } constant } } when HoldsOnlyData(constant) =>
					LowerConstant(constant, node.Syntax.SourceLocation) ??
					new FoldedValue(constant, node.Syntax.SourceLocation),
				{ Initializer: { } initializer } => Consume(VisitNode(initializer)),
				{ Symbol.IsDeferred: true } => new UndefValue(node.Symbol.Type),
				_ => new DefaultValue(node.Symbol.Type)
			};
			
			if (currentBlock is not null)
				Declare(node.Symbol, value, node.Syntax.SourceLocation, BlockScopeId);
			
			EndCurrentScope();
		}
		
		public Value Visit(ResolvedVarExpressionNode node) =>
			KeepsNames && node.Symbol is LocalVariableSymbol { ConstantValue: ParametricConstant { Value: var value } }
				? VisitNode(value)
				: new VariableValue(new(node.Symbol, node.Type), node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedGlobalExpressionNode node) =>
			new GlobalValue(
				_getGlobalInfo?.Invoke(node.Symbol) ?? new GlobalInfo { Symbol = node.Symbol, Type = node.Type },
				node.Syntax.SourceLocation);
		
		private void Declare(LocalVariableSymbol symbol, Value value, SourceLocation location, int scopeId = 0)
		{
			GetOrMakeBlock();
			Append(new LocalVarInstruction(symbol, Flatten(value), location, scopeId));
			TrackDrop(symbol, scopeId);
		}
	}
}