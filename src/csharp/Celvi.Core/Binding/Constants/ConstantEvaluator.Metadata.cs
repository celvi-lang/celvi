using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	private static bool IsMetadataPattern(ResolvedPattern pattern) =>
		pattern.AttributeLoop is not null || pattern.AttributeOwner is not null || pattern.TraitLoop is not null ||
		pattern.CaseLoop is not null || pattern.PairLoop is not null;
	
	private Constant? FoldMetadata(ResolvedMetadataExpressionNode node)
	{
		var item = node.Loop is { } loop ? FindItem(loop) : null;
		if (node.Loop is not null && item is null)
			return null;
		
		if (typePool.FoldMetadataTest(node.Kind, node.Loop, item, scope.Types, node.Tested, node.Described,
			    false) is { } test)
			return BoolConstant.From(test);
		
		return node.Kind switch
		{
			MetadataKind.TypeName or MetadataKind.ModulePath => FoldConcrete(node.Described!, described =>
				StringConstant.FromText(node.Type,
					TypePool.DescribeName(described, node.Kind == MetadataKind.ModulePath))),
			MetadataKind.ListLength when node.ListKind is MetadataListKind.Parameters or MetadataListKind.TypeParameters
				=>
				new IntegerConstant(node.Type, TypePool.CountFunctionItems(item!, node.ListKind)),
			MetadataKind.ConstantValue => FoldStored(item!.Global!.Value.Value),
			MetadataKind.ArgumentValue => new IntegerConstant(node.Type, ((ValueArgumentType)item!.Type!).Value),
			MetadataKind.ListLength when node.ListKind == MetadataListKind.Payload =>
				new IntegerConstant(node.Type, item!.Case!.Fields.Length),
			MetadataKind.ListLength => FoldConcrete(node.Described!, described =>
				new IntegerConstant(node.Type, typePool.CountItems(described, node.ListKind, node.View!))),
			MetadataKind.ItemName => StringConstant.FromText(node.Type, item!.Name),
			MetadataKind.Visibility when item is not null =>
				new EnumConstant(node.Type, TypePool.GetVisibility(item), []),
			MetadataKind.Visibility => FoldConcrete(node.Described!, described =>
				new EnumConstant(node.Type, TypePool.GetVisibility(described), [])),
			MetadataKind.Text => FoldText(node),
			MetadataKind.ItemIndex => new IntegerConstant(node.Type, item!.Index),
			MetadataKind.CaseValue => FoldCaseValue(node, item!),
			MetadataKind.FunctionValue => new FunctionConstant(
				node.Described is { } standIn && node.Loop!.FindInstantiation(standIn) is { } instantiation
					? typePool.InstantiateItem(SubstituteType(node.Loop.Described), item!.Function!.Value,
						[..instantiation.Arguments.Select(SubstituteType)])!.Value
					: item!.Function!.Value, SubstituteType(node.Type)),
			_ => null
		};
	}
	
	private StringConstant? FoldText(ResolvedMetadataExpressionNode node)
	{
		var texts = new List<string> { node.Texts[0] };
		for (var i = 0; i < node.Parts.Length; i++)
		{
			if (ConstantText.Print(Fold(node.Parts[i])) is not { } text)
				return null;
			
			texts.Add(text);
			texts.Add(node.Texts[i + 1]);
		}
		
		return StringConstant.FromText(node.Type, string.Concat(texts));
	}
	
	private Constant? FoldConcrete(TypeSymbol type, Func<TypeSymbol, Constant> fold) =>
		SubstituteType(type) is var concrete && !TypePool.ContainsTypeParameters(concrete) ? fold(concrete) : null;
	
	private EnumConstant FoldCaseValue(ResolvedMetadataExpressionNode node, MetadataItem item)
	{
		var enumType = (EnumSymbol)SubstituteType(node.Type);
		return new EnumConstant(enumType, item.Case!,
			typePool.GetPayloadTypes(enumType, item.Case!).Select(Constant.Zero));
	}
	
	private MetadataItem? FindItem(MetadataLoop loop) =>
		scope.Items.GetValueOrDefault(loop) ?? (loop is { Owner: null, FixedIndex: not null }
			? typePool.FindIndexedItem(loop, scope.Items, scope.Types)
			: null);
	
	private Constant? FoldMetadataTest(ResolvedIsExpressionNode node)
	{
		var pattern = node.Pattern;
		if (pattern.CaseLoop is { } caseLoop)
			return scope.Items.GetValueOrDefault(caseLoop) is { } active && Fold(node.Value) is EnumConstant value
				? BoolConstant.From(value.Case.Index == active.Case!.Index)
				: null;
		
		if (pattern.PairLoop is { } paired)
			return FoldPairTest(paired);
		
		var loop = pattern.AttributeLoop ?? pattern.TraitLoop;
		var item = loop is null ? null : FindItem(loop);
		var kind = pattern.TraitLoop is null ? MetadataKind.AttributeTest : MetadataKind.TraitTest;
		if (typePool.FoldMetadataTest(kind, loop, item, scope.Types, pattern.TestedType, pattern.AttributeOwner,
			    pattern.IsConstantTest) is not { } matches)
			return null;
		
		if (matches && pattern.TypeBinding is { } binding)
		{
			var value = kind == MetadataKind.TraitTest
				? Fold(node.Value)
				: typePool.FindAttribute(item, pattern.AttributeOwner is { } owner ? SubstituteType(owner) : null,
					SubstituteType(pattern.TestedType!))!.Value;
			
			if (value is null or InvalidConstant)
				return null;
			
			scope = scope.Bind(binding, new ReferenceConstant(binding.Type, new(new(value), [])));
		}
		
		return BoolConstant.From(matches);
	}
	
	private BoolConstant? FoldPairTest(MetadataLoop loop)
	{
		if (typePool.FindPairedItem(loop, scope.Items, scope.Types) is not var (holds, item))
			return null;
		
		if (item is not null && loop.Owner is null && !scope.Items.ContainsKey(loop))
			scope = scope.Enter(loop, item, typePool.ExtendCopy(scope.Types, loop, item));
		
		return BoolConstant.From(holds);
	}
}