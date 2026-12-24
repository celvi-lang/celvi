using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed class RegisterValue(int number, Value definition)
	: Value(definition.Type, false, definition.SourceLocation)
{
	public int Number { get; } = number;
	public override Value Definition { get; } = definition;
}

public sealed class RegisterInstruction(RegisterValue register) : IInstruction
{
	public RegisterValue Register { get; } = register;
	public SourceLocation SourceLocation { get; set; } = register.SourceLocation;
}

public static class Operands
{
	public static bool IsOperand(Value value) => value switch
	{
		RegisterValue or SizeOfValue or AlignOfValue or ValueParameterValue or TypeConstantValue or FoldedValue
			or NotRunValue => true,
		MetadataValue v => v.Subject is null || IsOperand(v.Subject) || IsRootAddress(v.Subject),
		MoveValue v => IsFlatPlace(v.Place),
		_ => value.IsConstant || IsRootAddress(value)
	};
	
	private static bool IsRootAddress(Value value) => value is UnaryOpValue
	{
		Op: UnaryOperation.AddressOf, Operand: var place
	} && IsRootField(place);
	
	private static bool IsRootField(Value place) => place is VariableValue or GlobalValue ||
	                                                place is AccessValue { Member: FieldSymbol } v &&
	                                                IsRootField(v.Target);
	
	public static bool IsFlatPlace(Value value) => value switch
	{
		VariableValue or GlobalValue => true,
		UnaryOpValue { Op: UnaryOperation.Dereference } v => v.Operand is VariableValue || IsOperand(v.Operand),
		IndexerValue v => IsFlatBase(v.Target) && IsOperand(v.Index),
		AccessValue v => IsFlatBase(v.Target),
		EnumPayloadValue v => IsFlatBase(v.Target),
		_ => false
	};
	
	private static bool IsFlatBase(Value value) => IsFlatPlace(value) || IsOperand(value);
	
	public static bool IsFlat(Value operation) => operation switch
	{
		AssignValue v => IsFlatPlace(v.Left) && (IsFlatPlace(v.Right) || IsFlat(v.Right)),
		_ => IsOperand(operation) || IsFlatPlace(operation) || operation switch
		{
			UnaryOpValue { Op: UnaryOperation.AddressOf } v => IsFlatPlace(v.Operand),
			EnumTagValue v => IsFlatBase(v.Target),
			MetadataValue { Subject: { } subject } => IsFlatBase(subject),
			_ => Of(operation).All(IsOperand)
		}
	};
	
	public static IEnumerable<Value> Of(IInstruction instruction) => instruction switch
	{
		RegisterInstruction i => [i.Register.Definition],
		LocalVarInstruction i => [i.Initializer],
		ExpressionInstruction i => [i.Value],
		DropInstruction i => i.Guard is { } guard ? [i.Value, guard] : [i.Value],
		DropElementsInstruction i => new[] { i.Array, i.Guard, i.Flags }.OfType<Value>(),
		_ => []
	};
	
	public static IEnumerable<Value> Of(IBlockTerminator terminator) => terminator switch
	{
		ReturnTerminator { Value: { } value } => [value],
		ConditionalBranchTerminator branch => [branch.Condition],
		SwitchTerminator branch => [branch.Value],
		_ => []
	};
	
	public static IEnumerable<Value> Of(Value value) => value switch
	{
		MoveValue v => [v.Place],
		ConversionValue v => [v.Source],
		CallValue v => v.Arguments,
		IndirectCallValue v => [v.Target, ..v.Arguments],
		ClosureValue v => v.Captures,
		IndexerValue v => [v.Target, v.Index],
		AccessValue v => [v.Target],
		EnumValue v => v.Payload,
		EnumTagValue v => [v.Target],
		EnumPayloadValue v => [v.Target],
		ArrayValue v => v.Elements,
		FStrValue v => new[] { v.Text, v.Values }.OfType<Value>(),
		FStrPartValue v => [v.Target, v.Index],
		AtomicValue v => new[] { v.Pointer, v.Expected, v.Operand }.OfType<Value>(),
		UnaryOpValue v => [v.Operand],
		BinOpValue v => [v.Left, v.Right],
		AssignValue v => [v.Left, v.Right],
		PointerOffsetValue v => [v.Pointer, v.Offset],
		PointerDifferenceValue v => [v.Left, v.Right],
		MetadataValue { Subject: { } subject } => [subject],
		_ => []
	};
	
	public static Value Rebuild(Value value, Func<Value, Value> place, Func<Value, Value> operand)
	{
		return value switch
		{
			MoveValue v => new MoveValue(place(v.Place)) { CopyWrite = v.CopyWrite },
			IndexerValue v => new IndexerValue(v.Type,
				v.Target.Type is StringType ? operand(v.Target) : place(v.Target),
				operand(v.Index), v.SourceLocation),
			AccessValue v => new AccessValue(v.Type, place(v.Target), v.Member, v.SourceLocation),
			EnumPayloadValue v => new EnumPayloadValue(v.Type, place(v.Target), v.Case, v.Index, v.SourceLocation),
			EnumTagValue { Type: IntegerType type } v => new EnumTagValue(type, place(v.Target), v.SourceLocation),
			UnaryOpValue { Op: UnaryOperation.Dereference, Operand: VariableValue } => value,
			UnaryOpValue v => new UnaryOpValue(v.Type, v.Op == UnaryOperation.AddressOf
				? place(v.Operand)
				: operand(v.Operand), v.Op, v.SourceLocation) { IsRaw = v.IsRaw },
			MetadataValue { Subject: { } subject } v => v.WithSubject(v.Kind == MetadataKind.CaseTest
				? place(subject)
				: operand(subject)),
			ConversionValue v => new ConversionValue(operand(v.Source), v.Conversion, v.SourceLocation),
			CallValue v => new CallValue(v.Function, All(v.Arguments), v.SourceLocation)
			{
				IsPlaceOperator = v.IsPlaceOperator
			},
			IndirectCallValue v => new IndirectCallValue(operand(v.Target), All(v.Arguments), v.FunctionType,
				v.SourceLocation),
			ClosureValue { Type: ClosureType type } v => new ClosureValue(v.Function, All(v.Captures), type,
				v.SourceLocation),
			EnumValue { Type: EnumSymbol type } v => new EnumValue(type, v.Case, All(v.Payload), v.SourceLocation),
			ArrayValue v => new ArrayValue(v.ArrayType, All(v.Elements), v.SourceLocation),
			FStrValue { Type: FStrType type } v => new FStrValue(type, v.Texts, Maybe(v.Text), Maybe(v.Values), v.Holes,
				v.SourceLocation),
			FStrPartValue v => new FStrPartValue(v.Type, operand(v.Target), v.Part, operand(v.Index), v.SourceLocation),
			AtomicValue v => new AtomicValue(v.Access, v.Ordering, Maybe(v.Pointer), v.Operation, Maybe(v.Expected),
				Maybe(v.Operand), v.Type, v.SourceLocation) { IsDiscarded = v.IsDiscarded },
			BinOpValue v => new BinOpValue(v.Type, operand(v.Left), operand(v.Right), v.Op, v.SourceLocation),
			PointerOffsetValue { Type: PointerType type } v => new PointerOffsetValue(type, operand(v.Pointer),
				operand(v.Offset), v.Op, v.SourceLocation),
			PointerDifferenceValue v => new PointerDifferenceValue(operand(v.Left), operand(v.Right), v.PointerType,
				v.SourceLocation),
			_ => value
		};
		
		Value? Maybe(Value? part) => part is null ? null : operand(part);
		ImmutableArray<Value> All(ImmutableArray<Value> parts) => [..parts.Select(operand)];
	}
	
	public static IEnumerable<RegisterValue> FindRegisters(IEnumerable<Value> values) => values.SelectMany(static
		value =>
		value is RegisterValue register ? [register] : FindRegisters(Of(value)));
	
	public static VariableSymbol? FindRoot(Value place) => place switch
	{
		VariableValue v => v.Variable.Symbol,
		AccessValue v => FindRoot(v.Target),
		IndexerValue v => FindRoot(v.Target),
		EnumPayloadValue v => FindRoot(v.Target),
		UnaryOpValue v => FindRoot(v.Operand),
		_ => null
	};
	
	public static bool Mentions(IInstruction instruction, VariableSymbol symbol) =>
		Of(instruction).Any(value => Mentions(value, symbol));
	
	private static bool Mentions(Value value, VariableSymbol symbol) =>
		value is VariableValue variable && variable.Variable.Symbol == symbol ||
		Of(value).Any(operand => Mentions(operand, symbol));
}