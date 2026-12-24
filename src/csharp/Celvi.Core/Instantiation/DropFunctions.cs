using System.Numerics;
using Celvi.Core.Binding;
using Celvi.Core.Collections;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Instantiation;

public static class DropFunctions
{
	public static LoweredFunction Create(TypeSymbol type, string displayName, TypePool typePool)
	{
		var location = type switch
		{
			RecordSymbol record => record.Node.Identifier.SourceLocation,
			EnumSymbol enumType => enumType.Node.Identifier.SourceLocation,
			_ => SourceLocation.None
		};
		
		var parameter = new ParameterSymbol("self", location) { Mode = ParameterMode.Imm };
		var symbol = new FunctionSymbol($"drop${type.Name}", new GeneratedNode(location), Visibility.Module, null,
			[parameter], FunctionKind.Free) { QualifiedName = [new(displayName, [])] };
		
		var signature = new FunctionSignature([type], NativeSymbols.Void, false, [ParameterMode.Imm]);
		var function = new LoweredFunction(new(null, symbol, signature, null, null, null))
		{
			Generated = GeneratedKind.Drop
		};
		
		var self = new VariableValue(new(parameter, type), location);
		var entry = function.AddBlock("entry");
		var exit = entry;
		switch (type)
		{
			case RecordSymbol record when typePool.GetDestructor(record) is { } destructor:
				var address = UnaryOpValue.AddressOf(self, typePool, location);
				entry.Instructions.Add(new ExpressionInstruction(new CallValue(destructor, [address], location)));
				break;
			
			case RecordSymbol record:
				DropInReverse(entry, record.Members.OfType<FieldSymbol>()
					.Select(field => new AccessValue(typePool.GetTypeOfMember(field), self, field, location)));
				
				break;
			
			case EnumSymbol enumType:
				exit = DropPayload(function, enumType, self, typePool);
				break;
			
			case ArrayType array:
				entry.Instructions.Add(new DropElementsInstruction(self, BigInteger.Zero, array.Length, location,
					null));
				
				break;
			
			case ClosureType closure:
				foreach (var (i, captured) in closure.CaptureTypes.Index()
					         .Where(capture => typePool.NeedsDrop(capture.Item)).Reverse())
				{
					var capture = function.CreateRegister(new ClosureFieldValue(i, closure.CaptureTypes,
						typePool.GetPointerType(captured)));
					
					entry.Instructions.Add(new RegisterInstruction(capture));
					DropInReverse(entry, [UnaryOpValue.Dereference(capture, location)]);
				}
				
				break;
		}
		
		exit.SetTerminator(ReturnTerminator.FromValue(null, location));
		return function;
	}
	
	private static BasicBlock DropPayload(LoweredFunction function, EnumSymbol type, Value self, TypePool typePool)
	{
		var location = self.SourceLocation;
		var entry = function.Blocks[0];
		var tag = function.CreateRegister(new EnumTagValue(typePool.GetTagType(type), self, location));
		var done = function.AddBlock("done");
		var cases = type.Cases
			.Where(enumCase => enumCase.Fields.Any(field => typePool.NeedsDrop(typePool.GetTypeOfMember(field))))
			.FirstOfEach(enumCase => typePool.GetCaseValue(type, enumCase))
			.Select(enumCase => (typePool.GetCaseValue(type, enumCase), DropCase(enumCase)));
		
		entry.Instructions.Add(new RegisterInstruction(tag));
		entry.SetTerminator(new SwitchTerminator(tag, done, [..cases], location));
		return done;
		
		BasicBlock DropCase(EnumCaseSymbol enumCase)
		{
			var block = function.AddBlock(enumCase.Name);
			DropInReverse(block, enumCase.Fields.Select((field, i) =>
				new EnumPayloadValue(typePool.GetTypeOfMember(field), self, enumCase, i, location)));
			
			block.SetTerminator(new BranchTerminator(done, location));
			return block;
		}
	}
	
	private static void DropInReverse(BasicBlock block, IEnumerable<Value> places) =>
		block.Instructions.AddRange(places.Reverse().Select(static place =>
			new DropInstruction(place, place.SourceLocation)));
}