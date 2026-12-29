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
	public ImmutableArray<FunctionInfo> Constructors { get; init; } = [];
	public TypeSymbol? EnumTag { get; init; }
	
	public ParameterConstraints With(ParameterConstraints added) => new()
	{
		Keywords = Unite(Keywords, added.Keywords),
		Traits = Unite(Traits, added.Traits),
		ConstantTraits = Unite(ConstantTraits, added.ConstantTraits),
		Parameters = Unite(Parameters, added.Parameters),
		Functions = Unite(Functions, added.Functions),
		Constructors = [..Constructors, ..added.Constructors.Where(IsNewConstructor)],
		EnumTag = EnumTag ?? added.EnumTag
	};
	
	public bool Requires(TypeSymbol bound, bool isConstant) => bound switch
	{
		TraitType trait when isConstant => ConstantTraits.Contains(trait),
		TraitType trait => Traits.Contains(trait),
		TypeParameterSymbol parameter => Parameters.Contains(parameter),
		FunctionType function => Functions.Contains(function),
		_ => false
	};
	
	public bool Requires(Token keyword, TypeSymbol? tag) => Keywords.Contains(keyword.Type) &&
	                                                        (tag is null || tag == EnumTag);
	
	public bool Requires(FunctionInfo constructor) => !IsNewConstructor(constructor);
	
	private bool IsNewConstructor(FunctionInfo constructor) =>
		!Constructors.Any(existing => TypePool.MatchesConstructor(existing.Signature, constructor.Signature));
	
	private static ImmutableArray<T> Unite<T>(ImmutableArray<T> own, ImmutableArray<T> added) =>
		added.IsEmpty ? own : [..own.Concat(added).ToOrderedSet()];
}

public sealed record ParameterGroup
(
	ImmutableArray<TypeParameterSymbol> Parameters,
	ImmutableArray<TypeParameterSymbol> Derived,
	TypeSymbol? Target
);

public sealed record TargetPlace
(
	TypeSymbol Type,
	TypeParameterSymbol Declared,
	TypeParameterSymbol Parameter,
	IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> Map
);