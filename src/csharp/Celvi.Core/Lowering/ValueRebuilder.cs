using System.Collections.Immutable;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public abstract class ValueRebuilder
{
	protected abstract Value MapPlace(Value place);
	protected abstract Value MapOperand(Value operand);
	protected virtual TypeSymbol MapType(TypeSymbol type) => type;
	protected virtual FunctionInfo MapFunction(FunctionInfo function) => function;
	protected virtual Conversion MapConversion(Conversion conversion) => conversion;
	protected virtual MemberSymbol MapMember(TypeSymbol owner, MemberSymbol member) => member;
	protected virtual EnumCaseSymbol MapCase(TypeSymbol owner, EnumCaseSymbol enumCase) => enumCase;
	
	protected Value Rebuild(Value value)
	{
		switch (value)
		{
			case MoveValue v:
				return new MoveValue(MapPlace(v.Place)) { CopyWrite = v.CopyWrite };
			
			case IndexerValue v:
				return new IndexerValue(MapType(v.Type),
					v.Target.Type is StringType ? MapOperand(v.Target) : MapPlace(v.Target), MapOperand(v.Index),
					v.SourceLocation);
			
			case AccessValue v:
			{
				var target = MapPlace(v.Target);
				return new AccessValue(MapType(v.Type), target, MapMember(target.Type, v.Member), v.SourceLocation);
			}
			
			case EnumPayloadValue v:
			{
				var target = MapPlace(v.Target);
				return new EnumPayloadValue(MapType(v.Type), target, MapCase(target.Type, v.Case), v.Index,
					v.SourceLocation);
			}
			
			case EnumTagValue { Type: IntegerType type } v:
				return new EnumTagValue(type, MapPlace(v.Target), v.SourceLocation);
			
			case UnaryOpValue v:
				return new UnaryOpValue(MapType(v.Type),
					v is { Op: UnaryOperation.AddressOf } or
						{ Op: UnaryOperation.Dereference, Operand: VariableValue }
						? MapPlace(v.Operand)
						: MapOperand(v.Operand), v.Op, v.SourceLocation) { IsRaw = v.IsRaw };
			
			case MetadataValue { Subject: { } subject } v:
				return v.WithSubject(v.Kind == MetadataKind.CaseTest ? MapPlace(subject) : MapOperand(subject));
			
			case ConversionValue v:
				return new ConversionValue(MapOperand(v.Source), MapConversion(v.Conversion), v.SourceLocation);
			
			case CallValue v:
				return new CallValue(MapFunction(v.Function), All(v.Arguments), v.SourceLocation)
				{
					IsPlaceOperator = v.IsPlaceOperator
				};
			
			case IndirectCallValue v:
				return new IndirectCallValue(MapOperand(v.Target), All(v.Arguments),
					(FunctionType)MapType(v.FunctionType), v.SourceLocation);
			
			case ClosureValue v:
				return new ClosureValue(MapFunction(v.Function), All(v.Captures), (ClosureType)MapType(v.Type),
					v.SourceLocation);
			
			case EnumValue v:
			{
				var type = (EnumSymbol)MapType(v.Type);
				return new EnumValue(type, MapCase(type, v.Case), All(v.Payload), v.SourceLocation);
			}
			
			case ArrayValue v:
				return new ArrayValue((ArrayType)MapType(v.Type), All(v.Elements), v.SourceLocation);
			
			case FStrValue v:
				return new FStrValue((FStrType)MapType(v.Type), v.Texts, Maybe(v.Text), Maybe(v.Values), v.Holes,
					v.SourceLocation);
			
			case FStrPartValue v:
				return new FStrPartValue(MapType(v.Type), MapOperand(v.Target), v.Part, MapOperand(v.Index),
					v.SourceLocation);
			
			case AtomicValue v:
				return new AtomicValue(v.Access, v.Ordering, Maybe(v.Pointer), v.Operation, Maybe(v.Expected),
					Maybe(v.Operand), MapType(v.Type), v.SourceLocation) { IsDiscarded = v.IsDiscarded };
			
			case BinOpValue v:
				return new BinOpValue(MapType(v.Type), MapOperand(v.Left), MapOperand(v.Right), v.Op,
					v.SourceLocation);
			
			case PointerOffsetValue v:
				return new PointerOffsetValue((PointerType)MapType(v.Type), MapOperand(v.Pointer),
					MapOperand(v.Offset), v.Op, v.SourceLocation);
			
			case PointerDifferenceValue v:
				return new PointerDifferenceValue(MapOperand(v.Left), MapOperand(v.Right),
					(PointerType)MapType(v.PointerType), v.SourceLocation);
			
			default:
				return value;
		}
		
		Value? Maybe(Value? part) => part is null ? null : MapOperand(part);
		ImmutableArray<Value> All(ImmutableArray<Value> parts) => [..parts.Select(MapOperand)];
	}
}