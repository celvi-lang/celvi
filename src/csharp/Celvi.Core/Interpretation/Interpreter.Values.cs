using System.Text;
using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Interpretation;

internal sealed partial class Interpreter
{
	private Constant Evaluate(Value value) => Find(value) switch
	{
		null => throw Fail(value),
		InvalidConstant => throw new AbortedEvaluation(),
		var found => found
	};
	
	private Constant? Find(Value value) => value switch
	{
		RegisterValue v => frame.Registers[v.Number],
		ConstantValue v => ToConstant(v),
		FoldedValue v => FindStored(v.Constant),
		ZeroValue or DefaultValue when TypePool.ContainsTypeParameters(value.Type) => null,
		ZeroValue or DefaultValue => ConstantEvaluator.Zero(value.Type),
		NotRunValue => BoolConstant.False,
		MoveValue v => Evaluate(v.Place),
		GlobalValue v => FindGlobal(v),
		VariableValue or EnumPayloadValue or AccessValue { Member: FieldSymbol } or
			UnaryOpValue { Op: UnaryOperation.Dereference } => Read(value),
		IndexerValue { Target.Type: StringType } v => evaluator.Index(Evaluate(v.Target), Evaluate(v.Index)),
		IndexerValue => Read(value),
		AccessValue v => FindProperty(v),
		UnaryOpValue { Op: UnaryOperation.AddressOf } v => PointTo(v),
		UnaryOpValue v => evaluator.Apply(v.Op, Evaluate(v.Operand), v.Type),
		BinOpValue v => evaluator.Apply(v.Op, Evaluate(v.Left), Evaluate(v.Right), v.Type),
		PointerOffsetValue v => evaluator.MovePointer(Evaluate(v.Pointer), Evaluate(v.Offset),
			v.Op == BinaryOperation.Subtraction),
		PointerDifferenceValue v => ConstantEvaluator.MeasureDistance(Evaluate(v.Left), Evaluate(v.Right), v.Type),
		ConversionValue { Conversion: DynConversion } v => new DynConstant(v.Type, Evaluate(v.Source)),
		ConversionValue v => evaluator.Convert(Evaluate(v.Source), v.Conversion),
		ArrayValue v => new ArrayConstant(v.ArrayType, v.Elements.Select(Evaluate)),
		EnumValue v => new EnumConstant(v.Type, v.Case, v.Payload.Select(Evaluate)),
		EnumTagValue v => evaluator.GetTag(Evaluate(v.Target)) is { } tag ? new IntegerConstant(v.Type, tag) : null,
		SizeOfValue v => MeasureLayout(v.Target, false),
		AlignOfValue v => MeasureLayout(v.Target, true),
		FunctionReferenceValue v => evaluator.ReferenceFunction(v.Function, v.Type),
		TypeConstantValue v => FindStored(typePool.TypeConstantValue?.Invoke(v.Use)),
		FStrValue v => new TemplateConstant(v.Type, v.Texts, v.Text is null ? null : Evaluate(v.Text),
			v.Values is null ? null : Evaluate(v.Values)),
		CallValue v => Call(v),
		UndefValue => throw new AbortedEvaluation(),
		_ => null
	};
	
	private static Constant? ToConstant(ConstantValue value) => value switch
	{
		{ Type: IntegerStorageType } when ValueEvaluator.ToInteger(value.Value) is { } number =>
			new IntegerConstant(value.Type, number),
		{ Value: bool flag } => BoolConstant.From(flag),
		{ Value: double number } => new FloatConstant(value.Type, number) { Bits = value.FloatBits },
		{ Value: null } => new NullConstant(value.Type),
		{ Value: StrValue or byte[] or string } => new StringConstant(value.Type, value.Value),
		_ => null
	};
	
	private Constant? FindStored(Constant? constant) => constant is ParametricConstant { Value: var node }
		? typePool.FoldParametric?.Invoke(node, frame.Types, null)
		: constant;
	
	private Constant? FindGlobal(GlobalValue value) => value.Global.Symbol is { IsConstant: true } symbol
		? FindStored(getGlobalValue(symbol))
		: null;
	
	private IntegerConstant? MeasureLayout(TypeSymbol type, bool isAlignment) =>
		evaluator.MeasureLayout(type, isAlignment) is { } bytes
			? new IntegerConstant(NativeSymbols.UIntSize, bytes)
			: null;
	
	private IntegerConstant? FindProperty(AccessValue value) => value.Member switch
	{
		PropertySymbol { Getter: NativeAccessor { Intrinsic: NativeMemberIntrinsic.ArrayLength } }
			when value.Target.Type is ArrayType { Length: { Sign: >= 0 } length } => new(value.Type, length),
		PropertySymbol { Getter: NativeAccessor { Intrinsic: NativeMemberIntrinsic.StrByteLength } }
			when Evaluate(value.Target) is StringConstant { Value: StrValue text } => new(value.Type, text.Length),
		_ => null
	};
	
	private Constant? Call(CallValue call)
	{
		var function = call.Function;
		if (TypePool.FoldsAsConstant(function.Symbol))
			return evaluator.FoldFunction(function.Symbol);
		
		if (IsPanic(function))
			throw Stop(FaultKind.Panic, call.Arguments is [var message, _] ? Describe(Evaluate(message)) ?? "" : "",
				call.SourceLocation);
		
		if (function.TypeArguments.Any(TypePool.ContainsTypeParameters))
			return null;
		
		var arguments = call.Arguments.Select(Evaluate).ToArray();
		if (!typePool.IsConstantCall(function))
			throw frame.IsExpression
				? new NotConstantException(null)
				: new EvaluationFault(FaultKind.Unsupported, "", call.SourceLocation)
				{
					Function = frame.Name, Detail = DescribeMissingConformance(function)
				};
		
		if (typePool.IsDefaultConstructor(function))
			return _void;
		
		return frame.IsExpression
			? CallOutermost(function, arguments, call.SourceLocation)
			: Call(function, arguments, call.SourceLocation);
	}
	
	private static bool IsPanic(FunctionInfo function) => function.Symbol.Operator == TokenType.KeywordPanic;
	
	private string DescribeMissingConformance(FunctionInfo function) =>
		$"'{function.TypeArguments[0].Name}' doesn't implement 'const {typePool.GetTraitType(function.Symbol.Trait!,
			TypePool.GetTraitArguments(function)).Name}'";
	
	private string? Describe(Constant? message) => message switch
	{
		null => null,
		ReferenceConstant pointer => Describe(evaluator.Read(pointer.Place)),
		DynConstant value => Describe(value.Source),
		TemplateConstant { Text: { } text } => Describe(text),
		TemplateConstant template => DescribeTemplate(template),
		_ => ConstantText.Print(message)
	};
	
	private string? DescribeTemplate(TemplateConstant template)
	{
		var text = new StringBuilder(template.Texts[0]);
		var values = template.Values is ReferenceConstant pointer &&
		             evaluator.Read(pointer.Place) is ArrayConstant array
			? array.Elements
			: [];
		
		for (var i = 0; i < values.Length; i++)
		{
			if (template.Texts[2 * i + 1].Length > 0 || Describe(values[i]) is not { } part)
				return null;
			
			text.Append(part).Append(template.Texts[2 * i + 2]);
		}
		
		return text.ToString();
	}
	
	private Exception Fail(Value value)
	{
		if (frame.IsExpression)
			return new NotConstantException(DescribeError(value));
		
		var message = DescribeFailure(value);
		return new EvaluationFault(message is null ? FaultKind.Unsupported : FaultKind.Panic, message ?? "",
			value.SourceLocation)
		{
			Function = frame.Name, IsChecked = IsStatic(value)
		};
	}
	
	private Diagnostic? DescribeError(Value value) => value switch
	{
		BinOpValue v => evaluator.DescribeError(v.Op, Evaluate(v.Left), Evaluate(v.Right), v.Type, v.SourceLocation,
			Locate(v.Right, v)),
		UnaryOpValue { Op: UnaryOperation.Negation } v =>
			evaluator.DescribeNegationError(Evaluate(v.Operand), v.Type, v.SourceLocation),
		ConversionValue v => evaluator.DescribeError(v.Conversion, Evaluate(v.Source), v.SourceLocation,
			Locate(v.Source, v)),
		_ => null
	};
	
	private static SourceLocation Locate(Value operand, Value operation) =>
		operand.SourceLocation == SourceLocation.None ? operation.SourceLocation : operand.SourceLocation;
	
	private string? DescribeFailure(Value value) => value switch
	{
		IndexerValue => IndexOutOfBounds,
		ConversionValue { Conversion: EnumConversion { To: EnumSymbol { IsExternal: false } type } } =>
			$"'{type.Name}' has no case with this value",
		ConversionValue => "conversion overflow",
		BinOpValue { Op: BinaryOperation.Division or BinaryOperation.Modulo } v =>
			Evaluate(v.Right) is IntegerConstant { Value.IsZero: true } ? "division by zero" : "division overflow",
		BinOpValue { Op: BinaryOperation.Addition } => "addition overflow",
		BinOpValue { Op: BinaryOperation.Subtraction } => "subtraction overflow",
		BinOpValue { Op: BinaryOperation.Multiplication } => "multiplication overflow",
		UnaryOpValue { Op: UnaryOperation.Negation } => "negation overflow",
		BinOpValue or UnaryOpValue or PointerOffsetValue or PointerDifferenceValue => "constant overflow",
		_ => null
	};
	
	private static bool IsStatic(Value value) => value.Definition switch
	{
		ConstantValue => true,
		GlobalValue { Global.Symbol.IsConstant: true } => true,
		VariableValue
		{
			Variable.Symbol: LocalVariableSymbol { ConstantValue: not (null or ParametricConstant) }
		} => true,
		CallValue { Arguments.IsEmpty: true } call => TypePool.FoldsAsConstant(call.Function.Symbol),
		var operation and (UnaryOpValue or BinOpValue or ConversionValue) => Operands.Of(operation).All(IsStatic),
		_ => false
	};
}