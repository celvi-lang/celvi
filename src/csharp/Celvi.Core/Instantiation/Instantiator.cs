using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Lowering;
using Celvi.Core.Pipeline;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Instantiation;

public sealed partial class Instantiator
{
	private readonly AssemblySymbol _assembly;
	private readonly TypePool _typePool;
	private readonly ModuleIndex _index;
	private readonly IReadOnlySet<Symbol> _exports;
	private readonly uint _pointerBits;
	private readonly InstantiatedProgram _program;
	private readonly Dictionary<ModuleSymbol, InstantiatedModule> _modules;
	private readonly Dictionary<FunctionSymbol, LoweredFunction> _genericBodies;
	private readonly Dictionary<string, InstantiatedModule> _copyOwners = [];
	private readonly HashSet<(InstantiatedModule User, FunctionInfo Function)> _requested = [];
	private readonly Queue<(InstantiatedModule Owner, LoweredFunction Source, FunctionInfo Info)> _functions = [];
	private readonly HashSet<(TypeSymbol, SourceLocation)> _checkedSizes = [];
	private InstantiatedModule current = null!;
	
	private Instantiator(CompiledAssembly compiled, IEnumerable<LoweredFunction> genericFunctions, TypePool typePool,
		IReadOnlySet<Symbol> exports, uint pointerBits)
	{
		_assembly = compiled.Symbol;
		_index = compiled.Modules;
		_typePool = typePool;
		_exports = exports;
		_pointerBits = pointerBits;
		_program = new(compiled.LoweredModules);
		_modules = _program.Modules.ToDictionary(static module => module.Lowered.Symbol);
		_genericBodies = genericFunctions.ToDictionary(static function => function.Info.Symbol);
	}
	
	public static InstantiatedProgram Run(CompiledAssembly compiled, IEnumerable<LoweredFunction> genericFunctions,
		TypePool typePool, IReadOnlySet<Symbol> exports, uint pointerBits)
	{
		var instantiator = new Instantiator(compiled, genericFunctions, typePool, exports, pointerBits);
		foreach (var module in instantiator._program.Modules)
			instantiator.AddWritten(module);
		
		instantiator.AddRequested();
		typePool.CheckInstances();
		return instantiator._program;
	}
	
	private void AddWritten(InstantiatedModule module)
	{
		current = module;
		foreach (var info in module.Lowered.Files.SelectMany(static file => file.Globals).Where(IsStored))
			AddStatic(info);
		
		foreach (var function in module.Lowered.Files.SelectMany(static file => file.Functions)
			         .Where(static function => !function.Info.IsOpen && function.Info.Symbol.IsActive))
			AddFunction(function, function.Info);
		
		if (_assembly.EntryPoint is { Signature.ParameterTypes.Length: 1 } main &&
		    module.Functions.Exists(function => function.Info.Symbol == main.Symbol))
			RequestGenerated(Runs.CreateArguments(main, _typePool));
	}
	
	private void AddRequested()
	{
		while (true)
		{
			if (_statics.TryDequeue(out var requested))
			{
				current = requested.Owner;
				AddStatic(requested.Info);
			}
			else if (_functions.TryDequeue(out var function))
			{
				current = function.Owner;
				AddFunction(function.Source, function.Info);
			}
			else if (_staticDrops.TryDequeue(out var dropped))
			{
				current = dropped.Owner;
				RequestDrop(dropped.Type);
			}
			else
			{
				return;
			}
		}
	}
	
	private void AddFunction(LoweredFunction source, FunctionInfo info)
	{
		if (ReportTooLargeTypes(info))
			return;
		
		var function = FunctionCopier.Copy(source, info, _typePool, _index, _program.Diagnostics);
		current.Functions.Add(function);
		foreach (var block in CfgUtils.GetReversePostorder(function))
		{
			foreach (var instruction in block.Instructions)
				RequestUsed(instruction);
			
			RequestUsed(Operands.Of(block.Terminator));
		}
	}
	
	private bool ReportTooLargeTypes(FunctionInfo function)
	{
		var map = TemplateScope.CreateMap(function);
		var errorCount = _program.Diagnostics.ErrorCount;
		foreach (var (type, location) in _typePool.GenericSizeChecks.GetValueOrDefault(function.Symbol) ?? [])
		{
			var instance = _typePool.Substitute(type, map);
			if (_checkedSizes.Add((instance, location)) && _typePool.IsTooLarge(instance, _pointerBits))
				_program.Diagnostics.Add(new(DiagnosticSeverity.Error, location, $"'{instance.Name}' is too large"));
		}
		
		return _program.Diagnostics.ErrorCount > errorCount;
	}
	
	private void RequestUsed(IInstruction instruction)
	{
		RequestUsed(Operands.Of(instruction));
		switch (instruction)
		{
			case DropInstruction { Value.Type: not DynType and var type }:
				RequestDrop(type);
				break;
			
			case DropElementsInstruction { Array.Type: ArrayType { ElementType: var type } }:
				RequestDrop(type);
				break;
		}
	}
	
	private void RequestUsed(IEnumerable<Value> values)
	{
		foreach (var value in values.SelectMany(Operands.FindParts))
		{
			switch (value)
			{
				case CallValue { Function: { DynReceiver: null } function }:
					Request(function);
					break;
				
				case FunctionReferenceValue v:
					RequestReference(v.Function, v.Type);
					break;
				
				case FoldedValue v:
					RequestUsed(v.Constant);
					break;
				
				case GlobalValue v:
					RequestStatic(v.Global);
					break;
				
				case ConversionValue { Conversion: DynConversion c }:
					RequestDynTable(c);
					break;
				
				case ConversionValue
				{
					Conversion: (CallableConversion or DiscardConversion or ExternalFunctionConversion) and var c
				}:
					RequestCallable(c.From, (FunctionType)c.To);
					break;
			}
		}
	}
	
	private void RequestUsed(Constant? constant)
	{
		foreach (var reference in constant?.FindFunctions() ?? [])
			RequestReference(reference.Function, reference.Type);
	}
	
	private void Request(FunctionInfo function)
	{
		if (!function.IsCopy || function.Symbol.Syntax is NativeConstructorNode ||
		    !_requested.Add((current, function)))
			return;
		
		if (!_program.CopyNames.TryGetValue(function, out var name))
			_program.CopyNames[function] = name = Mangling.MangleInstantiation(
				_typePool.GetGenericDefinition(function.Symbol).MangledBase ?? function.Symbol.Name,
				function.Signature, function.TypeArguments, _index);
		
		if (_typePool.FindWitness(function) is not null)
			_functions.Enqueue((current, Forwarders.Create(function, _typePool), function));
		else if (_modules.GetValueOrDefault(function.File!.Module, current) is var owner &&
		         _copyOwners.TryAdd(name, owner))
			_functions.Enqueue((owner, _genericBodies[function.Symbol.Body], function));
	}
	
	private void RequestGenerated(LoweredFunction function)
	{
		if (_requested.Add((current, function.Info)))
			_functions.Enqueue((current, function, function.Info));
	}
	
	private void RequestDrop(TypeSymbol type)
	{
		if (!_typePool.NeedsDrop(type))
			return;
		
		if (!_program.DropFunctions.TryGetValue(type, out var function))
			_program.DropFunctions[type] = function =
				DropFunctions.Create(type, _index.GetQualifiedName(type), _typePool);
		
		RequestGenerated(function);
	}
	
	private void RequestReference(FunctionInfo function, TypeSymbol type)
	{
		Request(function);
		if (type is FunctionType target)
			RequestDiscarded(function.Signature.ReturnType, target);
	}
	
	private void RequestCallable(TypeSymbol source, FunctionType target)
	{
		switch (source)
		{
			case ClosureType closure:
				RequestReference(closure.Function, target);
				break;
			
			case FunctionType { Lambda: { } lambda } function when FunctionType.DiscardsResult(function, target):
				RequestReference(lambda, target);
				break;
			
			case FunctionType function:
				RequestDiscarded(function.ReturnType, target);
				break;
		}
	}
	
	private void RequestDiscarded(TypeSymbol returned, FunctionType target)
	{
		if (FunctionType.DiscardsResult(returned, target))
			RequestDrop(returned);
	}
}