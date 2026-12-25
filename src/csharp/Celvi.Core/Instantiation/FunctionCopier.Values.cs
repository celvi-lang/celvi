using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Instantiation;

public sealed partial class FunctionCopier
{
	protected override Value MapPlace(Value place) => Copy(place) is var copy && Operands.IsFlatBase(copy)
		? copy
		: AddRegister(copy, place.SourceLocation);
	
	protected override Value MapOperand(Value operand) => Operand(Copy(operand));
	
	private Value Operand(Value value) => Operands.IsOperand(value) ? value : AddRegister(value, value.SourceLocation);
	
	private Value Copy(Value value)
	{
		if (value is RegisterValue register)
			return _registers[register];
		
		if (Decide(value) is { } holds)
			return holds ? ConstantValue.True : ConstantValue.False;
		
		var location = value.SourceLocation;
		return value switch
		{
			ConstantValue v => MapType(v.Type) is var type && type == v.Type
				? v
				: new ConstantValue(type, v.Value) { FloatBits = v.FloatBits },
			ZeroValue v => new ZeroValue(MapType(v.Type)),
			DefaultValue v => new DefaultValue(MapType(v.Type)),
			UndefValue v => new UndefValue(MapType(v.Type)),
			NewValue v => CreateNew(MapType(v.Type), location),
			SizeOfValue v => new SizeOfValue(MapType(v.Target), location),
			AlignOfValue v => new AlignOfValue(MapType(v.Target), location),
			ValueParameterValue v when MapType(v.Parameter) is ValueArgumentType { Value: var argument } =>
				CreateInteger(v, argument),
			TypeConstantValue v when KeepsNames => new TypeConstantValue(MapUse(v.Use), MapType(v.Type), location),
			TypeConstantValue v => new FoldedValue(FindTypeConstant(v.Use), location),
			FoldedValue v => new FoldedValue(MapConstant(v.Constant), location),
			MetadataValue v when !IsOpen(v) => CopyMetadata(v),
			VariableValue { Variable: var (symbol, type) } => new VariableValue(
				new(symbol is LocalVariableSymbol local ? MapLocal(local) : symbol, MapType(type)), location),
			GlobalValue v => new GlobalValue(MapGlobal(v.Global), location),
			FunctionReferenceValue v => new FunctionReferenceValue(MapReference(v.Function), MapType(v.Type), location),
			ClosureFieldValue v => new ClosureFieldValue(v.Index, v.Fields.Select(MapType), MapType(v.Type)),
			AccessValue { Member: GeneratedFieldsSymbol } v => Copy(v.Target),
			AccessValue { Member: LoopFieldSymbol { Loop: { CaseLoop: { } caseLoop } loop } } v
				when items.ContainsKey(loop) =>
				new EnumPayloadValue(items[loop].Type!, MapPlace(v.Target), items[caseLoop].Case!, items[loop].Index,
					location),
			IndirectCallValue
			{
				Target: MetadataValue { Kind: MetadataKind.BoundMethod or MetadataKind.BoundSetter } method
			} v when !IsOpen(method) => Call(FindBoundFunction(method),
				[..v.Arguments.Prepend(method.Subject!).Select(MapOperand)],
				location),
			IndirectCallValue v => CallFunctionValue(v),
			CallValue v => Call(MapFunction(v.Function), [..v.Arguments.Select(MapOperand)], location),
			ConversionValue { Conversion: FunctionConversion c } v => Call(MapFunction(c.Function),
				[MapOperand(v.Source)], location),
			_ => Rebuild(value)
		};
	}
	
	private LocalVariableSymbol MapLocal(LocalVariableSymbol local) =>
		KeepsNames ? _locals.GetValueOrDefault(local, local) : _locals[local];
	
	private LocalVariableSymbol CopyLocal(LocalVariableSymbol local) =>
		new(local.Identifier, MapType(local.Type), local.IsMutable)
		{
			IsSynthesized = local.IsSynthesized,
			IsConstant = local.IsConstant,
			Captured = local.Captured
		};
	
	protected override TypeSymbol MapType(TypeSymbol type) => _typePool.Substitute(type, types) switch
	{
		GeneratedFieldsType run => run.Owner,
		var mapped => mapped
	};
	
	protected override FunctionInfo MapFunction(FunctionInfo function)
	{
		function = _typePool.FindFunctionCopy(function, _siblings, items);
		return types.Count == 0 ? function : _typePool.SubstituteFunction(function, types);
	}
	
	private FunctionInfo MapReference(FunctionInfo function) => KeepsNames
		? MapFunction(function)
		: Forwarders.SkipUnneeded(MapFunction(function), _typePool);
	
	protected override MemberSymbol MapMember(TypeSymbol owner, MemberSymbol member) => member switch
	{
		LoopFieldSymbol field when items.TryGetValue(field.Loop, out var item) => item.Field!,
		FieldSymbol => _typePool.FindFormCopy(owner, member, items) as FieldSymbol ?? member,
		_ => member
	};
	
	protected override EnumCaseSymbol MapCase(TypeSymbol owner, EnumCaseSymbol enumCase) =>
		((EnumSymbol)owner).Cases.First(mapped => mapped.Name == enumCase.Name);
	
	private GlobalInfo MapGlobal(GlobalInfo global)
	{
		if (global.Symbol.ContainingType is not NamedTypeSymbol owner || !TypePool.ContainsTypeParameters(owner))
			return global;
		
		var instance = (NamedTypeSymbol)MapType(owner);
		if (KeepsNames && TypePool.ContainsTypeParameters(instance))
			return global;
		
		var symbol = _typePool.FindFormCopy(instance, global.Symbol, items) as GlobalSymbol ??
		             instance.StaticFields.First(field => field.Definition == global.Symbol);
		
		return KeepsNames
			? global with { Symbol = symbol, Type = MapType(global.Type) }
			: _typePool.InstantiateGlobal(symbol, _modules);
	}
	
	private Constant MapConstant(Constant constant) => types.Count == 0 && _siblings is null
		? constant
		: TypePool.MapConstant(constant, MapType, MapReference);
	
	private TypeConstantUse MapUse(TypeConstantUse use) =>
		TypePool.FindConstantCopy(_typePool.Substitute(use, types), _siblings, items);
	
	private Constant FindTypeConstant(TypeConstantUse use) => _typePool.TypeConstantValue?.Invoke(MapUse(use)) is
		{ } constant and not InvalidConstant
		? constant
		: throw new InvalidOperationException($"Trait constant '{use.Constant.Name}' has no value");
	
	protected override Conversion MapConversion(Conversion conversion)
	{
		var (from, to) = (MapType(conversion.From), MapType(conversion.To));
		return conversion switch
		{
			NativeConversion c => new NativeConversion(from, to, c.Kind, c.Cost),
			FreeConversion c => new FreeConversion(from, to, c.Kind),
			EnumConversion => new EnumConversion(from, to),
			MatchConversion => new MatchConversion(from, to),
			NeverConversion => new NeverConversion(to),
			IdentityConversion => new IdentityConversion(to),
			DynConversion c => new DynConversion(from, to, MapType(c.ObjectType), [..c.Members.Select(MapFunction)]),
			DynUpcastConversion => new DynUpcastConversion(from, to),
			DynTestConversion c => new DynTestConversion(from, MapType(c.Tested)),
			DynLayoutConversion c => new DynLayoutConversion(from, c.IsAlignment),
			DynCastConversion c => new DynCastConversion(from, to, c.Kind, c.Cost),
			CallableConversion => new CallableConversion(from, (FunctionType)to),
			ExternalFunctionConversion => new ExternalFunctionConversion((FunctionType)from, (FunctionType)to),
			DiscardConversion => new DiscardConversion((FunctionType)from, (FunctionType)to),
			FunctionConversion c => new FunctionConversion(MapFunction(c.Function), c.Kind, c.Cost),
			_ => conversion
		};
	}
}