using Celvi.Core.Binding.Conversions;
using Celvi.Core.Symbols;

namespace Celvi.Core.Instantiation;

public sealed partial class Instantiator
{
	private void RequestDynTable(DynConversion conversion)
	{
		var type = (DynType)((PointerType)conversion.To).BaseType;
		RequestDynTable(type.Function ?? (TypeSymbol)type.Instance!, conversion.ObjectType);
	}
	
	private void RequestDynTable(TypeSymbol target, TypeSymbol objectType)
	{
		if (current.DynTables.ContainsKey((target, objectType)))
			return;
		
		var table = target is TraitType trait
			? new DynTable(
				[
					.._typePool.GetDynMembers(trait).Select(member => Forwarders.SkipUnneeded(
						_typePool.InstantiateFunction(member,
							_typePool.GetWitnessArguments(objectType, member.Symbol, trait.Arguments, [])),
						_typePool))
				],
				_typePool.GetDynRequirements(trait), _typePool.GetDynCalls(trait))
			: new([], [], [(FunctionType)target]);
		
		current.DynTables[(target, objectType)] = table;
		foreach (var member in table.Members)
			Request(member);
		
		foreach (var required in table.Requirements.OfType<TraitType>())
			RequestDynTable(required, objectType);
		
		foreach (var call in table.Calls)
			RequestCallable(objectType, call);
		
		RequestDrop(objectType);
	}
}