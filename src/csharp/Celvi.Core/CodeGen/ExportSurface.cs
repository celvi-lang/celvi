using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Collections;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.CodeGen;

public readonly record struct ExportName(string Name, bool IsData);

public sealed class ExportSurface
{
	private readonly AssemblySymbol _assembly;
	private readonly TypePool _typePool;
	private readonly OrderedSet<Symbol> _declared;
	private readonly Dictionary<FunctionSymbol, LoweredFunction> _bodies;
	private readonly HashSet<Symbol> _reached = [];
	private readonly HashSet<TypeSymbol> _visitedTypes = [];
	private readonly Queue<Symbol> _pending = [];
	
	public IReadOnlySet<Symbol> Symbols => _reached;
	
	public ExportSurface(AssemblySymbol assembly, TypePool typePool, IEnumerable<LoweredFunction> genericBodies)
	{
		_assembly = assembly;
		_typePool = typePool;
		_declared = [..assembly.SymbolTable.DeclarationSymbols.Values];
		_bodies = genericBodies.ToDictionary(static body => body.Info.Symbol);
		
		var members = _declared.SelectMany(GetMemberFunctions).ToHashSet();
		foreach (var symbol in _declared)
		{
			switch (symbol)
			{
				case NamedTypeSymbol { Visibility: Visibility.Public }:
				case TraitSymbol { Visibility: Visibility.Public }:
				case GlobalSymbol { ContainingType: null, Visibility: Visibility.Public }:
					Reach(symbol);
					break;
				
				case FunctionSymbol { Visibility: Visibility.Public } function when !members.Contains(function):
					Reach(function);
					break;
			}
		}
		
		foreach (var symbol in _declared.Where(FieldView.HasAttributes))
		{
			if (symbol is PropertySymbol property)
				foreach (var accessor in GetAccessors([property]))
					Reach(accessor);
			else
				Reach(symbol);
		}
		
		foreach (var conformance in typePool.Conformances.Where(IsOutsideConformance))
		{
			foreach (var witness in conformance.Witnesses.Values.OfType<FunctionWitness>())
				Reach(witness.Function);
		}
		
		foreach (var (impl, target) in typePool.MemberBlocks)
		{
			if (_declared.Contains(impl) && !_declared.Contains(target.OriginalDefinition))
				foreach (var function in GetMemberFunctions(impl).Where(function => IsExported(impl, function)))
					Reach(function);
		}
		
		foreach (var target in assembly.SignatureTable.PanicTargets.Values.Where(_declared.Contains))
			Reach(target);
		
		while (_pending.TryDequeue(out var next))
			Process(next);
	}
	
	private bool IsOutsideConformance(Conformance conformance) =>
		conformance.Impl is { } impl && _declared.Contains(impl) &&
		!_declared.Contains(conformance.Target.OriginalDefinition) &&
		(!_declared.Contains(conformance.Trait) || conformance.Trait.Visibility == Visibility.Public);
	
	private IEnumerable<FunctionSymbol> GetMemberFunctions(Symbol symbol) => symbol switch
	{
		RecordSymbol record => record.Members.OfType<MethodSymbol>().Select(static method => method.Function)
			.Concat(GetAccessors(record.Properties)),
		EnumSymbol enumType => enumType.Functions.Select(static method => method.Function)
			.Concat(GetAccessors(enumType.Properties)),
		TraitSymbol trait => trait.Functions.Select(static method => method.Function).Concat(trait.Constructors)
			.Concat(GetAccessors(trait.Properties)),
		ImplSymbol impl => impl.Functions.Select(static method => method.Function)
			.Concat(GetAccessors(impl.Properties)),
		_ => []
	};
	
	private static IEnumerable<FunctionSymbol> GetAccessors(IEnumerable<PropertySymbol> properties) => properties
		.SelectMany(static property => new[] { property.Getter, property.Setter })
		.OfType<FunctionAccessor>()
		.Select(static accessor => accessor.Function);
	
	private void Reach(Symbol symbol)
	{
		if (IsLocal(symbol) && _reached.Add(symbol))
			_pending.Enqueue(symbol);
	}
	
	private bool IsLocal(Symbol symbol) => symbol switch
	{
		FunctionSymbol function => _assembly.SignatureTable.Functions.ContainsKey(function) ||
		                           _bodies.ContainsKey(function),
		GlobalSymbol global => _assembly.SignatureTable.Globals.ContainsKey(global),
		_ => _declared.Contains(symbol)
	};
	
	private void Process(Symbol symbol)
	{
		switch (symbol)
		{
			case FunctionSymbol function:
				ProcessFunction(_bodies.TryGetValue(function, out var body)
					? body.Info
					: _assembly.SignatureTable.Functions[function]);
				
				break;
			
			case GlobalSymbol global:
				var info = _assembly.SignatureTable.Globals[global];
				ReachType(info.Type);
				if (info.Value is { } value)
					ReachConstant(value);
				
				break;
			
			case NamedTypeSymbol type:
				ProcessType(type);
				break;
			
			case TraitSymbol trait:
				foreach (var function in GetMemberFunctions(trait))
					Reach(function);
				
				break;
		}
	}
	
	private void ProcessFunction(FunctionInfo info)
	{
		foreach (var type in info.Signature.ParameterTypes.Append(info.Signature.ReturnType))
			ReachType(type);
		
		foreach (var constant in info.Signature.Defaults)
			ReachConstant(constant);
		
		if (_bodies.GetValueOrDefault(info.Symbol) is { } body)
			ReachValues(body);
		else if (info.Symbol.IsConstant && _typePool.GetLoweredBody(info.Symbol) is { } steps)
			ReachValues(steps);
	}
	
	private void ReachValues(LoweredFunction function)
	{
		foreach (var value in function.Blocks.SelectMany(Operands.In))
			ReachValue(value);
	}
	
	private void ProcessType(NamedTypeSymbol type)
	{
		if (_typePool.GetDestructor(type) is { } destructor)
			Reach(destructor.Symbol);
		
		IEnumerable<FieldSymbol> fields = type switch
		{
			RecordSymbol record => _typePool.GetMembers(record).OfType<FieldSymbol>(),
			EnumSymbol enumType => _typePool.GetPayloadFields(enumType),
			_ => []
		};
		
		foreach (var field in fields)
			ReachType(_typePool.GetTypeOfMember(field));
		
		foreach (var function in GetMemberFunctions(type).Where(IsVisibleWithType))
			Reach(function);
		
		foreach (var constructor in _typePool.GetConstructors(type).Where(info => IsVisibleWithType(info.Symbol)))
			Reach(constructor.Symbol);
		
		foreach (var global in type.StaticFields.Where(static global => IsVisibleWithType(global.Visibility)))
			Reach(global);
		
		foreach (var witness in _typePool.GetWitnessFunctions(type))
			Reach(witness);
		
		foreach (var impl in _typePool.GetMemberBlocks(type))
			foreach (var function in GetMemberFunctions(impl).Where(function => IsExported(impl, function)))
				Reach(function);
	}
	
	private static bool IsExported(ImplSymbol impl, FunctionSymbol function) => impl.IsExtension
		? function.Visibility == Visibility.Public
		: IsVisibleWithType(function);
	
	private static bool IsVisibleWithType(FunctionSymbol function) =>
		function.Kind == FunctionKind.Destructor || IsVisibleWithType(function.Visibility);
	
	private static bool IsVisibleWithType(Visibility visibility) => visibility >= Visibility.Project;
	
	private void ReachFunction(FunctionInfo info)
	{
		if (!info.Symbol.IsActive)
			return;
		
		Reach(info.Symbol);
		if (!info.TypeArguments.IsDefaultOrEmpty)
			foreach (var argument in info.TypeArguments)
				ReachType(argument);
	}
	
	private void ReachGlobal(GlobalSymbol global)
	{
		if (global is
		    {
			    ContainingType: NamedTypeSymbol { IsGenericInstance: true } instance, Definition: { } definition
		    })
		{
			Reach(definition);
			ReachType(instance);
			return;
		}
		
		Reach(global);
	}
	
	private void ReachType(TypeSymbol type)
	{
		if (!_visitedTypes.Add(type))
			return;
		
		switch (type)
		{
			case NamedTypeSymbol named:
				Reach(named.Definition);
				foreach (var argument in named.TypeArguments)
					ReachType(argument);
				
				break;
			
			case PointerType pointer:
				ReachType(pointer.BaseType);
				break;
			
			case ArrayType array:
				ReachType(array.ElementType);
				break;
			
			case FunctionType function:
				foreach (var part in function.ParameterTypes.Append(function.ReturnType))
					ReachType(part);
				
				break;
			
			case ClosureType closure:
				ReachFunction(closure.Function);
				foreach (var capture in closure.CaptureTypes)
					ReachType(capture);
				
				break;
			
			case DynType { Instance: { } instance }:
				ReachType(instance);
				break;
			
			case TraitType trait:
				Reach(trait.Trait);
				foreach (var argument in trait.Arguments)
					ReachType(argument);
				
				break;
			
			case FStrType fstr:
				ReachType(fstr.Value);
				break;
		}
	}
	
	private void ReachConstant(Constant constant)
	{
		ReachType(constant.Type);
		if (constant is FunctionConstant function)
			ReachFunction(function.Function);
		else if (constant is ParametricConstant parametric)
			ReachValues(_typePool.LowerConstant(parametric));
		
		foreach (var child in constant.Children)
			ReachConstant(child);
	}
	
	private void ReachValue(Value value)
	{
		ReachType(value.Type);
		switch (value)
		{
			case SizeOfValue size:
				ReachType(size.Target);
				break;
			
			case AlignOfValue align:
				ReachType(align.Target);
				break;
			
			case GlobalValue global:
				ReachGlobal(global.Global.Symbol);
				break;
			
			case ConversionValue conversion:
				ReachConversion(conversion.Conversion);
				break;
			
			case CallValue call:
				ReachFunction(call.Function);
				break;
			
			case FunctionReferenceValue reference:
				ReachFunction(reference.Function);
				break;
			
			case ClosureValue closure:
				ReachFunction(closure.Function);
				break;
		}
	}
	
	private void ReachConversion(Conversion conversion)
	{
		switch (conversion)
		{
			case FunctionConversion function:
				ReachFunction(function.Function);
				break;
			
			case DynConversion dyn:
				ReachType(dyn.ObjectType);
				foreach (var member in dyn.Members)
					ReachFunction(member);
				
				break;
		}
	}
}