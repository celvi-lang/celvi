using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedTemporaryExpressionNode node)
		{
			var lowered = VisitNode(node.Value);
			var value = TypeChecker.IsConstantPlace(node.Value) ? lowered : Consume(lowered);
			return HoldTemporary(value, "addressed", node.Syntax.SourceLocation);
		}
		
		private LocalVariableSymbol CreateTempSymbol(TypeSymbol type, string name)
		{
			name = $".t{NextTempId()}__{name}";
			var symbol = new LocalVariableSymbol(new(TokenType.Identifier, SourceLocation.None, name), type, true)
				{ IsSynthesized = true };
			
			_temporaries.Add(symbol);
			return symbol;
		}
		
		private Value MaterializeTemporary(Value value) =>
			!IsPlaceValue(value) && _typePool.NeedsDrop(value.Type) ? StoreTemporary(value, "temporary") : value;
		
		private bool MovesTemporary(MoveValue move) =>
			move.Place is VariableValue { Variable.Symbol: LocalVariableSymbol symbol } &&
			_temporaries.Contains(symbol);
		
		private Value Hold(Value value, string hint) => value switch
		{
			MoveValue move when MovesTemporary(move) => value,
			_ when _typePool.IsCopy(value.Type) => Operand(value),
			_ => StoreTemporary(value, hint)
		};
		
		private VariableValue StoreTemporary(Value value, string hint) =>
			StoreTemporary(value, hint, value.SourceLocation);
		
		private VariableValue StoreTemporary(Value value, string hint, SourceLocation location) =>
			StoreTemporary(value, hint, location, CurrentScopeId);
		
		private VariableValue HoldTemporary(Value value, string hint, SourceLocation location)
		{
			var scopeId = HoldingScopeId;
			_holdingScopes.Add(scopeId);
			return StoreTemporary(value, hint, location, scopeId);
		}
		
		private VariableValue StoreTemporary(Value value, string hint, SourceLocation location, int scopeId)
		{
			var symbol = CreateTempSymbol(value.Type, hint);
			Declare(symbol, value, location, scopeId);
			return new VariableValue(new(symbol, value.Type), location);
		}
	}
}