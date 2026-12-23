using System.Globalization;
using System.Numerics;
using System.Text;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Diagnostics;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed partial class CodeGenerator
{
	private readonly Dictionary<MetadataLoop, MetadataItem> _activeItems = [];
	private NamedTypeSymbol? copyInstance;
	
	private void InCopy(FunctionSymbol function, Action build)
	{
		var outer = substitution;
		var added = new List<MetadataLoop>();
		var outerInstance = copyInstance;
		if (TemplateScope.FindCopy(function) is { IsEmpty: false } copy)
		{
			foreach (var (loop, item) in copy.Items)
			{
				if (_activeItems.TryAdd(loop, item))
					added.Add(loop);
			}
			
			var map = outer.ToDictionary();
			foreach (var (parameter, type) in copy.Substitution)
				map[parameter] = type;
			
			substitution = map;
			copyInstance = copy.Instance ?? outerInstance;
		}
		
		substitution = _typePool.ActivateIndexed(function, _activeItems, substitution, added)!;
		try
		{
			build();
		}
		finally
		{
			copyInstance = outerInstance;
			substitution = outer;
			foreach (var loop in added)
				_activeItems.Remove(loop);
		}
	}
	
	private EnumPayloadValue? ExpandPayload(AccessValue v) =>
		v.Member is LoopFieldSymbol { Loop: { CaseLoop: { } caseLoop } loop }
			? new EnumPayloadValue(_activeItems[loop].Type!, v.Target, _activeItems[caseLoop].Case!,
				_activeItems[loop].Index, v.SourceLocation)
			: null;
	
	private LLVMValueRef EmitCaseTest(MetadataValue v, MetadataItem active, LLVMBuilderRef builder)
	{
		var enumType = (EnumSymbol)Substitute(v.Subject!.Type);
		var tagType = _typePool.GetTagType(enumType);
		var tag = EmitValue(new EnumTagValue(tagType, v.Subject, v.SourceLocation), builder);
		var caseTag = EmitIntegerConstant(new IntegerConstant(tagType, _typePool.GetCaseValue(enumType, active.Case!)));
		return builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, tag, caseTag, "is_case");
	}
	
	private LLVMValueRef EmitCaseValue(MetadataValue v, MetadataItem active, LLVMBuilderRef builder)
	{
		var enumType = (EnumSymbol)Substitute(v.Type);
		var enumCase = active.Case!;
		var payload = _typePool.GetPayloadTypes(enumType, enumCase).Select(static type => new DefaultValue(type));
		return EmitValue(new EnumValue(enumType, enumCase, payload, v.SourceLocation), builder);
	}
	
	private static MetadataValue? FindBoundMethod(Value target) => target switch
	{
		ConversionValue
			{
				Source: MetadataValue { Kind: MetadataKind.BoundMethod or MetadataKind.BoundSetter } method
			} =>
			method,
		MetadataValue { Kind: MetadataKind.BoundMethod or MetadataKind.BoundSetter } method => method,
		_ => null
	};
	
	private LLVMValueRef EmitBoundMethodCall(IndirectCallValue call, MetadataValue method, LLVMBuilderRef builder)
	{
		var item = _activeItems[method.Loop!];
		var function = method.Kind == MetadataKind.BoundSetter ? item.Setter!.Value : FindItemFunction(method, item);
		return EmitValue(new CallValue(function, [method.Subject!, ..call.Arguments], call.SourceLocation), builder);
	}
	
	private BigInteger CountListItems(MetadataValue v, MetadataItem? active) => v.ListKind switch
	{
		MetadataListKind.Parameters or MetadataListKind.TypeParameters =>
			TypePool.CountFunctionItems(active!, v.ListKind),
		MetadataListKind.Payload => active!.Case!.Fields.Length,
		_ => _typePool.CountItems(Substitute(v.Described!), v.ListKind, v.View!)
	};
	
	private FunctionInfo FindItemFunction(MetadataValue v, MetadataItem item) =>
		v.Described is { } standIn && v.Loop!.FindInstantiation(standIn) is { } instantiation
			? _typePool.InstantiateItem(Substitute(v.Loop.Described), item.Function!.Value,
				[..instantiation.Arguments.Select(Substitute)])!.Value
			: item.Function!.Value;
	
	private static List<MetadataLoopRegion> FindOutermostRegions(IEnumerable<MetadataLoopRegion> regions)
	{
		var list = regions.ToList();
		return [..list.Where(region => !list.Any(other => other != region && other.Blocks.Contains(region.Head)))];
	}
	
	private void EmitMetadataLoop(LoweredFunction function, MetadataLoopRegion region,
		Dictionary<BasicBlock, LLVMBasicBlockRef> outerMap, LLVMBuilderRef builder)
	{
		var loop = region.Loop;
		var entry = outerMap[region.Head];
		var done = ((ConditionalBranchTerminator)region.Head.Terminator).FalseTarget;
		var described = Substitute(loop.Described);
		if (loop.Kind == MetadataListKind.Fields && described is RecordSymbol { IsUnion: true })
			Diagnostics.Add(new(DiagnosticSeverity.Error, region.Head.Terminator.SourceLocation,
				"Cannot list the fields of unions"));
		
		var items = _typePool.FindItems(loop, described, _activeItems);
		var blocks = function.Blocks.Where(region.Blocks.Contains).ToList();
		var nested = FindOutermostRegions(function.MetadataLoops.Where(other =>
			other != region && region.Blocks.Contains(other.Head)));
		
		var nestedBlocks = nested.SelectMany(static other => other.Blocks).ToHashSet();
		var functionValue = entry.Parent;
		var heads = items.Select((_, k) => _context.AppendBasicBlock(functionValue, $"{region.Head.Label}.{k}"))
			.ToList();
		
		builder.PositionAtEnd(entry);
		builder.BuildBr(heads.Count > 0 ? heads[0] : outerMap[done]);
		
		var outerSubstitution = substitution;
		for (var k = 0; k < items.Count; k++)
		{
			var map = new Dictionary<BasicBlock, LLVMBasicBlockRef>(outerMap);
			foreach (var block in blocks.Where(block => block != region.Head &&
			                                            (!nestedBlocks.Contains(block) ||
			                                             nested.Any(other => other.Head == block))))
				map[block] = _context.AppendBasicBlock(functionValue, $"{block.Label}.{k}");
			
			map[region.Head] = k + 1 < heads.Count ? heads[k + 1] : outerMap[done];
			substitution = _typePool.ExtendCopy(outerSubstitution, loop, items[k]);
			_activeItems[loop] = items[k];
			var indexed = new List<MetadataLoop>();
			substitution = _typePool.ActivateIndexed(function.Info.Symbol, _activeItems, substitution, indexed)!;
			var reachable = FindReachableInCopy(region);
			AllocateLocals(blocks.Where(block => !nestedBlocks.Contains(block) && reachable.Contains(block)), builder);
			foreach (var block in blocks)
			{
				if (nestedBlocks.Contains(block))
				{
					if (nested.FirstOrDefault(other => other.Head == block) is not { } inner)
						continue;
					
					if (reachable.Contains(block))
						EmitMetadataLoop(function, inner, map, builder);
					else
					{
						builder.PositionAtEnd(map[block]);
						builder.BuildUnreachable();
					}
					
					continue;
				}
				
				builder.PositionAtEnd(block == region.Head ? heads[k] : map[block]);
				if (!reachable.Contains(block))
				{
					builder.BuildUnreachable();
					continue;
				}
				
				EnterBlock(block);
				foreach (var instruction in block.Instructions)
					EmitInstruction(builder, instruction);
				
				EmitTerminator(builder, block.Terminator, map);
			}
			
			_activeItems.Remove(loop);
			foreach (var activated in indexed)
				_activeItems.Remove(activated);
		}
		
		substitution = outerSubstitution;
	}
	
	private void AllocateLocals(IEnumerable<BasicBlock> blocks, LLVMBuilderRef builder)
	{
		foreach (var local in blocks.SelectMany(static block => block.Instructions).OfType<LocalVarInstruction>())
			current.Variables[new(local.Symbol, local.Symbol.Type)] = IsStoredConstant(local)
				? GetConstantStorage(local.Symbol.Type, ((FoldedValue)local.Initializer).Constant)
				: BuildEntryAlloca(builder, MapTypeSymbol(local.Symbol.Type), local.Symbol.Name);
	}
	
	private HashSet<BasicBlock> FindReachableInCopy(MetadataLoopRegion region) =>
		FindReachable(region.Head, region.Blocks);
	
	private HashSet<BasicBlock> FindReachable(BasicBlock start, HashSet<BasicBlock>? within)
	{
		var reachable = new HashSet<BasicBlock>();
		var pending = new Stack<BasicBlock>([start]);
		while (pending.TryPop(out var block))
		{
			if (within?.Contains(block) == false || !reachable.Add(block))
				continue;
			
			foreach (var successor in GetLiveSuccessors(block.Terminator, within is not null && block == start))
				pending.Push(successor);
		}
		
		return reachable;
	}
	
	private IEnumerable<BasicBlock> GetLiveSuccessors(IBlockTerminator terminator, bool isHead) => terminator switch
	{
		BranchTerminator branch when !isHead => [branch.Target],
		ConditionalBranchTerminator conditional => FoldMetadata(conditional.Condition) switch
		{
			true => [conditional.TrueTarget],
			false => [conditional.FalseTarget],
			null => [conditional.TrueTarget, conditional.FalseTarget]
		},
		SwitchTerminator switchTerminator =>
			switchTerminator.Cases.Select(static c => c.Target).Append(switchTerminator.DefaultTarget),
		_ => []
	};
	
	private bool? FoldMetadata(Value value) => value switch
	{
		MetadataValue { Kind: MetadataKind.PairTest, Loop: { } paired } =>
			_typePool.FindPairedItem(paired, _activeItems, substitution)?.Holds,
		MetadataValue metadata => _typePool.FoldMetadataTest(metadata.Kind, metadata.Loop,
			metadata.Loop is { } loop ? _activeItems.GetValueOrDefault(loop) : null, substitution, metadata.Tested,
			metadata.Described, metadata.IsConstantTest),
		BinOpValue binary when FoldLength(binary.Left) is { } left && FoldLength(binary.Right) is { } right =>
			binary.Op switch
			{
				BinaryOperation.Equal => left == right,
				BinaryOperation.NotEqual => left != right,
				BinaryOperation.Greater => left > right,
				BinaryOperation.GreaterEqual => left >= right,
				BinaryOperation.Less => left < right,
				BinaryOperation.LessEqual => left <= right,
				_ => null
			},
		_ => null
	};
	
	private BigInteger? FoldLength(Value value) => value switch
	{
		MetadataValue { Kind: MetadataKind.ListLength } length when length.Loop is null ||
		                                                            _activeItems.ContainsKey(length.Loop) =>
			CountListItems(length, length.Loop is { } loop ? _activeItems[loop] : null),
		ConstantValue { Value: BigInteger constant } => constant,
		ConversionValue { Source: var source } => FoldLength(source),
		MetadataValue { Kind: MetadataKind.ItemIndex, Loop: { } loop } when _activeItems.TryGetValue(loop, out var item)
			=>
			item.Index,
		VariableValue
		{
			Variable.Symbol: LocalVariableSymbol
			{
				ConstantValue: ParametricConstant
				{
					Value: ResolvedMetadataExpressionNode { Kind: MetadataKind.ItemIndex, Loop: { } position }
				}
			}
		} when _activeItems.TryGetValue(position, out var at) => at.Index,
		FoldedValue { Constant: IntegerConstant constant } => constant.Value,
		_ => null
	};
	
	private LLVMValueRef EmitName(TypeSymbol type, string name)
	{
		if (type != NativeSymbols.CStr)
			return EmitConstant(CreateStr(name));
		
		var bytes = new byte[Encoding.UTF8.GetByteCount(name) + 1];
		Encoding.UTF8.GetBytes(name, bytes);
		return EmitConstant(new ConstantValue(NativeSymbols.CStr, bytes));
	}
	
	private string FoldText(MetadataValue v) =>
		string.Concat(v.Parts.Select((part, i) => FoldTextPart(part) + v.Texts[i + 1]).Prepend(v.Texts[0]));
	
	private string FoldTextPart(Value part) => part switch
	{
		MetadataValue { Kind: MetadataKind.TypeName or MetadataKind.ModulePath } name =>
			TypePool.DescribeName(Substitute(name.Described!), name.Kind == MetadataKind.ModulePath),
		MetadataValue { Kind: MetadataKind.ItemName, Loop: { } loop } => _activeItems[loop].Name,
		MetadataValue { Kind: MetadataKind.Text } text => FoldText(text),
		MetadataValue { Kind: MetadataKind.ArgumentValue, Loop: { } loop } =>
			((ValueArgumentType)_activeItems[loop].Type!).Value.ToString(CultureInfo.InvariantCulture),
		_ => FoldLength(part)?.ToString(CultureInfo.InvariantCulture) ?? throw new InvalidOperationException()
	};
	
	private LLVMValueRef FindParameterStorage(ParameterSymbol parameter) =>
		current.Variables.First(pair => pair.Key.Symbol == parameter).Value;
	
	private LLVMValueRef EmitMetadata(MetadataValue v, LLVMBuilderRef builder)
	{
		if (FoldMetadata(v) is { } folded)
			return folded ? _true : _false;
		
		var active = v.Loop is { } loop ? _activeItems[loop] : null;
		return v.Kind switch
		{
			MetadataKind.TypeName or MetadataKind.ModulePath => EmitName(v.Type,
				TypePool.DescribeName(Substitute(v.Described!), v.Kind == MetadataKind.ModulePath)),
			MetadataKind.ListLength => EmitIntegerConstant(new IntegerConstant(v.Type, CountListItems(v, active))),
			MetadataKind.ItemName => EmitName(v.Type, active!.Name),
			MetadataKind.Visibility => EmitEnumConstant(new EnumConstant(v.Type,
				active is null ? TypePool.GetVisibility(Substitute(v.Described!)) : TypePool.GetVisibility(active),
				[])),
			MetadataKind.Text => EmitName(v.Type, FoldText(v)),
			MetadataKind.ItemIndex => EmitIntegerConstant(new IntegerConstant(v.Type, new BigInteger(active!.Index))),
			MetadataKind.CaseValue => EmitCaseValue(v, active!, builder),
			MetadataKind.FunctionValue => EmitFunctionReference(FindItemFunction(v, active!), Substitute(v.Type)),
			MetadataKind.ConstantValue => EmitGlobalLoad(active!.Global!.Value, builder),
			MetadataKind.VariableAddress when v.Loop!.SplicedParameters is { } parameters =>
				FindParameterStorage(parameters[active!.Index]),
			MetadataKind.VariableAddress => EmitGlobalAddress(active!.Global!.Value, builder),
			MetadataKind.ArgumentValue => EmitIntegerConstant(new IntegerConstant(Substitute(v.Type),
				((ValueArgumentType)active!.Type!).Value)),
			MetadataKind.CaseTest => EmitCaseTest(v, active!, builder),
			MetadataKind.AttributeAddress => _typePool.FindAttribute(active,
				v.Described is { } owner ? Substitute(owner) : null, Substitute(v.Tested!)) is { } attribute
				? GetConstantStorage(attribute.Type, attribute.Value)
				: LLVMValueRef.CreateConstNull(MapTypeSymbol(v.Type)),
			_ => throw new InvalidOperationException()
		};
	}
}