using Celvi.Core.Binding;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Instantiation;

public static class Forwarders
{
	public static FunctionInfo FindTarget(FunctionInfo function, FunctionWitness witness, TypePool typePool) =>
		typePool.InstantiateFunction(witness.Info, typePool.GetWitnessArguments(function.TypeArguments[0],
			witness.Function, TypePool.GetTraitArguments(function),
			function.TypeArguments.TakeLast(function.Symbol.DeclaredTypeParameters.Length), function.Symbol.Trait));
	
	public static FunctionInfo SkipUnneeded(FunctionInfo function, TypePool typePool) =>
		function.DynReceiver is null && typePool.FindWitness(function) is FunctionWitness witness &&
		FindTarget(function, witness, typePool) is var target &&
		target.Signature.ReturnType == function.Signature.ReturnType &&
		TypePool.ParametersMatch(target.Signature, function.Signature, false)
			? SkipUnneeded(target, typePool)
			: function;
	
	public static LoweredFunction Create(FunctionInfo function, TypePool typePool)
	{
		var location = function.Symbol.Definition;
		var forwarder = new LoweredFunction(function) { Generated = GeneratedKind.Adapter };
		var entry = forwarder.AddBlock("entry");
		var args = function.Symbol.Parameters.Select((parameter, i) =>
		{
			var place = new VariableValue(new(parameter, function.Signature.ParameterTypes[i]), location);
			return TypePool.PassesByPointer(function, i) ? UnaryOpValue.AddressOf(place, typePool, location)
				: typePool.NeedsDrop(place.Type) ? new MoveValue(place)
				: Read(place);
		}).ToList();
		
		var call = new CallValue(function, args, location);
		var returnType = function.Signature.ReturnType;
		if (function.Symbol.Kind == FunctionKind.Constructor)
			entry.Instructions.Add(new ConstructInstruction(UnaryOpValue.Dereference(args[0], location), call));
		else if (returnType == NativeSymbols.Void || returnType is NeverType)
			entry.Instructions.Add(new ExpressionInstruction(call));
		
		entry.SetTerminator(returnType switch
		{
			NeverType => new UnreachableTerminator(location),
			_ when returnType == NativeSymbols.Void => ReturnTerminator.FromValue(null, location),
			_ => ReturnTerminator.FromValue(call, location)
		});
		
		return forwarder;
		
		Value Read(Value place)
		{
			var register = forwarder.CreateRegister(place);
			entry.Instructions.Add(new RegisterInstruction(register));
			return register;
		}
	}
}