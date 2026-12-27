using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<TypeParameterSymbol, ParameterConstraints> _writtenConstraints = [];
	private readonly Dictionary<TypeParameterSymbol, ParameterGroup> _parameterGroups = [];
	
	private ParameterConstraints GetWrittenConstraints(TypeParameterSymbol parameter)
	{
		if (Open.Bodies is { IsGenerating: true } bodies)
			bodies.RequireConstraints(parameter);
		
		return _writtenConstraints.GetValueOrDefault(parameter) ?? (parameter.Keywords.IsEmpty
			? ParameterConstraints.None
			: new() { Keywords = [..parameter.DeclaredConstraints] });
	}
	
	private void ClearConstraints()
	{
		ClearTraitAnswers();
		_groupConstraints.Clear();
		_constraints.Clear();
	}
	
	private void Constrain(TypeParameterSymbol parameter, Func<ParameterConstraints, ParameterConstraints> change)
	{
		ClearConstraints();
		_writtenConstraints[parameter] = change(GetWrittenConstraints(parameter));
		parameter.FindKeywords = FindKeywords;
	}
	
	public void SetBounds(TypeParameterSymbol parameter, ImmutableArray<TraitType> traits) =>
		Constrain(parameter, written => written with { Traits = traits });
	
	public void SetParameterBounds(TypeParameterSymbol parameter, ImmutableArray<TypeParameterSymbol> parameters) =>
		Constrain(parameter, written => written with { Parameters = parameters });
	
	public void SetFunctionBounds(TypeParameterSymbol parameter, ImmutableArray<FunctionType> functions) =>
		Constrain(parameter, written => written with { Functions = functions });
	
	public void SetEnumTag(TypeParameterSymbol parameter, TypeSymbol tag) =>
		Constrain(parameter, written => written with { EnumTag = tag });
	
	public void SetConstructorBounds(TypeParameterSymbol parameter, ImmutableArray<FunctionInfo> constructors) =>
		Constrain(parameter, written => written with { Constructors = constructors });
	
	public void AddConstantBound(TypeParameterSymbol parameter, TraitType trait) =>
		Constrain(parameter, written => written.With(new() { ConstantTraits = [trait] }));
	
	public void CopyConstantBounds(TypeParameterSymbol source, TypeParameterSymbol target)
	{
		var constants = GetConstraints(source).ConstantTraits;
		Constrain(target, written => written.With(new() { ConstantTraits = constants }));
	}
	
	public void CopyConstraints(TypeParameterSymbol source, TypeParameterSymbol target,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var copied = Substitute(GetConstraints(source) with { Traits = GetBounds(source) }, map);
		Constrain(target, written => written.With(copied));
		target.Shapes = [..target.Shapes, ..source.Shapes.Select(shape => Substitute(shape, map))];
	}
	
	public void SetParameterGroup(ParameterGroup group)
	{
		ClearConstraints();
		foreach (var derived in group.Derived)
		{
			_parameterGroups[derived] = group;
			derived.FindKeywords = FindKeywords;
		}
	}
	
	private ParameterConstraints GetDeclaredConstraints(TypeParameterSymbol parameter) =>
		_parameterGroups.TryGetValue(parameter, out var group)
			? _groupConstraints.Ask(group)[parameter]
			: GetWrittenConstraints(parameter);
	
	private Dictionary<TypeParameterSymbol, ParameterConstraints> ListWrittenConstraints(ParameterGroup group) =>
		group.Parameters.Concat(group.Derived).ToOrderedSet()
			.ToDictionary(static parameter => parameter, GetWrittenConstraints);
	
	private Dictionary<TypeParameterSymbol, ParameterConstraints> FindGroupConstraints(ParameterGroup group)
	{
		var found = ListWrittenConstraints(group);
		var pending =
			new Queue<(TypeParameterSymbol Owner, TraitType Trait, ImmutableHashSet<TypeParameterSymbol> Via)>(
				group.Parameters.SelectMany(owner => found[owner].Traits
					.Select(trait => (owner, trait, ImmutableHashSet<TypeParameterSymbol>.Empty))));
		
		while (pending.TryDequeue(out var entry))
		{
			var (owner, trait, via) = entry;
			var map = CreateTraitMap(trait, owner);
			foreach (var (slot, argument) in trait.Trait.TypeParameters.Zip(trait.Arguments))
			{
				if (argument is not TypeParameterSymbol derived || derived == owner ||
				    !group.Derived.Contains(derived) || via.Contains(slot))
					continue;
				
				var known = found[derived];
				found[derived] = known.With(Substitute(GetDeclaredConstraints(slot), map));
				foreach (var added in found[derived].Traits.Skip(known.Traits.Length))
					pending.Enqueue((derived, added, via.Add(slot)));
			}
		}
		
		return found;
	}
	
	private ParameterConstraints GetConstraints(TypeParameterSymbol parameter) =>
		GetDeclaredConstraints(parameter) is { Traits.IsEmpty: true } declared ? declared : _constraints.Ask(parameter);
	
	private ParameterConstraints FindConstraints(TypeParameterSymbol parameter)
	{
		var declared = GetDeclaredConstraints(parameter);
		var traits = AddRequiredTraits(declared.Traits, parameter);
		return traits.Where(trait => trait.Trait.Self != parameter)
			.Select(trait => Substitute(GetWrittenConstraints(trait.Trait.Self), CreateTraitMap(trait, parameter)))
			.Aggregate(declared with { Traits = traits }, static (all, inherited) => all.With(inherited));
	}
	
	private ParameterConstraints Substitute(ParameterConstraints constraints,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var parameters = constraints.Parameters.Select(bound => map.GetValueOrDefault(bound, bound)).ToList();
		return constraints with
		{
			Traits =
			[
				..constraints.Traits.Select(bound => SubstituteTrait(bound, map)), ..parameters.OfType<TraitType>()
			],
			ConstantTraits = [..constraints.ConstantTraits.Select(bound => SubstituteTrait(bound, map))],
			Parameters = [..parameters.OfType<TypeParameterSymbol>()],
			Functions = [..constraints.Functions.Select(function => SubstituteFunctionType(function, map))],
			Constructors = [..constraints.Constructors.Select(bound => SubstituteConstructorBound(bound, map))],
			EnumTag = constraints.EnumTag is { } tag ? Substitute(tag, map) : null
		};
	}
	
	private FunctionInfo SubstituteConstructorBound(FunctionInfo bound,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var signature = SubstituteSignature(bound.Signature, map);
		return signature.GetDeclaredType(0) is TypeParameterSymbol parameter
			? CreateConstructorBound(parameter, bound.Symbol.Syntax, bound.Symbol.Parameters, signature, bound.File)
			: bound with { Signature = signature };
	}
	
	public static FunctionInfo CreateConstructorBound(TypeParameterSymbol parameter, IDeclarationNode syntax,
		IEnumerable<ParameterSymbol> parameters, FunctionSignature signature, FileSymbol? file)
	{
		var others = signature.ParameterTypes.SelectMany(FindTypeParameters).Where(found => found != parameter);
		var symbol = new FunctionSymbol($"{parameter.Name}.new", syntax, Visibility.Public, null, parameters,
			FunctionKind.Constructor) { TypeParameters = [parameter, ..others.ToOrderedSet()] };
		
		return new FunctionInfo(null, symbol, signature, null, null, file);
	}
	
	public ImmutableArray<TraitType> GetDeclaredBounds(TypeParameterSymbol parameter) =>
		GetDeclaredConstraints(parameter).Traits;
	
	public ImmutableArray<TraitType> GetBounds(TypeParameterSymbol parameter) =>
		AddRequiredTraits([..GetDeclaredBounds(parameter).Concat(GetBlanketBounds(parameter)).ToOrderedSet()],
			parameter);
	
	public ImmutableArray<TypeParameterSymbol> GetParameterBounds(TypeParameterSymbol parameter) =>
		GetConstraints(parameter).Parameters;
	
	public ImmutableArray<FunctionType> GetFunctionBounds(TypeParameterSymbol parameter) =>
		GetConstraints(parameter).Functions;
	
	public ImmutableArray<FunctionInfo> GetConstructorBounds(TypeParameterSymbol parameter) =>
		GetConstraints(parameter).Constructors;
	
	public TypeSymbol? GetEnumTag(TypeParameterSymbol parameter) => GetConstraints(parameter).EnumTag;
	
	private ImmutableArray<TokenType> FindKeywords(TypeParameterSymbol parameter) => GetConstraints(parameter).Keywords;
	
	public static Dictionary<TypeParameterSymbol, TypeSymbol> CreateTraitMap(TraitType trait, TypeSymbol self)
	{
		var map = CreateMap(trait.Trait.TypeParameters, trait.Arguments);
		map[trait.Trait.Self] = self;
		return map;
	}
	
	public IEnumerable<TokenType> GetSelfConstraints(TraitType trait, TypeParameterSymbol parameter) =>
		AddRequiredTraits([trait], parameter).SelectMany(static required => required.Trait.Self.DeclaredConstraints)
			.ToOrderedSet();
	
	public void ResetFacts()
	{
		ClearTraitAnswers();
		_facts.Clear();
		_storedFields.Clear();
	}
}