using System.Globalization;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	private Constant? Fold(IResolvedExpressionNode node)
	{
		if (!scope.IsEmpty)
			return FoldUncached(node);
		
		if (_cache.TryGetValue(node, out var cached))
		{
			typePool.Reads?.Recall(AnswerKind.FoldedExpression, node);
			return cached;
		}
		
		return _cache[node] = FoldTracked(node);
	}
	
	private Constant? FoldTracked(IResolvedExpressionNode node) =>
		typePool.Track(AnswerKind.FoldedExpression, node, () => FoldUncached(node));
	
	private Constant? FoldUncached(IResolvedExpressionNode node) => node switch
	{
		ResolvedInvalidExpressionNode => InvalidConstant.Instance,
		ResolvedLiteralExpressionNode n => FoldLiteral(n),
		ResolvedUnaryOpExpressionNode n => FoldUnary(n),
		ResolvedBinaryOpExpressionNode n => FoldBinary(n),
		ResolvedChainedExpressionNode n => FoldChain(n),
		ResolvedConversionExpressionNode n => FoldAll([n.Source], values => Convert(values[0], n.Conversion)),
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol symbol } when
			scope.Bindings.TryGetValue(symbol, out var bound) => bound,
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { ConstantValue: { } value } } => FoldStored(value),
		ResolvedGlobalExpressionNode { Symbol: { IsConstant: true } global } => FoldGlobal(global),
		ResolvedTypeConstantExpressionNode n => FoldTypeConstant(n),
		ResolvedDefaultArgumentExpressionNode n =>
			typePool.GetDefault(SubstituteFunction(n.Function), n.Index).Fold(Wraps),
		ResolvedValueParameterExpressionNode n when scope.Types is not null &&
		                                            typePool.SubstituteParameter(n.Parameter, scope.Types) is
			                                            ValueArgumentType { Value: var value } => new IntegerConstant(
			n.Type, value),
		ResolvedSizeOfExpressionNode n when scope.Types is not null => FoldLayout(n.Target, false),
		ResolvedAlignOfExpressionNode n when scope.Types is not null => FoldLayout(n.Target, true),
		ResolvedAccessExpressionNode n => FoldAccess(n),
		ResolvedIndexerExpressionNode n => FoldAll([n.Target, n.Index], values => Index(values[0], values[1])),
		ResolvedRecordExpressionNode { Type: RecordSymbol { IsUnion: true }, Fields: [var (_, value)] } n =>
			FoldAll([value], values => BuildUnion(SubstituteType(n.Type), values[0])),
		ResolvedRecordExpressionNode n => FoldAll(n.Fields.Select(static f => f.Value),
			values => values.Length == 0
				? new ZeroConstant(SubstituteType(n.Type))
				: new RecordConstant(SubstituteType(n.Type), values)),
		ResolvedArrayExpressionNode { Type: ArrayType } n =>
			FoldAll(n.Values, values => new ArrayConstant((ArrayType)SubstituteType(n.Type), values)),
		ResolvedConstructorCallExpressionNode { Arguments.IsEmpty: true } n when
			n.Function.Symbol.IsDefaultConstructor => Constant.Zero(SubstituteType(n.Type)),
		ResolvedFunctionCallExpressionNode n when TypePool.FoldsAsConstant(n.Function.Symbol) =>
			typePool.FoldFunction(typePool.FindFunctionCopy(n.Function, scope.Siblings, scope.Items).Symbol),
		ResolvedOwnExpressionNode n => Fold(n.Value),
		ResolvedTemporaryExpressionNode n => Fold(n.Value),
		ResolvedNewExpressionNode n when SubstituteType(n.Type) is var type &&
		                                 !TypePool.ContainsTypeParameters(type) &&
		                                 typePool.FindNewConstructor(type) is null => Constant.Zero(type),
		ResolvedFunctionReferenceExpressionNode n => ReferenceFunction(SubstituteFunction(n.Function),
			SubstituteType(n.Type)),
		ResolvedEnumCaseExpressionNode n =>
			FoldAll(n.Payload, values => Arithmetic.BuildCase(SubstituteType(n.Type), n.Case, [..values])),
		ResolvedMetadataExpressionNode n => FoldMetadata(n),
		ResolvedIsExpressionNode n when IsMetadataPattern(n.Pattern) => FoldMetadataTest(n),
		ResolvedIsExpressionNode { Pattern.HasBindings: false } n => FoldIs(n),
		ResolvedMatchExpressionNode n => FoldMatch(n),
		_ => null
	};
	
	private Constant? FoldAll(IEnumerable<IResolvedExpressionNode> operands, Func<Constant[], Constant?> fold)
	{
		var values = new List<Constant>();
		var isConstant = true;
		
		foreach (var operand in operands)
		{
			switch (Fold(operand))
			{
				case InvalidConstant:
					return InvalidConstant.Instance;
				
				case { } value:
					values.Add(value);
					break;
				
				default:
					isConstant = false;
					break;
			}
		}
		
		return isConstant ? fold(values.ToArray()) : null;
	}
	
	public static IEnumerable<IResolvedExpressionNode> GetOperands(IResolvedExpressionNode node) => node switch
	{
		ResolvedUnaryOpExpressionNode n => [n.Operand],
		ResolvedBinaryOpExpressionNode n => [n.Left, n.Right],
		ResolvedChainedExpressionNode n => n.Operands,
		ResolvedConversionExpressionNode n => [n.Source],
		ResolvedTemporaryExpressionNode n => [n.Value],
		ResolvedAccessExpressionNode n => [n.Target],
		ResolvedIndexerExpressionNode n => [n.Target, n.Index],
		ResolvedRecordExpressionNode n => n.Fields.Select(static f => f.Value),
		ResolvedEnumCaseExpressionNode n => n.Payload,
		ResolvedIsExpressionNode n => [n.Value],
		ResolvedMatchExpressionNode n => [n.Value],
		ResolvedArrayExpressionNode n => n.Values,
		_ => []
	};
	
	private Constant? FoldTypeConstant(ResolvedTypeConstantExpressionNode node)
	{
		var use = TypePool.FindConstantCopy(scope.Types is null
			? node.Use
			: typePool.Substitute(node.Use, scope.Types), scope.Siblings, scope.Items);
		
		return typePool.GetTypeConstant(use).Fold(Wraps);
	}
	
	private Constant? FoldGlobal(GlobalSymbol global)
	{
		var isInstance = global is { ContainingType: NamedTypeSymbol { IsGenericInstance: true } };
		if (isInstance && scope.Types is not null)
			global = typePool.SubstituteStatic(global, scope.Types, scope.Items);
		
		return typePool.FindGlobal(global) switch
		{
			{ Fault: { } fault } => Wraps ? fault.Wrapped : null,
			{ Value: ParametricConstant } when isInstance => null,
			{ Value: { } value } => FoldStored(value),
			_ => InvalidConstant.Instance
		};
	}
	
	private Constant? FoldStored(Constant? value) => value switch
	{
		ParametricConstant parametric when scope.Types is not null => Run(parametric.Value).Value,
		ParametricConstant => null,
		_ => value
	};
	
	private TypeSymbol SubstituteType(TypeSymbol type) =>
		scope.Types is null ? typePool.SubstituteKnown(type) : typePool.Substitute(type, scope.Types);
	
	private FunctionInfo SubstituteFunction(FunctionInfo function)
	{
		function = typePool.FindFunctionCopy(function, scope.Siblings, scope.Items);
		return scope.Types is null ? function : typePool.SubstituteFunction(function, scope.Types);
	}
	
	private IntegerConstant? FoldLayout(TypeSymbol target, bool isAlignment) =>
		MeasureLayout(typePool.Substitute(target, scope.Types!), isAlignment) is { } bytes
			? new IntegerConstant(NativeSymbols.UIntSize, bytes)
			: null;
	
	private static Constant? FoldLiteral(ResolvedLiteralExpressionNode node) => node.Type switch
	{
		IntegerStorageType or UntypedIntegerType when node.IntegerValue is { } value =>
			new IntegerConstant(node.Type, value),
		FloatType or UntypedFloatType when node.Value is double value => new FloatConstant(node.Type, value),
		UntypedFloatType when node.Value is string text =>
			new FloatConstant(node.Type, double.Parse(text, CultureInfo.InvariantCulture)),
		PrimitiveType { Kind: PrimitiveTypeKind.Bool } when node.Value is bool value => BoolConstant.From(value),
		UntypedNullType or TypeParameterSymbol { HasNull: true } => new NullConstant(node.Type),
		_ when TypePool.TakesNullLiteral(node.Type) && node.Value is null => new NullConstant(node.Type),
		StringType or UntypedStringType when node.Value is { } value => new StringConstant(node.Type, value),
		InvalidType => InvalidConstant.Instance,
		_ => null
	};
	
	private Constant? FoldUnary(ResolvedUnaryOpExpressionNode node)
	{
		if (node.Operation is not NativeImpl native)
			return null;
		
		var operation = OperationMapping.ToUnaryOperation(native.Op);
		if (operation == UnaryOperation.Dereference)
			return FoldAll([node.Operand],
				values => values[0] is ReferenceConstant pointer ? Read(pointer.Place) : null);
		
		if (operation == UnaryOperation.AddressOf)
			return null;
		
		return FoldAll([node.Operand], values => ActiveArithmetic.Apply(operation, values[0], node.Type));
	}
	
	private Constant? FoldBinary(ResolvedBinaryOpExpressionNode node)
	{
		if (node.Operation is not { } operation)
			return null;
		
		if (operation is not NativeImpl { Op: TokenType.OpAmpersandAmpersand or TokenType.OpBarBar })
			return FoldAll([node.Left, node.Right], values => Apply(operation, values[0], values[1], node.Type));
		
		var left = Fold(node.Left);
		return Decides(left, node) || left is InvalidConstant
			? left
			: FoldAll([node.Right], values => left is null ? null : Apply(operation, left, values[0], node.Type));
	}
	
	private static bool Decides(Constant? left, ResolvedBinaryOpExpressionNode node) =>
		(left, node.Operation) is (BoolConstant { Value: false }, NativeImpl { Op: TokenType.OpAmpersandAmpersand })
		or (BoolConstant { Value: true }, NativeImpl { Op: TokenType.OpBarBar });
	
	private Constant? FoldChain(ResolvedChainedExpressionNode node) => FoldAll(node.Operands, values =>
	{
		for (var i = 0; i < node.Links.Length; i++)
		{
			var link = node.Links[i];
			if (link.Operation is not { } operation || ConvertOperand(values[i], link.LeftConversion) is not { } left ||
			    ConvertOperand(values[i + 1], link.RightConversion) is not { } right ||
			    Apply(operation, left, right, node.Type) is not BoolConstant result)
				return null;
			
			if (!result.Value)
				return BoolConstant.False;
		}
		
		return BoolConstant.True;
	});
	
	private Constant? ConvertOperand(Constant value, Conversion? conversion) =>
		conversion is null ? value : Convert(value, conversion);
	
	private Constant? Convert(Constant value, Conversion conversion) =>
		ActiveArithmetic.Convert(value, SubstituteTypes(conversion));
	
	private Conversion SubstituteTypes(Conversion conversion) =>
		TypePool.ContainsTypeParameters(conversion.From) || TypePool.ContainsTypeParameters(conversion.To)
			? conversion.WithTypes(SubstituteType(conversion.From), SubstituteType(conversion.To))
			: conversion;
	
	private Constant? FoldAccess(ResolvedAccessExpressionNode node)
	{
		switch (node.Member)
		{
			case PropertySymbol { Getter: NativeAccessor { Intrinsic: NativeMemberIntrinsic.ArrayLength } }
				when node.Target.Type is ArrayType { Length.Sign: >= 0 } array:
				return new IntegerConstant(node.Type, array.Length);
			
			case PropertySymbol { Getter: NativeAccessor { Intrinsic: NativeMemberIntrinsic.StrByteLength } }:
				return FoldAll([node.Target], values =>
					Dereference(values[0]) is StringConstant { Value: StrValue text }
						? new IntegerConstant(node.Type, text.Length)
						: null);
			
			case FieldSymbol field:
				return FoldAll([node.Target], values => Dereference(values[0]) switch
				{
					RecordConstant record => GetField(record, FindField(record.Type, field)),
					UnionConstant union => ReadUnion(union, node.Type),
					ZeroConstant => Constant.Zero(node.Type),
					_ => null
				});
			
			default:
				return null;
		}
	}
	
	private FieldSymbol FindField(TypeSymbol type, FieldSymbol field) =>
		typePool.FindFormCopy(type, field, scope.Items) as FieldSymbol ?? field;
	
	private Constant? Apply(OperationImpl implementation, Constant left, Constant right, TypeSymbol resultType) =>
		implementation switch
		{
			NativeImpl native => ActiveArithmetic.Apply(OperationMapping.ToBinaryOperation(native.Op), left, right,
				resultType),
			PointerOffsetImpl offset => offset.IsReversed
				? MovePointer(right, left, offset.Op == TokenType.OpMinus)
				: MovePointer(left, right, offset.Op == TokenType.OpMinus),
			PointerDifferenceImpl => MeasureDistance(left, right, resultType),
			_ => null
		};
}