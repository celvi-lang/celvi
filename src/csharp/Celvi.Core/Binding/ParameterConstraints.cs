using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed record ParameterConstraints
{
	public static ParameterConstraints None { get; } = new();
	
	public ImmutableArray<TokenType> Keywords { get; init; } = [];
	public ImmutableArray<TraitType> Traits { get; init; } = [];
	public ImmutableArray<TraitType> ConstantTraits { get; init; } = [];
	public ImmutableArray<TypeParameterSymbol> Parameters { get; init; } = [];
	public ImmutableArray<FunctionType> Functions { get; init; } = [];
	public TypeSymbol? EnumTag { get; init; }
	
	public ParameterConstraints With(ParameterConstraints added) => new()
	{
		Keywords = Unite(Keywords, added.Keywords),
		Traits = Unite(Traits, added.Traits),
		ConstantTraits = Unite(ConstantTraits, added.ConstantTraits),
		Parameters = Unite(Parameters, added.Parameters),
		Functions = Unite(Functions, added.Functions),
		EnumTag = EnumTag ?? added.EnumTag
	};
	
	private static ImmutableArray<T> Unite<T>(ImmutableArray<T> own, ImmutableArray<T> added) =>
		added.IsEmpty ? own : [..own.Concat(added).ToOrderedSet()];
}

public sealed record ParameterGroup
(
	ImmutableArray<TypeParameterSymbol> Parameters,
	ImmutableArray<TypeParameterSymbol> Derived
);