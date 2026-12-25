using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Interpretation;

internal sealed partial class Interpreter
{
	private Place FindPlace(Value value) => value switch
	{
		VariableValue v when frame.Variables.TryGetValue(v.Variable.Symbol, out var place) => place,
		VariableValue { Variable.Symbol: LocalVariableSymbol { ConstantValue: { } constant } } =>
			CreateStatic(FindStored(constant), value),
		VariableValue => throw Fail(value),
		GlobalValue v => CreateStatic(FindGlobal(v), value),
		FoldedValue v => CreateStatic(FindStored(v.Constant), value),
		UnaryOpValue { Op: UnaryOperation.Dereference } v => Follow(v),
		AccessValue { Member: FieldSymbol field } v => FindPlace(v.Target).Then(new FieldStep(field)),
		EnumPayloadValue v => FindPlace(v.Target).Then(new PayloadStep(v.Case, v.Index)),
		IndexerValue v => FindElement(v),
		_ => new(new(Evaluate(value)), [])
	};
	
	private Constant Read(Value value)
	{
		var place = FindPlace(value);
		if (place.Root.Value is null)
			throw new AbortedEvaluation();
		
		return evaluator.Read(place) ?? throw (value is AccessValue
		{
			Type: CharType, Target.Type: RecordSymbol { IsUnion: true }
		}
			? Stop(FaultKind.Panic, PanicMessages.InvalidChar, value.SourceLocation)
			: Stop(FaultKind.Unsupported, "", value.SourceLocation));
	}
	
	private Place CreateStatic(Constant? constant, Value value) => constant switch
	{
		null => throw Fail(value),
		InvalidConstant => throw new AbortedEvaluation(),
		_ => new(new(constant) { IsStatic = true }, [])
	};
	
	private Place Follow(UnaryOpValue value)
	{
		if (Evaluate(value.Operand) is not ReferenceConstant { Place: var place })
			throw Fail(value);
		
		if (place.IsPastEnd)
			throw Stop(FaultKind.Panic, PanicMessages.IndexOutOfBounds, value.SourceLocation);
		
		return place;
	}
	
	private Place FindElement(IndexerValue value) =>
		Evaluate(value.Index) is IntegerConstant { Value: { Sign: >= 0 } index } &&
		value.Target.Type is ArrayType { Length: var length } && index < length
			? FindPlace(value.Target).Then(new ElementStep(index))
			: throw Fail(value);
	
	private ReferenceConstant PointTo(UnaryOpValue value)
	{
		if (value.Operand is UnaryOpValue { Op: UnaryOperation.Dereference, Operand: var pointer } &&
		    Evaluate(pointer) is ReferenceConstant target)
			return new(value.Type, target.Place);
		
		var place = FindPlace(value.Operand);
		if (frame.IsExpression)
			place.Root.IsStatic = true;
		
		return new(value.Type, place);
	}
}