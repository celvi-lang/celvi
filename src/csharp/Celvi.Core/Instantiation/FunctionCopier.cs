using System.Numerics;
using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Instantiation;

public sealed partial class FunctionCopier : ValueRebuilder
{
	private readonly TypePool _typePool;
	private readonly ModuleIndex? _modules;
	private readonly DiagnosticList _diagnostics;
	private readonly LoweredFunction _source;
	private readonly LoweredFunction _copy;
	private readonly List<BasicBlock> _order;
	private readonly IEnumerable<Symbol>? _siblings;
	private readonly bool _mayBeOpen;
	private readonly Dictionary<BasicBlock, BasicBlock> _blocks = [];
	private readonly Dictionary<RegisterValue, Value> _registers = [];
	private readonly Dictionary<VariableSymbol, LocalVariableSymbol> _locals = [];
	private IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> types;
	private Dictionary<MetadataLoop, MetadataItem> items;
	private BasicBlock target = null!;
	private int temporaryCount;
	
	private bool KeepsNames => _modules is null;
	
	private FunctionCopier(LoweredFunction source, FunctionInfo info, CopyScope scope, TypePool typePool,
		ModuleIndex? modules, DiagnosticList diagnostics)
	{
		_typePool = typePool;
		_modules = modules;
		_diagnostics = diagnostics;
		_source = source;
		_copy = new(info) { Generated = source.Generated };
		var order = CfgUtils.GetReversePostorder(source);
		_order = [..order, ..source.Blocks.Except(order)];
		types = scope.Types;
		items = scope.Items.ToDictionary();
		_siblings = scope.Siblings;
		_mayBeOpen = scope.MayBeOpen;
	}
	
	public static LoweredFunction Copy(LoweredFunction source, FunctionInfo info, TypePool typePool,
		ModuleIndex modules, DiagnosticList diagnostics)
	{
		var copier = new FunctionCopier(source, info, CopyScope.Of(info, typePool), typePool, modules, diagnostics);
		var copy = copier.Copy();
		LoweredChecker.CheckCopy(copy, typePool);
		return copy;
	}
	
	public static LoweredFunction CopyToInterpret(LoweredFunction source, FunctionInfo info, CopyScope scope,
		TypePool typePool) => new FunctionCopier(source, info, scope, typePool, null, new()).Copy();
	
	private LoweredFunction Copy()
	{
		var start = _source.Blocks[0];
		var entry = _copy.AddBlock(start.Label);
		_blocks[start] = entry;
		CopyBlocks(_source.Blocks, start, entry, "");
		_copy.Blocks.RemoveUnreachable();
		return _copy;
	}
	
	private void CopyBlocks(IEnumerable<BasicBlock> blocks, BasicBlock start, BasicBlock startCopy, string suffix)
	{
		var part = blocks.ToList();
		var loops = FindOutermostLoops(part, start);
		var insideLoops = loops.SelectMany(static loop => loop.Blocks.Where(block => block != loop.Head)).ToHashSet();
		var reachable = FindReachable(start, part.ToHashSet());
		reachable.ExceptWith(insideLoops);
		foreach (var block in part)
		{
			if (reachable.Contains(block) && block != start)
				_blocks[block] = _copy.AddBlock(block.Label + suffix);
			
			foreach (var local in block.Instructions.OfType<LocalVarInstruction>())
			{
				if (reachable.Contains(block))
					_locals[local.Symbol] = CopyLocal(local.Symbol);
				else
					_locals.Remove(local.Symbol);
			}
		}
		
		foreach (var block in _order.Where(reachable.Contains))
		{
			if (loops.Find(loop => loop.Head == block) is { } loop)
				CopyLoop(loop);
			else
				CopyBlock(block, block == start ? startCopy : _blocks[block]);
		}
	}
	
	private void CopyBlock(BasicBlock block, BasicBlock copy)
	{
		target = copy;
		foreach (var instruction in block.Instructions)
			Copy(instruction);
		
		target.SetTerminator(Copy(block.Terminator));
	}
	
	private HashSet<BasicBlock> FindReachable(BasicBlock start, HashSet<BasicBlock> part)
	{
		var reachable = new HashSet<BasicBlock>();
		var pending = new Stack<BasicBlock>([start]);
		while (pending.TryPop(out var block))
		{
			if (!part.Contains(block) || !reachable.Add(block))
				continue;
			
			foreach (var successor in GetSuccessors(block.Terminator))
				pending.Push(successor);
		}
		
		return reachable;
	}
	
	private BasicBlock[] GetSuccessors(IBlockTerminator terminator) => terminator switch
	{
		BranchTerminator t => [t.Target],
		ConditionalBranchTerminator t => Decide(t.Condition) is { } holds
			? [holds ? t.TrueTarget : t.FalseTarget]
			: [t.TrueTarget, t.FalseTarget],
		SwitchTerminator t => t.Targets,
		_ => []
	};
	
	private void Add(IInstruction instruction) => target.Instructions.Add(instruction);
	
	private void Copy(IInstruction instruction)
	{
		switch (instruction)
		{
			case MetadataLoopInstruction:
				break;
			
			case LocalVarInstruction i:
				Declare(_locals[i.Symbol], i.Initializer is NewValue created
					? new NewValue(MapType(created.Type), created.SourceLocation)
					: Copy(i.Initializer), i.SourceLocation, i.ScopeId);
				
				break;
			
			case RegisterInstruction { Register: var register } i:
				var definition = Copy(register.Definition);
				_registers[register] = definition is ConstantValue or FoldedValue { Fault: null } or UndefValue ||
				                       definition is ConversionValue && FindKnownLambda(definition) is not null
					? definition
					: AddRegister(definition, i.SourceLocation);
				
				break;
			
			case ExpressionInstruction i:
				if (Copy(i.Value) is var value and not UndefValue)
					Add(new ExpressionInstruction(value));
				
				break;
			
			case AssignInstruction i:
				Add(new AssignInstruction(Copy(i.Target), Copy(i.Value), i.SourceLocation));
				break;
			
			case ConstructInstruction i:
				if (Copy(i.Call) is CallValue call)
					Add(new ConstructInstruction(Copy(i.Target), call));
				
				break;
			
			case DropInstruction { Value: var dropped } when !IsDeclared(dropped):
				break;
			
			case DropInstruction i:
				foreach (var part in CopyDropped(i.Value).Where(IsDropped))
					Add(new DropInstruction(part, i.SourceLocation, i.Guard is { } guard ? Copy(guard) : null,
						i.IsReassignment) { LeavesEmpty = i.LeavesEmpty });
				
				break;
			
			case DropElementsInstruction i:
				CopyElementDrops(i);
				break;
			
			default:
				Add(instruction);
				break;
		}
	}
	
	private RegisterValue AddRegister(Value definition, SourceLocation location)
	{
		var register = _copy.CreateRegister(definition);
		Add(new RegisterInstruction(register) { SourceLocation = location });
		return register;
	}
	
	private bool IsDeclared(Value place) =>
		Operands.FindRoot(place) is not LocalVariableSymbol local || _locals.ContainsKey(local);
	
	private IEnumerable<Value> CopyDropped(Value value)
	{
		var copy = Copy(value);
		return value.Type is GeneratedFieldsType { Fields: var run }
			? _typePool.GetGeneratedFields((RecordSymbol)copy.Type, run, items)
				.Reverse()
				.Select(field => new AccessValue(_typePool.GetTypeOfMember(field), copy, field, value.SourceLocation))
			: [copy];
	}
	
	private bool IsDropped(Value value) =>
		(value.Type is DynType || _typePool.NeedsDrop(value.Type)) && !IsMissingElement(value);
	
	private static bool IsMissingElement(Value value) => value switch
	{
		IndexerValue { Index: ConstantValue { Value: BigInteger index }, Target.Type: ArrayType array }
			when index >= array.Length => true,
		IndexerValue v => IsMissingElement(v.Target),
		AccessValue v => IsMissingElement(v.Target),
		EnumPayloadValue v => IsMissingElement(v.Target),
		_ => false
	};
	
	private void CopyElementDrops(DropElementsInstruction drop)
	{
		if (!IsDeclared(drop.Array))
			return;
		
		var array = Copy(drop.Array);
		var type = (ArrayType)array.Type;
		var available = BigInteger.Max(type.Length - drop.Start, BigInteger.Zero);
		var count = BigInteger.Min(drop.Count ?? available, available);
		if (count.IsZero || !IsDropped(array))
			return;
		
		Add(new DropElementsInstruction(array, drop.Start, count, drop.SourceLocation,
			drop.Guard is { } guard ? Copy(guard) : null)
		{
			Flags = drop.Flags is { } flags ? Copy(flags) : null
		});
	}
	
	private IBlockTerminator Copy(IBlockTerminator terminator) => terminator switch
	{
		ReturnTerminator { Value: { } value } t => ReturnTerminator.FromValue(Copy(value), t.SourceLocation),
		BranchTerminator t => new BranchTerminator(_blocks[t.Target], t.SourceLocation),
		ConditionalBranchTerminator t when Decide(t.Condition) is { } holds =>
			new BranchTerminator(_blocks[holds ? t.TrueTarget : t.FalseTarget], t.SourceLocation),
		ConditionalBranchTerminator t => new ConditionalBranchTerminator(MapOperand(t.Condition), _blocks[t.TrueTarget],
			_blocks[t.FalseTarget], t.SourceLocation),
		SwitchTerminator t => new SwitchTerminator(MapOperand(t.Value), _blocks[t.DefaultTarget],
			[..t.Cases.Select(entry => (entry.Value, _blocks[entry.Target]))], t.SourceLocation),
		_ => terminator
	};
}