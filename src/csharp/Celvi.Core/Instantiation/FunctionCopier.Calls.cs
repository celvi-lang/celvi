using System.Collections.Immutable;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Instantiation;

public sealed partial class FunctionCopier
{
	private static readonly UndefValue _nothing = new(NativeSymbols.Void);
	
	private Value Call(FunctionInfo function, ImmutableArray<Value> args, SourceLocation location)
	{
		if (!function.Symbol.IsActive)
			return function.Signature.ReturnType == NativeSymbols.Void
				? _nothing
				: new ZeroValue(function.Signature.ReturnType);
		
		if (KeepsNames && !_typePool.IsConstantCall(function))
			return new CallValue(function, args, location);
		
		switch (function.DynReceiver is null ? _typePool.FindWitness(function) : null)
		{
			case NativeWitness native:
				return Operate(function, native, args, location);
			
			case SelfConversionWitness { Conversion: var conversion }:
				return Convert(function, 0, args[0], conversion, location);
			
			case ConversionWitness { Conversion: var conversion }:
				var self = UnaryOpValue.Dereference(args[0], location);
				Add(new AssignInstruction(self, Convert(function, 1, args[1], conversion, location), location));
				return _nothing;
			
			case FunctionWitness implementation:
				return CallImplementation(function, Forwarders.FindTarget(function, implementation, _typePool), args,
					location);
			
			case MemberwiseWitness or DefaultWitness:
				return Fill(UnaryOpValue.Dereference(args[0], location), args[1..], location);
			
			default:
				return new CallValue(function, args, location);
		}
	}
	
	private Value Operate(FunctionInfo function, NativeWitness witness, ImmutableArray<Value> args,
		SourceLocation location)
	{
		var operation = witness.Operation;
		var tagType = operation.ParameterTypes[0] is EnumSymbol type ? _typePool.GetTagType(type) : null;
		var operands = args
			.Select((arg, i) => witness.IsCompound && i == 0 || TypePool.PassesByPointer(function, i)
				? UnaryOpValue.Dereference(arg, location)
				: arg)
			.ToList();
		
		var read = operands
			.Select(operand => Operand(tagType is null ? operand : new EnumTagValue(tagType, operand, location)))
			.ToList();
		
		var value = read switch
		{
			[var operand] => new UnaryOpValue(operation.ReturnType, operand,
				OperationMapping.ToUnaryOperation(operation.Op), location),
			[var left, var right] when tagType is not null => new BinOpValue(operation.ReturnType, left, right,
				OperationMapping.ToBinaryOperation(operation.Op), location),
			_ => Lowerer.LowerBinaryOperation(_typePool, read[0], operation, read[1], location)
		};
		
		if (!witness.IsCompound)
			return value;
		
		Add(new AssignInstruction(operands[0], value, location));
		return _nothing;
	}
	
	private Value Convert(FunctionInfo function, int index, Value source, Conversion conversion,
		SourceLocation location)
	{
		var isPointer = TypePool.PassesByPointer(function, index);
		if (conversion is not FunctionConversion { Function: var target })
			return new ConversionValue(isPointer ? Operand(UnaryOpValue.Dereference(source, location)) : source,
				conversion, location);
		
		var passed = Pass(function, index, source, target, 0, location);
		var result = Call(target, [passed], location);
		if (isPointer || !TypePool.PassesByPointer(target, 0) || !_typePool.NeedsDrop(source.Type))
			return result;
		
		var converted = Store(result, "converted", location);
		Add(new DropInstruction(UnaryOpValue.Dereference(passed, location), location));
		return new MoveValue(converted);
	}
	
	private Value CallImplementation(FunctionInfo function, FunctionInfo target, ImmutableArray<Value> args,
		SourceLocation location)
	{
		var isConstructor = target.Symbol.Kind == FunctionKind.Constructor;
		var direct = isConstructor && !function.Signature.HasVariadicParameter
			? Math.Min(args.Length, target.Signature.FixedCount)
			: args.Length;
		
		var passed = args.Take(direct).Select((arg, i) => Pass(function, i, arg, target, i, location)).ToList();
		return isConstructor
			? Construct(UnaryOpValue.Dereference(args[0], location), target, passed, args[direct..], location)
			: Adapt(Call(target, [..passed], location), function.Signature.ReturnType, location);
	}
	
	private Value Pass(FunctionInfo function, int index, Value arg, FunctionInfo target, int targetIndex,
		SourceLocation location)
	{
		var isPointer = TypePool.PassesByPointer(function, index);
		var takesPointer = TypePool.PassesByPointer(target, targetIndex);
		if (isPointer && takesPointer)
			return arg;
		
		var value = Adapt(isPointer ? Operand(UnaryOpValue.Dereference(arg, location)) : arg,
			target.Signature.ParameterTypes[targetIndex], location);
		
		return takesPointer
			? UnaryOpValue.AddressOf(Store(value, "argument", location), _typePool, location)
			: Operand(value);
	}
	
	private Value Adapt(Value value, TypeSymbol type, SourceLocation location) =>
		value.Type is FunctionType source && type is FunctionType target && FunctionType.CanAdapt(source, target)
			? new ConversionValue(Operand(value), new ExternalFunctionConversion(source, target), location)
			: value;
	
	private Value CallFunctionValue(IndirectCallValue call)
	{
		var location = call.SourceLocation;
		var target = Copy(call.Target);
		var type = (FunctionType)MapType(call.FunctionType);
		ImmutableArray<Value> args = [..call.Arguments.Select(MapOperand)];
		if (FindKnownLambda(target) is not { } lambda)
			return new IndirectCallValue(Operand(target), args, type, location);
		
		var result = Call(lambda, args, location);
		var returned = lambda.Signature.ReturnType;
		if (type.ReturnType == returned)
			return result;
		
		if (_typePool.NeedsDrop(returned))
			Add(new DropInstruction(Store(result, "discarded", location), location));
		else
			Add(new ExpressionInstruction(result));
		
		return new UndefValue(type.ReturnType);
	}
	
	private static FunctionInfo? FindKnownLambda(Value target)
	{
		var type = target.Definition is ConversionValue { Conversion: CallableConversion conversion }
			? conversion.From
			: target.Type;
		
		return (type as FunctionType)?.Lambda;
	}
}