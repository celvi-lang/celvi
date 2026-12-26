using System.Text;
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
		ConstantValue v => v.ToConstant(),
		FoldedValue v => FindStored(v.Constant),
		DefaultArgumentValue v => Take(typePool.GetDefault(v.Function, v.Index)),
		ZeroValue or DefaultValue when TypePool.ContainsTypeParameters(value.Type) => null,
		ZeroValue or DefaultValue => Constant.Zero(value.Type),
		NotRunValue => BoolConstant.False,
		MoveValue v => Evaluate(v.Place),
		GlobalValue v => FindGlobal(v),
		VariableValue or EnumPayloadValue or AccessValue { Member: FieldSymbol } or
			UnaryOpValue { Op: UnaryOperation.Dereference } => Read(value),
		IndexerValue { Target.Type: StringType } v => evaluator.Index(Evaluate(v.Target), Evaluate(v.Index)),
		IndexerValue => Read(value),
		AccessValue v => FindProperty(v),
		UnaryOpValue { Op: UnaryOperation.AddressOf } v => PointTo(v),
		UnaryOpValue v => evaluator.ActiveArithmetic.Apply(v.Op, Evaluate(v.Operand), v.Type),
		BinOpValue v => evaluator.ActiveArithmetic.Apply(v.Op, Evaluate(v.Left), Evaluate(v.Right), v.Type),
		PointerOffsetValue v => evaluator.MovePointer(Evaluate(v.Pointer), Evaluate(v.Offset),
			v.Op == BinaryOperation.Subtraction),
		PointerDifferenceValue v => ConstantEvaluator.MeasureDistance(Evaluate(v.Left), Evaluate(v.Right), v.Type),
		ConversionValue { Conversion: DynConversion } v => new DynConstant(v.Type, Evaluate(v.Source)),
		ConversionValue v => evaluator.ActiveArithmetic.Convert(Evaluate(v.Source), v.Conversion),
		ArrayValue v => new ArrayConstant(v.ArrayType, v.Elements.Select(Evaluate)),
		EnumValue v => evaluator.Arithmetic.BuildCase(v.Type, v.Case, [..v.Payload.Select(Evaluate)]),
		EnumTagValue v => evaluator.Arithmetic.GetTag(Evaluate(v.Target)) is { } tag
			? new IntegerConstant(v.Type, tag)
			: null,
		SizeOfValue v => MeasureLayout(v.Target, false),
		AlignOfValue v => MeasureLayout(v.Target, true),
		FunctionReferenceValue v => evaluator.ReferenceFunction(v.Function, v.Type),
		TypeConstantValue v => Take(typePool.GetTypeConstant(v.Use)),
		FStrValue v => new TemplateConstant(v.Type, v.Texts, v.Text is null ? null : Evaluate(v.Text),
			v.Values is null ? null : Evaluate(v.Values)),
		CallValue v => Call(v),
		UndefValue => throw new AbortedEvaluation(),
		_ => null
	};
	
	private Constant? FindStored(Constant? constant)
	{
		if (constant is not ParametricConstant { Value: var node })
			return constant;
		
		if (evaluator.EvaluateInstance(node, frame.Types) is { } value)
			return value;
		
		return frame.IsExpression ? throw new NotConstantException(null, evaluator.FindFault(node, frame.Types)) : null;
	}
	
	private Constant? FindGlobal(GlobalValue value)
	{
		if (!value.Global.Symbol.IsConstant)
			return null;
		
		var global = typePool.FindGlobal(value.Global.Symbol);
		return Take(new(global?.Value ?? InvalidConstant.Instance, global?.Fault));
	}
	
	private Constant? Take(InstanceValue instance)
	{
		if (instance.Fault is not { } fault || evaluator.Wraps)
			return instance.Fold(evaluator.Wraps);
		
		throw fault.IsReported
			? new AbortedEvaluation(fault)
			: Stop(FaultKind.Panic, fault.Message, fault.Location);
	}
	
	private Constant? MeasureLayout(TypeSymbol type, bool isAlignment)
	{
		if (evaluator.MeasureLayout(type, isAlignment) is { } bytes)
			return new IntegerConstant(NativeSymbols.UIntSize, bytes);
		
		return TypePool.ContainsTypeParameters(type) ? null : InvalidConstant.Instance;
	}
	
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
			return typePool.FoldFunction(function.Symbol);
		
		if (IsPanic(function))
			throw Stop(FaultKind.Panic, call.Arguments is [var message, _] ? Describe(Evaluate(message)) ?? "" : "",
				call.SourceLocation);
		
		if (function.TypeArguments.Any(TypePool.ContainsTypeParameters))
			return null;
		
		var arguments = call.Arguments.Select(Evaluate).ToArray();
		if (!typePool.IsConstantCall(function))
			throw frame.IsExpression
				? new NotConstantException()
				: new EvaluationFault(FaultKind.Unsupported, "", call.SourceLocation)
				{
					Function = frame.Name, Detail = DescribeMissingConformance(function)
				};
		
		if (function.Symbol.IsDefaultConstructor)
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
		var message = DescribeFailure(value);
		if (frame.IsExpression)
			return new NotConstantException(DescribeError(value),
				message is null ? null : new StaticFault(message, value.SourceLocation));
		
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
		EnumValue { Payload: [var payload] } v =>
			evaluator.DescribeCaseError(v.Type, v.Case, Evaluate(payload), Locate(payload, v)),
		_ => null
	};
	
	private static SourceLocation Locate(Value operand, Value operation) =>
		operand.SourceLocation == SourceLocation.None ? operation.SourceLocation : operand.SourceLocation;
	
	private string? DescribeFailure(Value value) => value switch
	{
		IndexerValue => PanicMessages.IndexOutOfBounds,
		ConversionValue v => PanicMessages.Describe(v.Conversion),
		EnumValue v => PanicMessages.DescribeCase(v.Type, v.Case),
		BinOpValue v => PanicMessages.Describe(v.Op, Evaluate(v.Right), v.Type),
		UnaryOpValue { Op: UnaryOperation.Negation } => PanicMessages.NegationOverflow,
		UnaryOpValue or PointerOffsetValue or PointerDifferenceValue => PanicMessages.ConstantOverflow,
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