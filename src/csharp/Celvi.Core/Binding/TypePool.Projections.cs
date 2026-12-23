using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<MetadataProjection, TypeParameterSymbol> _metadataProjections = [];
	
	public Func<TypeSymbol, bool, BigInteger?>? MeasureLayout { get; set; }
	
	public TypeParameterSymbol? FindMetadataProjection(IResolvedExpressionNode node) => node switch
	{
		ResolvedSizeOfExpressionNode { Target: var target } when ContainsTypeParameters(target) =>
			GetMetadataProjection(new(ProjectionKind.Size, target, null)),
		ResolvedAlignOfExpressionNode { Target: var target } when ContainsTypeParameters(target) =>
			GetMetadataProjection(new(ProjectionKind.Alignment, target, null)),
		ResolvedMetadataExpressionNode { Kind: MetadataKind.ListLength, Loop: null, List: { } list, View: { } view } =>
			GetMetadataProjection(new(ProjectionKind.Length, list, view)),
		_ => null
	};
	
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
			_ => MeasureLayout?.Invoke(subject, projection.Kind == ProjectionKind.Alignment)
		};
		
		if (value is { } known)
			return GetValueArgument(known);
		
		return ContainsTypeParameters(subject is MetadataListType substitutedList ? substitutedList.Described : subject)
			? GetMetadataProjection(substituted)
			: NativeSymbols.Invalid;
	}
}