using Celvi.Core.Binding;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Instantiation;

public static class Runs
{
	public static IEnumerable<IInstruction> Fill(VariableValue run, TypeSymbol element, Value data, Value count,
		TypePool typePool)
	{
		var location = run.SourceLocation;
		return typePool.FindRunWitness(run.Type, element) is FunctionWitness { Info: var constructor }
			?
			[
				new ConstructInstruction(run, new(constructor,
					[UnaryOpValue.AddressOf(run, typePool, location), data, count], location))
			]
			: typePool.GetMembers(run.Type).OfType<FieldSymbol>().Zip([data, count], (field, value) =>
				new AssignInstruction(new AccessValue(typePool.GetTypeOfMember(field), run, field, location), value,
					location));
	}
	
	public static LoweredFunction CreateArguments(FunctionInfo main, TypePool typePool)
	{
		var type = main.Signature.ParameterTypes[0];
		var location = main.Symbol.Definition;
		ParameterSymbol[] parameters = [new("strings", location), new("count", location)];
		var symbol = new FunctionSymbol("main$arguments", new GeneratedNode(location), Visibility.Module, null,
			parameters, FunctionKind.Free) { QualifiedName = main.Symbol.QualifiedName };
		
		var signature = new FunctionSignature(
			[typePool.GetPointerType(NativeSymbols.Str, true), NativeSymbols.UIntSize], type);
		
		var function = new LoweredFunction(new(null, symbol, signature, null, null, null))
		{
			Generated = GeneratedKind.Arguments
		};
		
		var name = new Token(TokenType.Identifier, SourceLocation.None, "arguments");
		var local = new LocalVariableSymbol(name, type, true) { IsSynthesized = true };
		var run = new VariableValue(new(local, type), location);
		var registers = parameters
			.Select((parameter, i) => function.CreateRegister(
				new VariableValue(new(parameter, signature.ParameterTypes[i]), location)))
			.ToList();
		
		var entry = function.AddBlock("entry");
		entry.Instructions.AddRange(
		[
			new LocalVarInstruction(local, new ZeroValue(type), location),
			..registers.Select(static register => new RegisterInstruction(register)),
			..Fill(run, NativeSymbols.Str, registers[0], registers[1], typePool)
		]);
		
		entry.SetTerminator(ReturnTerminator.FromValue(new MoveValue(run), location));
		return function;
	}
}