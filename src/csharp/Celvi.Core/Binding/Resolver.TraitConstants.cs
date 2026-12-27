using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private IResolvedExpressionNode ResolveTypeConstant(IExpressionNode node, TypeConstantUse use)
	{
		MarkUsed(use.Constant);
		if (!Templates.IsForm(use.Constant.Syntax) && TypePool.ContainsTypeParameters(use) &&
		    FindGenericCaller(CurrentResolutionContext) is { } caller)
			Note(new TypeConstantRequest(caller, use));
		
		if (_typePool.GetTypeConstant(use).Fault is not null)
			return Error(node, $"'{use.Owner.Name}.{use.Constant.Name}' has no constant value");
		
		return new ResolvedTypeConstantExpressionNode(use, _typePool.GetTypeConstantType(use), node);
	}
	
	private TypeConstantUse? FindRequirement(ImplSymbol impl, TypeSymbol target, string name) => _typePool
		.Conformances
		.Where(conformance => conformance.Impl == impl)
		.Select(conformance => conformance.Trait.GetConstant(name) is { } constant
			? new TypeConstantUse(target, _typePool.GetTraitType(conformance.Trait, conformance.Arguments), constant)
			: null)
		.FirstOrDefault(static use => use is not null);
	
	private IEnumerable<TraitType> GetNarrowedBounds(TypeParameterSymbol parameter) =>
		CurrentResolutionContext.TypeNarrowings is { } narrowings
			? _typePool.GetBounds(parameter).Select(trait => _typePool.SubstituteTrait(trait, narrowings))
			: _typePool.GetBounds(parameter);
	
	private TypeConstantUse[] FindTypeConstants(TypeSymbol type, string name)
	{
		RequireMember(type, new(name, null));
		return [..GetTypeConstants(type).Where(use => use.Constant.Name == name)];
	}
	
	private IEnumerable<TypeConstantUse> GetTypeConstants(TypeSymbol type)
	{
		var traits = type is TypeParameterSymbol parameter
			? GetNarrowedBounds(parameter)
			: GetVisibleConformances(type).Select(conformance => _typePool.GetConformanceTrait(conformance, type));
		
		return traits
			.SelectMany(trait => trait.Trait.Constants.Concat(_typePool.ExpandTrait(trait).Constants)
				.Select(constant => new TypeConstantUse(type, trait, constant)))
			.ToOrderedSet()
			.Concat(GetExtensionConstants(type)
				.Where(constant => IsVisibleExtensionMember(constant.Impl!, constant.Visibility))
				.Select(constant => new TypeConstantUse(type, null, constant)));
	}
	
	private IEnumerable<GlobalSymbol> GetExtensionConstants(TypeSymbol type) => GetActiveMemberBlocks(type)
		.Where(static impl => impl.IsExtension)
		.SelectMany(impl => impl.Constants.Concat(_typePool.ExpandImpl(impl, type).Constants));
	
	public void ReportTypeConstantInstances()
	{
		var concrete = new OrderedSet<TypeConstantUse>();
		bool changed;
		do
		{
			changed = false;
			foreach (var use in _genericUses)
			{
				var map = TypePool.CreateMap(use.Callee.TypeParameters, use.TypeArguments);
				foreach (var constant in _typePool.GetTypeConstantUses(use.Callee).ToList())
				{
					var instance = _typePool.Substitute(constant, map);
					if (!TypePool.ContainsTypeParameters(instance))
						concrete.Add(instance);
					else if (use.Caller is { } caller)
						changed |= _typePool.AddTypeConstantUse(caller, instance);
				}
			}
		} while (changed);
		
		foreach (var use in concrete)
			_typePool.GetTypeConstant(use);
	}
}