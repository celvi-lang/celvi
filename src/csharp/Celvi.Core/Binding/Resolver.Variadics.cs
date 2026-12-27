using System.Collections.Immutable;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private static readonly NativeConversion _boolPromotion =
		new(NativeSymbols.Bool, NativeSymbols.Int32, ConversionKind.Implicit, 0);
	
	public IResolvedExpressionNode Visit(SpreadExpressionNode node) =>
		Error(node, "Cannot spread arguments into calls without variadic parameters");
	
	private ResolvedInvalidExpressionNode? RejectSpread(CallExpressionNode node, IReadOnlyList<ICallable> candidates)
	{
		var index = FindSpread(node.Arguments);
		if (index < 0)
			return null;
		
		var spread = node.Arguments[index];
		var variadic = candidates.Where(static candidate => candidate.HasVariadicParameter).ToList();
		if (variadic.Count == 0)
			return Error(node, candidates.Any(static candidate => candidate.IsVariadic)
				? "Cannot spread arguments into 'ext' functions"
				: "Cannot spread arguments into calls without variadic parameters", spread);
		
		if (variadic.Any(candidate => index == candidate.ParameterTypes.Length - 1 &&
		                              node.Arguments.Length == index + 1))
			return null;
		
		return variadic.Any(candidate => index >= candidate.ParameterTypes.Length - 1)
			? Error(node, "Cannot combine spread arguments with other variadic arguments", spread)
			: null;
	}
	
	private static ImmutableArray<IExpressionNode> Unspread(ImmutableArray<IExpressionNode> arguments) =>
		[..arguments.Select(static argument => argument is SpreadExpressionNode spread ? spread.Value : argument)];
	
	private static int FindSpread(ImmutableArray<IExpressionNode> arguments) => arguments
		.Select(static (argument, i) => argument is SpreadExpressionNode ? i : -1)
		.FirstOrDefault(static i => i >= 0, -1);
	
	private IResolvedExpressionNode CreatePack(TypeSymbol type, TypeSymbol element,
		IReadOnlyList<IResolvedExpressionNode> values, IExpressionNode syntax)
	{
		IResolvedExpressionNode[] parts =
		[
			new ResolvedPackExpressionNode(_typePool.GetPointerType(element), element, values, syntax),
			MaterializeLiteral(syntax, NativeSymbols.UIntSize, values.Count)
		];
		
		switch (_typePool.FindRunWitness(type, element))
		{
			case FunctionWitness { Info: var constructor }:
				TrackFunctionUse(constructor, syntax);
				return new ResolvedConstructorCallExpressionNode(constructor, parts, type, syntax);
			
			case MemberwiseWitness when type is RecordSymbol record:
				return new ResolvedRecordExpressionNode(record,
					_typePool.GetMembers(record).OfType<FieldSymbol>().Zip(parts), syntax);
			
			default:
				return new ResolvedInvalidExpressionNode(syntax, type);
		}
	}
	
	private IResolvedExpressionNode PromoteVariadicArgument(IResolvedExpressionNode arg)
	{
		if (arg.Type is UntypedStringType or InterpolatedStringType)
			arg = MaterializeExpression(arg, NativeSymbols.CStr);
		
		if (arg.Type is UntypedType)
			arg = MaterializeAsDefault(arg);
		
		arg = AsPlace(arg);
		switch (arg.Type)
		{
			case NeverType:
				return arg;
			
			case PrimitiveType { Kind: PrimitiveTypeKind.Bool }:
				return new ResolvedConversionExpressionNode(arg, _boolPromotion, arg.Syntax);
			
			case IntegerStorageType type when CountBits(type) < 32:
				return new ResolvedConversionExpressionNode(arg,
					_conversionTable.FindExplicit(type, NativeSymbols.Int32)!,
					arg.Syntax);
			
			case IntegerStorageType type when CountBits(type) <= 64:
				return arg;
			
			case FloatType { Kind: PrimitiveTypeKind.Float32 } type:
				return new ResolvedConversionExpressionNode(arg,
					_conversionTable.FindImplicit(type, NativeSymbols.Float64)!,
					arg.Syntax);
			
			case FloatType { Kind: PrimitiveTypeKind.Float64 }:
				return arg;
			
			case PointerType:
			case PrimitiveType { Kind: PrimitiveTypeKind.CStr }:
			case FunctionType { IsExternal: true }:
				return arg;
			
			case EnumSymbol { IsExternal: true, HasPayload: false } enumType when
				_conversionTable.FindExplicit(enumType, _typePool.GetTagType(enumType)) is { } toTag:
				return PromoteVariadicArgument(new ResolvedConversionExpressionNode(arg, toTag, arg.Syntax));
			
			case EnumSymbol { IsMatch: true } enumType when _typePool.GetMatchedType(enumType) is PointerType matched &&
			                                                _conversionTable.FindExplicit(enumType, matched) is
				                                                { } unwrap:
				return new ResolvedConversionExpressionNode(arg, unwrap, arg.Syntax);
			
			case var type when TypePool.ContainsInvalid(type):
				return arg;
			
			default:
				return Retain(arg, Error(arg.Syntax, $"Cannot pass '{arg.Type.Name}' values to variadic functions",
					NativeSymbols.Invalid));
		}
	}
	
	private uint CountBits(TypeSymbol type) => _arithmetic.CountBits(type);
}