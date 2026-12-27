using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	public TypeSymbol GetGlobalType(GlobalSymbol global) => _globalTypes.Ask(global);
	
	public GlobalInfo GetGlobal(GlobalSymbol global) => _globals.Ask(global)!.Value;
	
	public GlobalInfo? FindGlobal(GlobalSymbol global) => _globals.Ask(global);
	
	public InstanceValue GetTypeConstant(TypeConstantUse use) =>
		ContainsTypeParameters(use) ? default : _typeConstants.Ask(use);
	
	private static IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> GetCopyMap(GlobalSymbol global) =>
		global.Copy?.Substitution ?? (global.ContainingType is NamedTypeSymbol instance
			? CreateMap(instance.Definition.TypeParameters, instance.TypeArguments)
			: []);
	
	private TypeSymbol FindGlobalType(GlobalSymbol global) => global.Definition is { } definition
		? Substitute(GetGlobalType(definition), GetCopyMap(global))
		: Declarations!.ResolveGlobalType(global);
	
	private GlobalInfo? FindGlobalInfo(GlobalSymbol global)
	{
		if (global.Definition is not { } declared)
			return Declarations!.ResolveGlobal(global);
		
		if (FindGlobal(declared) is not { } definition)
			return null;
		
		var type = GetGlobalType(global);
		var map = GetCopyMap(global);
		if (global.Impl is not null || global.Trait is not null)
			return definition with
			{
				Symbol = global,
				Type = type,
				Value = definition.Value is ParametricConstant parametric && global.Trait is null
					? Fold(global.Copy, evaluator => evaluator.EvaluateInstance(parametric.Value, map)) ??
					  InvalidConstant.Instance
					: definition.Value ?? InvalidConstant.Instance
			};
		
		var instance = (NamedTypeSymbol)global.ContainingType!;
		var (value, fault) = FindInstanceValue(definition.Value, type, map, global.Copy, definition.File,
			ContainsTypeParameters(instance));
		
		var mangledBase = global.Copy is null ? definition.MangledName : $"{definition.MangledName}.{global.Name}";
		return definition with
		{
			MangledName = Mangling.MangleInstantiation(mangledBase, instance.TypeArguments, Declarations!.Modules),
			Symbol = global,
			Type = type,
			Value = value,
			Fault = fault
		};
	}
	
	private InstanceValue FindTypeConstant(TypeConstantUse use)
	{
		if (Open.Count(use.Constant) > InstanceNestingLimit)
		{
			Open.ReportCycle(AnswerKind.TypeConstant, use);
			return new(InvalidConstant.Instance);
		}
		
		if (FindTypeConstantSource(use) is not var (declared, map))
			return default;
		
		return FindGlobal(declared) is { } info
			? FindInstanceValue(info.Value, Substitute(info.Type, map), map, declared.Copy, info.File, false)
			: new(InvalidConstant.Instance);
	}
	
	public (GlobalSymbol Declared, Dictionary<TypeParameterSymbol, TypeSymbol> Map)? FindTypeConstantSource(
		TypeConstantUse use)
	{
		var (type, trait, constant) = use;
		if (trait is null)
			return (constant.Impl is null ? FindInstanceStatic(type, constant) : constant, GetTypeConstantMap(use));
		
		if (FindConformance(type, trait) is not { } conformance)
			return null;
		
		var written = FindConstantWitness(conformance, constant);
		var copied = written is null || written == constant ? FindCopyConstant(type, constant, conformance) : null;
		if ((copied ?? written) is not { } witness)
			return null;
		
		var declared = witness.Trait is null && witness.Impl is null
			? type.GetStaticField(witness.Name) ?? witness
			: witness;
		
		return (declared, witness.Impl is not null ? GetConformanceMap(conformance, type) : GetTypeConstantMap(use));
	}
	
	private static GlobalSymbol? FindConstantWitness(Conformance conformance, GlobalSymbol requirement) =>
		conformance.ConstantWitnesses.GetValueOrDefault(requirement) ??
		(SignatureCollector.FindConstantCandidate(conformance, requirement.Name) is { IsConstant: true } candidate
			? candidate
			: null) ?? (requirement.Syntax.Initializer is not null ? requirement : null);
	
	private T Fold<T>(TemplateBinding? copy, Func<ConstantEvaluator, T> fold)
	{
		var evaluator = Declarations!.Evaluator;
		return evaluator.Isolate(() => evaluator.InCopy(copy, () => fold(evaluator)));
	}
	
	public InstanceValue FindInstanceValue(Constant? value, TypeSymbol type,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map, TemplateBinding? copy, FileSymbol? file, bool isOpen)
	{
		if (value is not ParametricConstant { Value: var expression })
			return new(value is null ? null : SubstituteConstant(value, map));
		
		var folded = Fold(copy, evaluator => evaluator.EvaluateInstance(expression, map));
		if (folded is not (null or InvalidConstant))
			return new(folded);
		
		var fault = Fold(copy, evaluator => evaluator.FindInstanceFault(expression, map));
		if (fault is null && (isOpen || folded is InvalidConstant))
			return new(isOpen ? value : folded);
		
		fault ??= new StaticFault(PanicMessages.ConstantOverflow, expression.Syntax.SourceLocation);
		return new(new ZeroConstant(type), fault.Value with { File = file });
	}
	
	public GlobalSymbol SubstituteStatic(GlobalSymbol global, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> items)
	{
		if (global.ContainingType is not NamedTypeSymbol owner || !ContainsTypeParameters(owner) ||
		    Substitute(owner, map) is not NamedTypeSymbol instance || instance == owner)
			return global;
		
		var declared = global.Definition ?? global;
		return FindFormCopy(instance, declared, items) as GlobalSymbol ?? FindInstanceStatic(instance, declared);
	}
	
	private static GlobalSymbol FindInstanceStatic(TypeSymbol instance, GlobalSymbol declared) =>
		((NamedTypeSymbol)instance).StaticFields.First(field => field == declared || field.Definition == declared);
}