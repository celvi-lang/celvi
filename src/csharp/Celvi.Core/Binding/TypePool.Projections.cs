using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<MetadataProjection, TypeParameterSymbol> _metadataProjections = [];
	
	public TypeParameterSymbol? FindProjection(IResolvedExpressionNode node) =>
		FindConstantUse(node) is { } use ? GetConstantProjection(use) : FindMetadataProjection(node);
	
	public static TypeConstantUse? FindConstantUse(IResolvedExpressionNode node) => node switch
	{
		ResolvedTypeConstantExpressionNode { Use: var use } when ContainsTypeParameters(use) => use,
		ResolvedGlobalExpressionNode
		{
			Symbol: { IsConstant: true, Impl: null, ContainingType: NamedTypeSymbol owner } constant
		} when ContainsTypeParameters(owner) => new(owner, null, constant.Definition ?? constant),
		_ => null
	};
	
	private TypeParameterSymbol? FindMetadataProjection(IResolvedExpressionNode node) => node switch
	{
		ResolvedSizeOfExpressionNode { Target: var target } when ContainsTypeParameters(target) =>
			GetMetadataProjection(new(ProjectionKind.Size, target, null)),
		ResolvedAlignOfExpressionNode { Target: var target } when ContainsTypeParameters(target) =>
			GetMetadataProjection(new(ProjectionKind.Alignment, target, null)),
		ResolvedMetadataExpressionNode { Kind: MetadataKind.ListLength, Loop: null, List: { } list, View: { } view } =>
			GetMetadataProjection(new(ProjectionKind.Length, list, view)),
		_ => null
	};
	
	public static TypeParameterSymbol FindProjectedParameter(TypeParameterSymbol projection)
	{
		var subject = projection.ConstantOwner ?? projection.Projection!.Subject;
		return FindTypeParameters(subject is MetadataListType list ? list.Described : subject).First();
	}
	
	private TypeParameterSymbol GetMetadataProjection(MetadataProjection projection)
	{
		if (_metadataProjections.TryGetValue(projection, out var existing))
			return existing;
		
		var name = projection.Kind switch
		{
			ProjectionKind.Size => $"sizeOf({projection.Subject.Name})",
			ProjectionKind.Alignment => $"alignOf({projection.Subject.Name})",
			_ => $"{projection.Subject.Name}.length"
		};
		
		return _metadataProjections[projection] = new TypeParameterSymbol(name, [])
		{
			IsValue = true,
			ValueType = NativeSymbols.UIntSize,
			Projection = projection
		};
	}
	
	private TypeSymbol SubstituteProjection(TypeParameterSymbol parameter, MetadataProjection projection,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var subject = projection.Subject is MetadataListType list
			? GetMetadataListType(Substitute(list.Described, map), list.Kind, list.Member)
			: Substitute(projection.Subject, map);
		
		if (subject == projection.Subject)
			return parameter;
		
		var substituted = projection with { Subject = subject };
		var value = subject switch
		{
			MetadataListType { Described: var described } when ContainsTypeParameters(described) => null,
			MetadataListType { Described: var described, Kind: var kind } =>
				CountItems(described, kind, projection.View!),
			_ when ContainsTypeParameters(subject) => null,
			_ => Declarations!.Evaluator.MeasureLayout(subject, projection.Kind == ProjectionKind.Alignment)
		};
		
		if (value is { } known)
			return GetValueArgument(known);
		
		return ContainsTypeParameters(subject is MetadataListType substitutedList ? substitutedList.Described : subject)
			? GetMetadataProjection(substituted)
			: NativeSymbols.Invalid;
	}
}