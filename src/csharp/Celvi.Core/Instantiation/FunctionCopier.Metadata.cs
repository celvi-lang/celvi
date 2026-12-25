using System.Globalization;
using System.Numerics;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Instantiation;

public sealed partial class FunctionCopier
{
	private bool IsOpen(Value value) => value is MetadataValue v &&
	                                    (v.Loop is null
		                                    ? _mayBeOpen && v.Described is { } described &&
		                                      TypePool.ContainsTypeParameters(MapType(described))
		                                    : !items.ContainsKey(v.Loop) || v.Parts.Any(IsOpen));
	
	private Value CopyMetadata(MetadataValue v)
	{
		var item = v.Loop is null ? null : items[v.Loop];
		var type = MapType(v.Type);
		var location = v.SourceLocation;
		return v.Kind switch
		{
			MetadataKind.TypeName or MetadataKind.ModulePath or MetadataKind.ItemName or MetadataKind.Text =>
				new ConstantValue(type, StringConstant.FromText(type, DescribeText(v)).Value),
			MetadataKind.ListLength or MetadataKind.ItemIndex or MetadataKind.ArgumentValue =>
				CreateInteger(v, CountLength(v)!.Value),
			MetadataKind.Visibility => new FoldedValue(new EnumConstant(type,
					item is null ? TypePool.GetVisibility(MapType(v.Described!)) : TypePool.GetVisibility(item), []),
				location),
			MetadataKind.CaseValue => new EnumValue((EnumSymbol)type, item!.Case!,
				_typePool.GetPayloadTypes((EnumSymbol)type, item.Case!).Select(static part => new DefaultValue(part)),
				location),
			MetadataKind.CaseTest => TestCase(MapPlace(v.Subject!), item!.Case!),
			MetadataKind.FunctionValue => new FunctionReferenceValue(
				Forwarders.SkipUnneeded(FindItemFunction(v), _typePool), type, location),
			MetadataKind.ConstantValue => new GlobalValue(MapGlobal(item!.Global!.Value), location),
			MetadataKind.VariableAddress => new UnaryOpValue(type, v.Loop!.SplicedParameters is { } parameters
				? new VariableValue(new(parameters[item!.Index], item.Type!), location)
				: new GlobalValue(MapGlobal(item!.Global!.Value), location), UnaryOperation.AddressOf, location),
			MetadataKind.AttributeAddress => _typePool.FindAttribute(item,
				v.Described is null ? null : MapType(v.Described), MapType(v.Tested!)) is { } attribute
				? new UnaryOpValue(type, new FoldedValue(attribute.Value, location), UnaryOperation.AddressOf, location)
				: new ConstantValue(type, null),
			_ when KeepsNames => v,
			_ => throw new InvalidOperationException()
		};
	}
	
	private FoldedValue CreateInteger(Value value, BigInteger number) =>
		new(new IntegerConstant(MapType(value.Type), number), value.SourceLocation);
	
	private BinOpValue TestCase(Value subject, EnumCaseSymbol enumCase)
	{
		var enumType = (EnumSymbol)subject.Type;
		var tagType = _typePool.GetTagType(enumType);
		var location = subject.SourceLocation;
		var tag = AddRegister(new EnumTagValue(tagType, subject, location), location);
		return new BinOpValue(NativeSymbols.Bool, tag,
			new FoldedValue(new IntegerConstant(tagType, _typePool.GetCaseValue(enumType, enumCase)), location),
			BinaryOperation.Equal, location);
	}
	
	private FunctionInfo FindBoundFunction(MetadataValue method) => method.Kind == MetadataKind.BoundSetter
		? MapFunction(items[method.Loop!].Setter!.Value)
		: FindItemFunction(method);
	
	private FunctionInfo FindItemFunction(MetadataValue v)
	{
		var function = items[v.Loop!].Function!.Value;
		return MapFunction(v.Described is { } standIn && v.Loop!.FindInstantiation(standIn) is { } instantiation
			? _typePool.InstantiateItem(MapType(v.Loop.Described), function,
				[..instantiation.Arguments.Select(MapType)])!.Value
			: function);
	}
	
	private bool? Decide(Value value) => value.Definition switch
	{
		ConstantValue { Value: bool holds } => holds,
		MetadataValue { Kind: MetadataKind.PairTest, Loop: { } paired } =>
			_typePool.FindPairedItem(paired, items, types)?.Holds,
		MetadataValue v => _typePool.FoldMetadataTest(v.Kind, v.Loop,
			v.Loop is null ? null : items.GetValueOrDefault(v.Loop), types, v.Tested, v.Described, v.IsConstantTest),
		BinOpValue v when CountLength(v.Left) is { } left && CountLength(v.Right) is { } right => v.Op switch
		{
			BinaryOperation.Equal => left == right,
			BinaryOperation.NotEqual => left != right,
			BinaryOperation.Greater => left > right,
			BinaryOperation.GreaterEqual => left >= right,
			BinaryOperation.Less => left < right,
			BinaryOperation.LessEqual => left <= right,
			_ => null
		},
		_ => null
	};
	
	private BigInteger? CountLength(Value value) => value.Definition switch
	{
		ConstantValue { Value: BigInteger constant } => constant,
		FoldedValue { Constant: IntegerConstant constant } => constant.Value,
		ConversionValue v => CountLength(v.Source),
		VariableValue
		{
			Variable.Symbol: LocalVariableSymbol
			{
				ConstantValue: ParametricConstant
				{
					Value: ResolvedMetadataExpressionNode { Kind: MetadataKind.ItemIndex, Loop: { } position }
				}
			}
		} => items.GetValueOrDefault(position)?.Index,
		MetadataValue { Kind: MetadataKind.ListLength, Loop: null } v =>
			_typePool.CountItems(MapType(v.Described!), v.ListKind, v.View!),
		MetadataValue { Loop: { } loop } v when items.TryGetValue(loop, out var item) => v.Kind switch
		{
			MetadataKind.ItemIndex => item.Index,
			MetadataKind.ArgumentValue => (item.Type as ValueArgumentType)?.Value,
			MetadataKind.ListLength => CountListItems(v, item),
			_ => null
		},
		_ => null
	};
	
	private BigInteger CountListItems(MetadataValue v, MetadataItem item) => v.ListKind switch
	{
		MetadataListKind.Parameters or MetadataListKind.TypeParameters => TypePool.CountFunctionItems(item, v.ListKind),
		MetadataListKind.Payload => item.Case!.Fields.Length,
		_ => _typePool.CountItems(MapType(v.Described!), v.ListKind, v.View!)
	};
	
	private string DescribeText(Value part) => part switch
	{
		MetadataValue { Kind: MetadataKind.TypeName or MetadataKind.ModulePath } name =>
			TypePool.DescribeName(MapType(name.Described!), name.Kind == MetadataKind.ModulePath),
		MetadataValue { Kind: MetadataKind.ItemName, Loop: { } loop } => items[loop].Name,
		MetadataValue { Kind: MetadataKind.Text } text => string.Concat(text.Parts
			.Select((inner, i) => DescribeText(inner) + text.Texts[i + 1])
			.Prepend(text.Texts[0])),
		_ => CountLength(part)?.ToString(CultureInfo.InvariantCulture) ?? throw new InvalidOperationException()
	};
}