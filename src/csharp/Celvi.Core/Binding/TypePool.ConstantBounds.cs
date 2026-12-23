using Celvi.Core.Collections;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<TypeParameterSymbol, List<TraitType>> _constantBounds = [];
	
	public void AddConstantBound(TypeParameterSymbol parameter, TraitType trait) =>
		_constantBounds.GetOrAdd(parameter).Add(trait);
	
	public void CopyConstraints(TypeParameterSymbol source, TypeParameterSymbol target,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		if (GetBounds(source) is { IsEmpty: false } bounds)
			SetBounds(target,
			[
				..GetDeclaredBounds(target).Concat(bounds.Select(bound => SubstituteTrait(bound, map))).ToOrderedSet()
			]);
		
		if (GetFunctionBounds(source) is { IsEmpty: false } functions)
			SetFunctionBounds(target,
			[
				..GetFunctionBounds(target)
					.Concat(functions.Select(function => (FunctionType)Substitute(function, map)))
					.ToOrderedSet()
			]);
		
		if (GetParameterBounds(source) is { IsEmpty: false } traits)
			SetParameterBounds(target,
			[
				..GetParameterBounds(target)
					.Concat(traits.Select(trait => map.GetValueOrDefault(trait) as TypeParameterSymbol ?? trait))
					.ToOrderedSet()
			]);
		
		if (GetConstructorBounds(source) is { IsEmpty: false } constructors)
			SetConstructorBounds(target,
			[
				..GetConstructorBounds(target),
				..constructors.Select(constructor =>
					constructor with { Signature = SubstituteSignature(constructor.Signature, map) })
			]);
		
		if (GetEnumTag(source) is { } tag)
			SetEnumTag(target, Substitute(tag, map));
		
		CopyConstantBounds(source, target);
		target.Shapes = [..target.Shapes, ..source.Shapes.Select(shape => Substitute(shape, map))];
	}
	
	public void CopyConstantBounds(TypeParameterSymbol source, TypeParameterSymbol target)
	{
		if (_constantBounds.TryGetValue(source, out var bounds))
			_constantBounds.GetOrAdd(target).AddRange(bounds);
	}
	
	public bool HasConstantBound(TypeParameterSymbol parameter, TraitSymbol trait) =>
		_constantBounds.TryGetValue(parameter, out var bounds) &&
		bounds.Any(bound => Requires(bound, trait, parameter));
	
	public bool Requires(TraitType owner, TraitSymbol trait, TypeSymbol self)
	{
		var visited = new HashSet<TraitType>();
		var pending = new Queue<TraitType>([owner]);
		while (pending.TryDequeue(out var current))
		{
			if (!visited.Add(current))
				continue;
			
			if (current.Trait == trait)
				return true;
			
			foreach (var required in GetRequiredTraits(current, self))
				pending.Enqueue(required);
		}
		
		return false;
	}
	
	public bool IsConstantConformance(TypeSymbol type, TraitType trait) => type is TypeParameterSymbol parameter
		? HasConstantBound(parameter, trait.Trait)
		: FindConformance(type, trait) is { IsConstant: true };
	
	private TraitType? FindUnmetConstantTrait(TypeParameterSymbol parameter, TypeSymbol argument,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? map)
	{
		if (!_constantBounds.TryGetValue(parameter, out var bounds))
			return null;
		
		var substitution = map?.ToDictionary() ?? [];
		substitution[parameter] = argument;
		return bounds
			.Select(bound => SubstituteTrait(bound, substitution))
			.FirstOrDefault(bound => Conforms(argument, bound) && !IsConstantConformance(argument, bound));
	}
}