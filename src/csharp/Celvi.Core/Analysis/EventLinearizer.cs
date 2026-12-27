using System.Numerics;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Analysis;

public sealed class EventLinearizer
{
	private readonly Dictionary<int, List<LocalVariableSymbol>> _scopeLocals = [];
	private List<MemoryEvent> events = [];
	
	public Func<Place, Value, BigInteger?>? ResolveIndex { get; set; }
	
	public EventLinearizer(LoweredFunction function)
	{
		foreach (var block in function.Blocks)
		{
			foreach (var instruction in block.Instructions)
			{
				if (instruction is LocalVarInstruction local)
					_scopeLocals.GetOrAdd(local.ScopeId).Add(local.Symbol);
			}
		}
	}
	
	public static OrderedDictionary<BasicBlock, List<MemoryEvent>> Linearize(LoweredFunction function)
	{
		var linearizer = new EventLinearizer(function);
		return new(function.Blocks.Select(block => KeyValuePair.Create(block, linearizer.Linearize(block))));
	}
	
	public List<MemoryEvent> Linearize(BasicBlock block) =>
		[..block.Instructions.SelectMany(Linearize), ..Linearize(block.Terminator)];
	
	public List<MemoryEvent> Linearize(IInstruction instruction)
	{
		events = [];
		AddInstruction(instruction);
		return events;
	}
	
	public List<MemoryEvent> Linearize(IBlockTerminator terminator)
	{
		events = [];
		AddValues(Operands.Of(terminator));
		return events;
	}
	
	private void AddInstruction(IInstruction instruction)
	{
		switch (instruction)
		{
			case LocalVarInstruction i:
				AddValue(i.Initializer);
				events.Add(new DefineEvent(i.Symbol, i.Initializer switch
				{
					UndefValue => DefineKind.Undef,
					DefaultValue => DefineKind.Default,
					_ => DefineKind.Value
				}, i.SourceLocation));
				
				break;
			
			case ExpressionInstruction or RegisterInstruction:
				AddValues(Operands.Of(instruction));
				break;
			
			case AssignInstruction i:
				AddValue(i.Value);
				AddWrite(i.Target);
				break;
			
			case ConstructInstruction i:
				AddArguments([..i.Call.Arguments.Skip(1)]);
				AddWrite(i.Target);
				break;
			
			case DropInstruction i:
				AddOperands(i.Value);
				if (FindPlace(i.Value) is not { } place)
					break;
				
				events.Add(new DropEvent(place, i));
				if (i.LeavesEmpty)
					events.Add(new AccessEvent(place, AccessKind.Move, i.SourceLocation)
					{
						Moved = i.Value,
						IsSkipped = true
					});
				
				break;
			
			case MetadataLoopInstruction i:
				events.Add(new MetadataLoopEvent(i));
				break;
			
			case SkippedInstruction i:
				foreach (var variable in i.Variables)
					events.Add(new SkipEvent(variable, i.SourceLocation));
				
				break;
			
			case EndScopeInstruction i when _scopeLocals.TryGetValue(i.ScopeId, out var locals):
				foreach (var local in locals)
					events.Add(new StorageDeadEvent(local, i.SourceLocation));
				
				break;
		}
	}
	
	private void AddValue(Value value)
	{
		switch (value)
		{
			case MoveValue v:
				AddAccess(v.Place, AccessKind.Move, v.CopyWrite);
				break;
			
			case MetadataValue or UnaryOpValue
			{
				Op: UnaryOperation.AddressOf,
				Operand: VariableValue { Variable.Symbol: LocalVariableSymbol { IsFilledInPlace: true } }
			}:
				break;
			
			case UnaryOpValue { Op: UnaryOperation.AddressOf } v:
				AddAccess(v.Operand, v is { IsRaw: true, Type: PointerType { IsReadOnly: false } }
					? AccessKind.Address
					: AccessKind.ReadAddress);
				
				break;
			
			case VariableValue or GlobalValue or AccessValue { Member: FieldSymbol } or IndexerValue
				or EnumPayloadValue or UnaryOpValue { Op: UnaryOperation.Dereference }:
				AddAccess(value, AccessKind.Read);
				break;
			
			case AccessValue { Target.Type: ArrayType } length:
				AddOperands(length.Target);
				break;
			
			case CallValue v:
				AddArguments(v.Arguments);
				break;
			
			case IndirectCallValue v:
				AddValue(v.Target);
				AddArguments(v.Arguments);
				break;
			
			default:
				AddValues(Operands.Of(value));
				break;
		}
	}
	
	private void AddWrite(Value target)
	{
		AddOperands(target);
		if (FindPlace(target) is { } place)
			events.Add(new WriteEvent(place, target.SourceLocation));
	}
	
	private void AddArguments(IReadOnlyList<Value> arguments)
	{
		AddValues(arguments);
		foreach (var lent in arguments.SkipLast(1).SelectMany(FindLent))
		{
			if (FindPlace(lent) is { } place)
				events.Add(new AccessEvent(place, AccessKind.Read, lent.SourceLocation));
		}
	}
	
	private static IEnumerable<Value> FindLent(Value argument) => argument.Definition switch
	{
		UnaryOpValue { Op: UnaryOperation.AddressOf } v => [v.Operand],
		ConversionValue v => FindLent(v.Source),
		_ => []
	};
	
	private void AddValues(IEnumerable<Value> values)
	{
		foreach (var value in values)
			AddValue(value);
	}
	
	private void AddAccess(Value place, AccessKind kind, SourceLocation? copyWrite = null)
	{
		AddOperands(place);
		if (FindPlace(place) is { } target)
			events.Add(new AccessEvent(target, kind, place.SourceLocation)
			{
				CopyWrite = copyWrite,
				Moved = kind == AccessKind.Move ? place : null
			});
	}
	
	private void AddOperands(Value place)
	{
		switch (place)
		{
			case VariableValue or GlobalValue:
				break;
			
			case UnaryOpValue { Op: UnaryOperation.Dereference } v:
				if (FindPlace(v) is null)
					AddValue(v.Operand);
				
				break;
			
			case IndexerValue { Target.Type: StringType }:
				AddValues(Operands.Of(place));
				break;
			
			case IndexerValue v:
				AddOperands(v.Target);
				AddValue(v.Index);
				break;
			
			case AccessValue or EnumPayloadValue:
				AddOperands(Operands.Of(place).Single());
				break;
			
			default:
				AddValue(place);
				break;
		}
	}
	
	internal static Place? GetPlace(Value value) => GetPlace(value, null);
	
	private Place? FindPlace(Value value) => GetPlace(value, ResolveIndex);
	
	private static Place? GetPlace(Value value, Func<Place, Value, BigInteger?>? resolve) => value switch
	{
		VariableValue v => new(v.Variable.Symbol, []),
		GlobalValue v => new(v.Global.Symbol, []),
		UnaryOpValue
			{
				Op: UnaryOperation.Dereference,
				Operand.Definition: VariableValue { Variable.Symbol: var symbol } operand
			} =>
			symbol switch
			{
				ParameterSymbol { Mode: ParameterMode.Mut } => new(symbol, []),
				LocalVariableSymbol { IsAlias: true } => new(symbol, [new DerefProjection()]),
				ParameterSymbol { Mode: ParameterMode.Value } or LocalVariableSymbol { Captured: null }
					when operand.Type is PointerType => new(symbol, [new DerefProjection()]),
				_ => null
			},
		AccessValue { Target.Type: RecordSymbol { IsUnion: true } } v => GetPlace(v.Target, resolve),
		AccessValue { Member: LoopFieldSymbol { Loop: { Kind: MetadataListKind.Fields } loop } field } v =>
			GetPlace(v.Target, resolve)?.Project(new PairProjection(loop.Pairing?.Local, loop.Pairing?.Source ?? loop,
				false) { Field = field }),
		AccessValue { Member: FieldSymbol field } v => GetPlace(v.Target, resolve)?.Project(new FieldProjection(field)),
		IndexerValue { Target.Type: StringType } => null,
		IndexerValue v => GetPlace(v.Target, resolve) is { } target
			? target.Project(new IndexProjection(GetConstantIndex(v.Index) ?? resolve?.Invoke(target, v.Index))
			{
				Source = v.Index
			})
			: null,
		EnumPayloadValue v => GetPlace(v.Target, resolve)?.Project(new PayloadProjection(v.Case, v.Index)),
		_ => null
	};
	
	private static BigInteger? GetConstantIndex(Value index) =>
		index is ConstantValue { Value: BigInteger value } ? value : null;
}