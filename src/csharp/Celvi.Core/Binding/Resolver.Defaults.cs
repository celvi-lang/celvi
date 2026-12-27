using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private void CompleteArguments(List<IResolvedExpressionNode> args, FunctionInfo info, CallForm form,
		CallExpressionNode node)
	{
		var omitted = Enumerable.Range(info.Signature.Defaults.Length - form.Omitted, form.Omitted);
		CompleteArguments(args, info.Signature.ParameterTypes,
			[..omitted.Select(index => ResolveDefault(info, index, node))], form, node);
	}
	
	private void CompleteArguments(List<IResolvedExpressionNode> args, ImmutableArray<TypeSymbol> parameterTypes,
		ImmutableArray<IResolvedExpressionNode> defaults, CallForm form, CallExpressionNode node)
	{
		var packed = args.GetRange(args.Count - form.Packed, form.Packed);
		args.RemoveRange(args.Count - form.Packed, form.Packed);
		args.AddRange(defaults);
		
		if (form.Element is { } element)
			args.Add(CreatePack(parameterTypes[^1], element, packed, packed is [var first, ..] ? first.Syntax : node));
	}
	
	private IResolvedExpressionNode ResolveDefault(FunctionInfo info, int index, CallExpressionNode node)
	{
		var signature = info.Signature;
		var position = signature.RequiredCount + index;
		var type = signature.ParameterTypes[position];
		var (value, fault) = _typePool.GetDefault(info, index);
		if (fault is { IsCyclic: true })
			return new ResolvedInvalidExpressionNode(node, type);
		
		if (fault is { } failure)
			return Error(node, new Diagnostic(DiagnosticSeverity.Error, node.SourceLocation,
				$"The default value of '{info.Symbol.Parameters[position].Name}' has no constant value")
			{
				Hints = [ConstantEvaluator.DescribeFault(failure, node.SourceLocation)]
			}, type);
		
		return value is ParametricConstant
			? new ResolvedDefaultArgumentExpressionNode(info, index, value.Type, node)
			: MaterializeConstant(value!, type, node);
	}
	
	private IResolvedExpressionNode MaterializeConstant(Constant constant, TypeSymbol type, IExpressionNode syntax)
	{
		switch (constant)
		{
			case IntegerConstant c when type is IntegerStorageType integer:
				return MaterializeLiteral(syntax, integer, c.Value);
			
			case FloatConstant c:
				return new ResolvedLiteralExpressionNode(type, c.Value, syntax);
			
			case BoolConstant c:
				return new ResolvedLiteralExpressionNode(type, c.Value, syntax);
			
			case StringConstant c:
				return new ResolvedLiteralExpressionNode(type, c.Value, syntax);
			
			case NullConstant:
				return new ResolvedLiteralExpressionNode(type, null, syntax);
			
			case RecordConstant c when type is RecordSymbol record:
				return new ResolvedRecordExpressionNode(record, _typePool.GetMembers(record).OfType<FieldSymbol>()
						.Zip(c.Fields,
							(field, value) => (field, MaterializeConstant(value, GetMemberType(field), syntax))),
					syntax);
			
			case ZeroConstant when type is RecordSymbol record:
				return new ResolvedRecordExpressionNode(record, [], syntax);
			
			case ArrayConstant c when type is ArrayType array:
				return new ResolvedArrayExpressionNode(array,
					c.Elements.Select(element => MaterializeConstant(element, array.ElementType, syntax)), syntax);
			
			case EnumConstant c when type is EnumSymbol enumType:
			{
				var enumCase = enumType.Cases[c.Case.Index];
				var payloadTypes = _typePool.GetPayloadTypes(enumType, enumCase);
				return new ResolvedEnumCaseExpressionNode(enumType, enumCase,
					c.Payload.Select((value, i) => MaterializeConstant(value, payloadTypes[i], syntax)), syntax);
			}
			
			case EnumTagConstant c when type is EnumSymbol enumType &&
			                            _typePool.FindCase(enumType, c.Tag) is { } tagCase:
				return new ResolvedEnumCaseExpressionNode(enumType, tagCase, [], syntax);
			
			case FunctionConstant c:
			{
				TrackFunctionUse(c.Function, syntax);
				var reference = new ResolvedFunctionReferenceExpressionNode(c.Function, GetNaturalType(c.Function),
					syntax);
				
				return reference.Type == type ? reference : CoerceToType(reference, type);
			}
			
			default:
				return new ResolvedInvalidExpressionNode(syntax, type);
		}
	}
}