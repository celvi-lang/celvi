using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedFunctionCallExpressionNode node) =>
			!KeepsNames && TypePool.FoldsAsConstant(node.Function.Symbol) &&
			_evaluator.FoldFunction(node.Function.Symbol) is { } folded and not InvalidConstant
				? LowerConstant(folded, node.Syntax.SourceLocation) ??
				  new FoldedValue(folded, node.Syntax.SourceLocation)
				: LowerCall(node);
		
		private Value LowerCall(ResolvedFunctionCallExpressionNode node) => Diverge(new CallValue(node.Function,
			node.IsConversion
				? LowerOperands(node.Arguments, GetArgumentPassing(node.Function, 0))
				: LowerArguments(node.Arguments, node.Function, 0, node.PlaceOperator is not null),
			node.Syntax.SourceLocation) { IsPlaceOperator = node.PlaceOperator is not null });
		
		private Value Diverge(Value call)
		{
			if (call.Type is not NeverType)
				return call;
			
			Evaluate(call);
			End(new UnreachableTerminator(call.SourceLocation));
			return new UndefValue(call.Type);
		}
		
		public Value Visit(ResolvedIndirectCallExpressionNode node)
		{
			if (FindBoundMethod(node.Target) is { Subject: { } receiver } method)
			{
				var parts = LowerOperands([receiver, ..node.Arguments], GetOperandPassing(node.FunctionType));
				var bound = new MetadataValue(method.Kind, method.Type, method.Syntax.SourceLocation)
				{
					Loop = method.Loop,
					Described = method.Described,
					Subject = parts[0]
				};
				
				return Diverge(new IndirectCallValue(bound, parts.Skip(1), node.FunctionType,
					node.Syntax.SourceLocation));
			}
			
			var operands = LowerOperands([node.Target, ..node.Arguments], GetOperandPassing(node.FunctionType));
			return Diverge(new IndirectCallValue(operands[0], operands.Skip(1), node.FunctionType,
				node.Syntax.SourceLocation));
		}
		
		private static ResolvedMetadataExpressionNode? FindBoundMethod(IResolvedExpressionNode target) => target switch
		{
			ResolvedConversionExpressionNode
			{
				Source: ResolvedMetadataExpressionNode
				{
					Kind: MetadataKind.BoundMethod or MetadataKind.BoundSetter
				} method
			} => method,
			ResolvedMetadataExpressionNode
			{
				Kind: MetadataKind.BoundMethod or MetadataKind.BoundSetter
			} method => method,
			_ => null
		};
		
		private static Func<int, Passing> GetOperandPassing(FunctionType type) =>
			i => i == 0 || i > type.ParameterTypes.Length ? Passing.Read : Passing.Consume;
		
		private UnaryOpValue TakeCallableAddress(IResolvedExpressionNode callable)
		{
			var value = VisitPlace(callable);
			var place = IsPlaceValue(value) ? value : StoreTemporary(value, "callable");
			return new(_typePool.GetPointerType(callable.Type, true), place, UnaryOperation.AddressOf,
				callable.Syntax.SourceLocation);
		}
		
		public Value Visit(ResolvedPackExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			var arrayType = _typePool.GetArrayType(node.ElementType, node.Values.Length);
			var values = StoreTemporary(new ArrayValue(arrayType,
				LowerOperands(node.Values, static _ => Passing.Consume),
				location), "pack");
			
			var pointer = new UnaryOpValue(_typePool.GetPointerType(arrayType), values, UnaryOperation.AddressOf,
				location);
			
			return new ConversionValue(pointer, _typePool.ConversionTable.FindImplicit(pointer.Type, node.Type)!,
				location);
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
	}
}