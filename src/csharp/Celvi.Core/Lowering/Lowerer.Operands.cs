using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private static bool IsShortCircuitOp(OperationImpl? op) =>
			op is NativeImpl { Op: TokenType.OpAmpersandAmpersand or TokenType.OpBarBar };
		
		private VariableValue LowerShortCircuit(IResolvedExpressionNode leftNode, TokenType op,
			IResolvedExpressionNode rightNode)
		{
			var sourceLocation = Join(leftNode.Syntax.SourceLocation, rightNode.Syntax.SourceLocation);
			
			var resultSymbol = CreateTempSymbol(NativeSymbols.Bool, "sc_result");
			Declare(resultSymbol, new UndefValue(NativeSymbols.Bool), leftNode.Syntax.SourceLocation, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, NativeSymbols.Bool), sourceLocation);
			
			var rightBlock = CreateBlock("sc_right");
			var skipBlock = CreateBlock("sc_skip");
			var mergeBlock = CreateBlock("sc_merge");
			
			var isAnd = op == TokenType.OpAmpersandAmpersand;
			LowerBranch(leftNode, isAnd ? rightBlock : skipBlock, isAnd ? skipBlock : rightBlock);
			
			skipBlock.Instructions.Add(new ExpressionInstruction(new AssignValue(NativeSymbols.Bool, result,
				isAnd ? ConstantValue.False : ConstantValue.True, sourceLocation)));
			
			skipBlock.SetTerminator(new BranchTerminator(mergeBlock, leftNode.Syntax.SourceLocation));
			
			currentBlock = rightBlock;
			var right = VisitNode(rightNode);
			
			if (currentBlock is not null)
			{
				Assign(result, right, sourceLocation);
				currentBlock.FillTerminator(new BranchTerminator(mergeBlock, rightNode.Syntax.SourceLocation));
			}
			
			ContinueWith(mergeBlock);
			return result;
		}
		
		private LocalVariableSymbol CreateTempSymbol(TypeSymbol type, string name)
		{
			name = $".t{NextTempId()}__{name}";
			var symbol = new LocalVariableSymbol(new(TokenType.Identifier, SourceLocation.None, name), type, true)
				{ IsSynthesized = true };
			
			_temporaries.Add(symbol);
			return symbol;
		}
		
		private enum Passing
		{
			Read,
			Place,
			Consume
		}
		
		private List<Value> LowerOperands(IReadOnlyList<IResolvedExpressionNode> operands,
			Func<int, Passing>? passing = null, bool isPlaceOperator = false, Func<Value, Value>? read = null)
		{
			var values = new List<Value>(operands.Count);
			for (var i = 0; i < operands.Count; i++)
			{
				var mode = passing?.Invoke(i) ?? Passing.Read;
				var value = mode switch
				{
					Passing.Place => LowerAddress(operands[i]),
					Passing.Consume => Consume(VisitNode(operands[i])),
					_ => VisitNode(operands[i])
				};
				
				var isPending = mode == Passing.Place || operands[i] is ResolvedMutArgumentExpressionNode ||
				                i == 0 && isPlaceOperator && IsPlaceValue(value);
				
				values.Add(isPending ? value : Operand(read?.Invoke(value) ?? value));
				if (values[i] is not MoveValue move || MovesTemporary(move))
					continue;
				
				if (isPlaceOperator)
					values[i] = Consume(StoreTemporary(move, "operand"));
				else
					_pendingMoves.Add(new(values, i, CurrentScopeId));
			}
			
			for (var i = 0; i < values.Count && !isPlaceOperator; i++)
				values[i] = Operand(values[i]);
			
			_pendingMoves.RemoveAll(move => move.Operands == values);
			return values;
		}
		
		private List<Value> LowerArguments(IReadOnlyList<IResolvedExpressionNode> arguments, FunctionInfo function,
			int firstParameter, bool isPlaceOperator = false) => LowerOperands(arguments,
			GetArgumentPassing(function, firstParameter), isPlaceOperator);
		
		private Func<int, Passing> GetArgumentPassing(FunctionInfo function, int firstParameter)
		{
			var signature = function.DeclaredSignature;
			return i => firstParameter + i >= signature.ParameterTypes.Length ? Passing.Read
				: firstParameter + i == 0 && IsDynDispatch(function) ? Passing.Read
				: GetPassing(signature.GetMode(firstParameter + i));
		}
		
		private static bool IsDynDispatch(FunctionInfo function) =>
			function.Symbol is { Trait: not null, Kind: FunctionKind.Method } &&
			function.TypeArguments is [DynType, ..] && function.DeclaredSignature.GetMode(0) == ParameterMode.Value;
		
		private static Passing GetPassing(ParameterMode mode) =>
			TypePool.PassesByPointer(mode) ? Passing.Place
			: mode == ParameterMode.Value ? Passing.Consume
			: Passing.Read;
		
		private Value Consume(Value value) =>
			!_typePool.IsCopy(value.Type) && IsPlaceValue(value)
				? new MoveValue(value)
				: value;
		
		private static bool IsPlaceValue(Value value) => value switch
		{
			VariableValue or GlobalValue or UnaryOpValue { Op: UnaryOperation.Dereference } => true,
			AccessValue { Member: FieldSymbol } v => IsPlaceValue(v.Target),
			IndexerValue { Target.Type: StringType } => true,
			IndexerValue v => IsPlaceValue(v.Target),
			EnumPayloadValue v => IsPlaceValue(v.Target),
			_ => false
		};
		
		private UnaryOpValue LowerAddress(IResolvedExpressionNode argument, bool isHeld = false)
		{
			var value = VisitNode(argument);
			var location = argument.Syntax.SourceLocation;
			if (!IsPlaceValue(value))
				value = isHeld
					? HoldTemporary(value, "temporary", location)
					: StoreTemporary(value, "temporary", location);
			
			return new UnaryOpValue(_typePool.GetPointerType(argument.Type), value, UnaryOperation.AddressOf, location);
		}
		
		public Value Visit(ResolvedAssignmentExpressionNode node) => LowerAssignment(node);
		
		public Value Visit(ResolvedPropertyExpressionNode node) => throw new InvalidOperationException();
		
		public Value Visit(ResolvedPropertyAssignmentExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var receiver = node.Receiver is null ? null : LowerReceiver(node.Receiver);
			if (node.Compound is { } compound)
			{
				var valueIndex = node.Setter.DeclaredSignature.ParameterTypes.Length - 1;
				var args = LowerArguments([node.Right], compound, 1)
					.Select(value => value is MoveValue ? Consume(Hold(value, "operand")) : value)
					.ToList();
				
				receiver = receiver is null ? null : Flatten(receiver);
				var place = StoreTemporary(new CallValue(node.Getter, PassReceiver(node.Getter, receiver), location),
					"current");
				
				args.Insert(0, new UnaryOpValue(_typePool.GetPointerType(place.Type), place, UnaryOperation.AddressOf,
					location));
				
				Evaluate(new CallValue(compound, args, location));
				return new CallValue(node.Setter,
					[..PassReceiver(node.Setter, receiver), PassChainArgument(place, node.Setter, valueIndex)],
					location);
			}
			
			var right = Hold(Consume(VisitNode(node.Right)), "operand");
			receiver = receiver is null ? null : Flatten(receiver);
			var current = new CallValue(node.Getter, PassReceiver(node.Getter, receiver), location);
			var value = LowerBinOp(current, node.Operation!, right, location);
			return new CallValue(node.Setter, [..PassReceiver(node.Setter, receiver), value], location);
		}
		
		private Value LowerReceiver(IResolvedExpressionNode node)
		{
			var value = VisitPlace(node);
			return IsPlaceValue(value) ? value : StoreTemporary(value, "receiver");
		}
		
		private List<Value> PassReceiver(FunctionInfo accessor, Value? receiver)
		{
			if (receiver is null)
				return [];
			
			var signature = accessor.DeclaredSignature;
			var mode = signature.GetMode(0);
			if (mode != ParameterMode.Mut && GetPassing(mode) != Passing.Place)
				return [receiver];
			
			return
			[
				new UnaryOpValue(_typePool.GetPointerType(receiver.Type), receiver, UnaryOperation.AddressOf,
					receiver.SourceLocation)
			];
		}
	}
}