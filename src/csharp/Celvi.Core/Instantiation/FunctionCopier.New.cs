using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Instantiation;

public sealed partial class FunctionCopier
{
	private Value CreateNew(TypeSymbol type, SourceLocation location) => _typePool.FindNewConstructor(type) is null
		? new ZeroValue(type)
		: new MoveValue(Store(new NewValue(type, location), "new", location));
	
	private VariableValue Store(Value value, string hint, SourceLocation location)
	{
		var name = new Token(TokenType.Identifier, SourceLocation.None, $".c{temporaryCount++}__{hint}");
		var local = new LocalVariableSymbol(name, value.Type, true) { IsSynthesized = true };
		Declare(local, value, location, 0);
		return new VariableValue(new(local, value.Type), location);
	}
	
	private void Declare(LocalVariableSymbol local, Value value, SourceLocation location, int scopeId)
	{
		var isNew = value is NewValue;
		Add(new LocalVarInstruction(local, isNew ? new ZeroValue(value.Type) : value, location, scopeId));
		if (!isNew || _typePool.FindNewConstructor(value.Type) is not { } constructor)
			return;
		
		var place = new VariableValue(new(local, value.Type), value.SourceLocation);
		Construct(place, constructor, [UnaryOpValue.AddressOf(place, _typePool, location)], [], value.SourceLocation);
	}
	
	private UndefValue Construct(Value place, FunctionInfo constructor, List<Value> args, ImmutableArray<Value> packed,
		SourceLocation location)
	{
		var signature = constructor.Signature;
		var given = args.Count;
		for (var i = given; i < signature.FixedCount; i++)
			args.Add(Operand(Fold(_typePool.GetDefault(constructor, i - signature.RequiredCount), location)));
		
		VariableValue? values = null;
		if (signature.HasVariadicParameter && given <= signature.FixedCount)
		{
			var type = signature.ParameterTypes[^1];
			var element = _typePool.FindVariadicElement(type)!;
			if (!packed.IsEmpty)
				values = Store(new ArrayValue(_typePool.GetArrayType(element, packed.Length), packed, location),
					"values", location);
			
			var run = Store(new ZeroValue(type), "run", location);
			var data = values is null
				? new ConstantValue(_typePool.GetPointerType(element, true), null)
				: Operand(PointToFirst(values, element, location));
			
			foreach (var step in Runs.Fill(run, element, data, CreateSize(packed.Length), _typePool))
				Add(step);
			
			args.Add(new MoveValue(run));
		}
		
		Add(new ConstructInstruction(place, new CallValue(constructor, args, location)));
		if (values is not null && _typePool.NeedsDrop(values.Type))
			Add(new DropInstruction(values, location));
		
		return _nothing;
	}
	
	private ConversionValue PointToFirst(VariableValue values, TypeSymbol element, SourceLocation location)
	{
		var pointer = UnaryOpValue.AddressOf(values, _typePool, location);
		var type = _typePool.GetPointerType(element, true);
		return new(pointer, _typePool.ConversionTable.FindImplicit(pointer.Type, type)!, location);
	}
	
	private static ConstantValue CreateSize(int value) => new(NativeSymbols.UIntSize, new BigInteger(value));
	
	private UndefValue Fill(Value place, ImmutableArray<Value> values, SourceLocation location)
	{
		Add(new AssignInstruction(place, new ZeroValue(place.Type), location));
		foreach (var (field, value) in _typePool.GetMembers(place.Type).OfType<FieldSymbol>().Zip(values))
		{
			var type = _typePool.GetTypeOfMember(field);
			Add(new AssignInstruction(new AccessValue(type, place, field, location), Adapt(value, type, location),
				location));
		}
		
		return _nothing;
	}
}