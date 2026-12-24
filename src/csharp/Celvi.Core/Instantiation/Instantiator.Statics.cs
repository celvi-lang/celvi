using Celvi.Core.Binding;
using Celvi.Core.Symbols;

namespace Celvi.Core.Instantiation;

public sealed partial class Instantiator
{
	private readonly Queue<(InstantiatedModule Owner, GlobalInfo Info)> _statics = [];
	private readonly Queue<(InstantiatedModule Owner, TypeSymbol Type)> _staticDrops = [];
	
	private static bool IsStored(GlobalInfo info) =>
		info.Symbol is { Trait: null, Impl: null, IsImport: false } and
			{ ContainingType: not NamedTypeSymbol { IsGenericDefinition: true } };
	
	private void AddStatic(GlobalInfo info)
	{
		if (!current.Statics.TryAdd(info.Symbol, info))
			return;
		
		RequestContents(info);
		if (_typePool.NeedsDrop(info.Type))
			_staticDrops.Enqueue((current, info.Type));
	}
	
	private void RequestStatic(GlobalInfo info)
	{
		if (info.Symbol.ContainingType is not NamedTypeSymbol { IsGenericInstance: true } type)
			return;
		
		if (_index.FindAssembly(type.Definition) is { } assembly &&
		    (assembly != _assembly.Name || info.Symbol.Definition is { } definition && _exports.Contains(definition)))
		{
			if (!current.RegisteredStatics.TryAdd(info.Symbol, assembly))
				return;
			
			RequestContents(info);
			RequestDrop(info.Type);
		}
		else if (_modules[info.File.Module] is var owner && owner == current)
		{
			AddStatic(info);
		}
		else
		{
			_statics.Enqueue((owner, info));
		}
	}
	
	private void RequestContents(GlobalInfo info)
	{
		RequestUsed(info.Value);
		RequestUsed(info.Fault?.Wrapped);
	}
}