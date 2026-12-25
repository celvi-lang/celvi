using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	private Dictionary<MetadataLoop, MetadataItem> activeItems = [];
	private List<MetadataLoop> pairedLoops = [];
	
	private static bool IsMetadataPattern(ResolvedPattern pattern) =>
		pattern.AttributeLoop is not null || pattern.AttributeOwner is not null || pattern.TraitLoop is not null ||
		pattern.CaseLoop is not null || pattern.PairLoop is not null;
	
	public T InCopy<T>(TemplateBinding? copy, Func<T> evaluate)
	{
		if (copy is not { IsEmpty: false })
			return evaluate();
		
		var outer = substitution;
		var outerSiblings = siblings;
		siblings = copy.Siblings?.Invoke() ?? siblings;
		var added = new List<MetadataLoop>();
		foreach (var (loop, item) in copy.Items)
		{
			if (activeItems.TryAdd(loop, item))
				added.Add(loop);
		}
		
		var map = outer?.ToDictionary() ?? [];
		foreach (var (parameter, type) in copy.Substitution)
			map[parameter] = type;
		
		substitution = map;
		var bound = bindings.Keys.ToHashSet();
		var patterns = patternBindings.Count;
		var pairs = pairedLoops.Count;
		try
		{
			foreach (var (condition, _) in copy.Conditions.Where(static condition => condition.Holds))
				Fold(condition);
			
			return evaluate();
		}
		finally
		{
			substitution = outer;
			siblings = outerSiblings;
			foreach (var loop in added.Concat(pairedLoops.Skip(pairs)))
				activeItems.Remove(loop);
			
			pairedLoops.RemoveRange(pairs, pairedLoops.Count - pairs);
			foreach (var binding in bindings.Keys.Where(binding => !bound.Contains(binding)).ToList())
				bindings.Remove(binding);
			
			if (patternBindings.Count > patterns)
				patternBindings.RemoveRange(patterns, patternBindings.Count - patterns);
		}
	}
	
	private Constant? FoldMetadata(ResolvedMetadataExpressionNode node)
	{
		var item = node.Loop is { } loop ? FindItem(loop) : null;
		if (node.Loop is not null && item is null)
			return null;
		
		if (typePool.FoldMetadataTest(node.Kind, node.Loop, item, substitution, node.Tested, node.Described,
			    false) is { } test)
			return BoolConstant.From(test);
		
		return node.Kind switch
		{
			MetadataKind.TypeName or MetadataKind.ModulePath => FoldConcrete(node.Described!, described =>
				StringConstant.FromText(node.Type,
					TypePool.DescribeName(described, node.Kind == MetadataKind.ModulePath))),
			MetadataKind.ListLength when node.ListKind is MetadataListKind.Parameters or MetadataListKind.TypeParameters
				=>
				Integer(node.Type, TypePool.CountFunctionItems(item!, node.ListKind)),
			MetadataKind.ConstantValue => FoldStored(item!.Global!.Value.Value),
			MetadataKind.ArgumentValue => Integer(node.Type, ((ValueArgumentType)item!.Type!).Value),
			MetadataKind.ListLength when node.ListKind == MetadataListKind.Payload =>
				Integer(node.Type, item!.Case!.Fields.Length),
			MetadataKind.ListLength => FoldConcrete(node.Described!, described =>
				Integer(node.Type, typePool.CountItems(described, node.ListKind, node.View!))),
			MetadataKind.ItemName => StringConstant.FromText(node.Type, item!.Name),
			MetadataKind.Visibility when item is not null =>
				new EnumConstant(node.Type, TypePool.GetVisibility(item), []),
			MetadataKind.Visibility => FoldConcrete(node.Described!, described =>
				new EnumConstant(node.Type, TypePool.GetVisibility(described), [])),
			MetadataKind.Text => FoldText(node),
			MetadataKind.ItemIndex => Integer(node.Type, item!.Index),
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
			if (ConstantText.Print(Evaluate(node.Parts[i])) is not { } text)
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
		return new EnumConstant(enumType, item.Case!, typePool.GetPayloadTypes(enumType, item.Case!).Select(Zero));
	}
	
	private MetadataItem? FindItem(MetadataLoop loop) =>
		activeItems.GetValueOrDefault(loop) ?? (loop is { Owner: null, FixedIndex: not null }
			? typePool.FindIndexedItem(loop, activeItems, substitution)
			: null);
	
	private Constant? FoldMetadataTest(ResolvedIsExpressionNode node)
	{
		var pattern = node.Pattern;
		if (pattern.CaseLoop is { } caseLoop)
			return activeItems.GetValueOrDefault(caseLoop) is { } active && Evaluate(node.Value) is EnumConstant value
				? BoolConstant.From(value.Case.Index == active.Case!.Index)
				: null;
		
		if (pattern.PairLoop is { } paired)
			return FoldPairTest(paired);
		
		var loop = pattern.AttributeLoop ?? pattern.TraitLoop;
		var item = loop is null ? null : FindItem(loop);
		var kind = pattern.TraitLoop is null ? MetadataKind.AttributeTest : MetadataKind.TraitTest;
		if (typePool.FoldMetadataTest(kind, loop, item, substitution, pattern.TestedType, pattern.AttributeOwner,
			    pattern.IsConstantTest) is not { } matches)
			return null;
		
		if (matches && pattern.TypeBinding is { } binding)
		{
			var place = kind == MetadataKind.TraitTest
				? FindPlace(node.Value)
				: new Place(new Cell(typePool.FindAttribute(item,
					pattern.AttributeOwner is { } owner ? SubstituteType(owner) : null,
					SubstituteType(pattern.TestedType!))!.Value), []);
			
			if (place is null)
				return null;
			
			bindings[binding] = new ReferenceConstant(binding.Type, place);
			patternBindings.Add(binding);
		}
		
		return BoolConstant.From(matches);
	}
	
	private BoolConstant? FoldPairTest(MetadataLoop loop)
	{
		if (typePool.FindPairedItem(loop, activeItems, substitution) is not var (holds, item))
			return null;
		
		if (item is not null && loop.Owner is null && activeItems.TryAdd(loop, item))
		{
			substitution = typePool.ExtendCopy(substitution, loop, item);
			pairedLoops.Add(loop);
		}
		
		return BoolConstant.From(holds);
	}
	
	private PlaceStep FindLoopStep(LoopFieldSymbol field)
	{
		var item = activeItems[field.Loop];
		return field.Loop.CaseLoop is { } caseLoop
			? new PayloadStep(activeItems[caseLoop].Case!, item.Index)
			: new FieldStep(item.Field!);
	}
}