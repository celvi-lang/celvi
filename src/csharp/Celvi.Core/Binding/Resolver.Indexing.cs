using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<(MetadataListType List, object Position), (MetadataLoop Loop, LocalVariableSymbol Local
			)>
		_indexedItems = [];
	
	private readonly Dictionary<IndexerExpressionNode, LocalVariableSymbol> _indexerItems =
		new(ReferenceEqualityComparer.Instance);
	
	private bool IsItemMember(IExpressionNode variable, Token member, NativeMemberIntrinsic intrinsic) =>
		variable switch
		{
			VarExpressionNode name => CurrentResolutionContext.ResolveNear(name.Identifier.Text) is LocalVariableSymbol
			{
				Type: LoopItemType info
			} && HasIntrinsic(info, member, intrinsic),
			IndexerExpressionNode => true,
			_ => false
		};
	
	private bool HasIntrinsic(TypeSymbol item, Token member, NativeMemberIntrinsic intrinsic) =>
		_typePool.ResolveMember(item, member.Text) is PropertySymbol
		{
			Getter: NativeAccessor { Intrinsic: var found }
		} && found == intrinsic;
	
	private LocalVariableSymbol? FindItemVariable(IExpressionNode target, bool resolves = true)
	{
		switch (target)
		{
			case VarExpressionNode variable when CurrentResolutionContext.ResolveNear(variable.Identifier.Text) is
				LocalVariableSymbol { Type: LoopItemType } local:
				MarkUsed(local);
				RecordName?.Invoke(variable.Identifier, local);
				return local;
			
			case IndexerExpressionNode indexer when _indexerItems.TryGetValue(indexer, out var indexed):
				return indexed;
			
			case IndexerExpressionNode indexer when resolves:
				var checkpoint = OpenCheckpoint();
				if (VisitNode(indexer) is ResolvedVarExpressionNode
				    {
					    Symbol: LocalVariableSymbol { Type: LoopItemType } found
				    })
				{
					Commit(checkpoint);
					return found;
				}
				
				Rollback(checkpoint);
				return null;
			
			default:
				return null;
		}
	}
	
	private IResolvedExpressionNode ResolveIndexedItem(IndexerExpressionNode node, IResolvedExpressionNode target,
		MetadataListType list)
	{
		var text = target.Syntax.SourceLocation.GetText().ToString();
		if (node.Arguments is not [var argument])
			return Error(node, $"'{text}' takes one index", CurrentTargetType);
		
		var index = VisitNode(argument, null);
		if (IsInvalid(index))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		object position;
		if (EvaluateInCopy(index) is IntegerConstant { Value: var value } && value >= 0 && value <= int.MaxValue)
		{
			var k = (int)value;
			if (!KnowsLength(list, k + 1) && FindListLength(target, list) is var length && !(length > k))
				return Error(node, length is not null
						? $"'{text}' has no item {k}"
						: $"Cannot use '{node.SourceLocation.GetText()}' outside a test of '{text}.length'",
					CurrentTargetType);
			
			position = k;
		}
		else if (FindPositionLoop(index) is { } loop)
		{
			if (loop.List != list && !KnowsLength(list, loop) &&
			    !(FindListLength(target, list) is { } length && KnowsBelow(loop, length)))
				return Error(node, $"Cannot use '{node.SourceLocation.GetText()}' outside a test of '{text}.length'",
					CurrentTargetType);
			
			position = loop;
		}
		else
			return Error(node, "List indexes must be constants", CurrentTargetType, argument);
		
		if (!_indexedItems.TryGetValue((list, position), out var indexed))
		{
			var loop = new MetadataLoop(list, $"{text}[{argument.SourceLocation.GetText()}]")
			{
				Owner = CurrentResolutionContext.ContainingFunction?.Symbol,
				View = ViewFields(list.Described),
				FixedIndex = position as int?,
				PositionLoop = position as MetadataLoop
			};
			
			if (loop.Kind != MetadataListKind.Cases)
				_fieldTypeLoops[loop.ItemType] = loop;
			
			if (loop.Owner is { } owner)
				_typePool.IndexedLoops.GetOrAdd(owner).Add(loop);
			
			_indexedItems[(list, position)] = indexed = (loop, new(new(TokenType.Identifier, node.SourceLocation,
				loop.VariableName), _typePool.CreateLoopVariableType(loop), false) { IsLoopBinding = true });
		}
		
		var (item, local) = indexed;
		_indexerItems[node] = local;
		return item.BindsType
			? new ResolvedTypeOfExpressionNode(item.ItemType, local.Type, node)
			: new ResolvedVarExpressionNode(local, local.Type, node);
	}
	
	private static MetadataLoop? FindPositionLoop(IResolvedExpressionNode index) => index switch
	{
		ResolvedVarExpressionNode
		{
			Symbol: LocalVariableSymbol
			{
				ConstantValue: ParametricConstant
				{
					Value: ResolvedMetadataExpressionNode { Kind: MetadataKind.ItemIndex, Loop: var loop }
				}
			}
		} => loop,
		ResolvedConversionExpressionNode { Source: var inner } => FindPositionLoop(inner),
		_ => null
	};
	
	private TypeSymbol? ResolveIndexedType(IndexerExpressionNode node)
	{
		var checkpoint = OpenCheckpoint();
		if (VisitNode(node.Target) is not ResolvedTypeOfExpressionNode { Type: MetadataListType list } target)
		{
			Rollback(checkpoint);
			return null;
		}
		
		Commit(checkpoint);
		return ResolveIndexedItem(node, target, list) switch
		{
			ResolvedTypeOfExpressionNode { Described: TypeParameterSymbol item } when
				_fieldTypeLoops.GetValueOrDefault(item) is { FixedIndex: not null } or { PositionLoop: not null } =>
				CurrentResolutionContext.Narrow(item),
			ResolvedInvalidExpressionNode => NativeSymbols.Invalid,
			_ => null
		};
	}
	
	private Constant? EvaluateInCopy(IResolvedExpressionNode node) =>
		_evaluator.InCopy(CurrentResolutionContext.Template?.Binding, () =>
			_evaluator.FindConstantError(node) is null ? _evaluator.EvaluateRequired(node) : null);
	
	private BigInteger? FindListLength(IResolvedExpressionNode target, MetadataListType list)
	{
		if (list is { IsPack: true, FunctionLoop: { } loop } && FindPackShape(loop) is { } shape)
			return shape.ParameterTypes.Length - GetPackOffset(loop);
		
		return EvaluateInCopy(CountItems(target.Syntax, list)) is IntegerConstant { Value: var length } ? length : null;
	}
	
	private bool KnowsLength(MetadataListType list, BigInteger minimum) =>
		FindKnownLengths().Any(known => known.List == list && known.Position is null && known.Minimum >= minimum);
	
	private bool KnowsLength(MetadataListType list, MetadataLoop position) =>
		FindKnownLengths().Any(known => known.List == list && known.Position == position);
	
	private IEnumerable<LengthFact> FindKnownLengths() =>
	[
		..CurrentResolutionContext.KnownLengths.IsDefault ? [] : CurrentResolutionContext.KnownLengths,
		..CurrentResolutionContext.Template?.Binding?.KnownLengths ?? []
	];
	
	private static IEnumerable<LengthFact> FindLengthFacts(IResolvedExpressionNode condition, bool holds)
	{
		foreach (var (test, held) in FindKnownTests(condition, holds))
		{
			if (test is not ResolvedBinaryOpExpressionNode { Operation: NativeImpl { Op: var op } } binary)
				continue;
			
			var (length, other, compared) = binary.Left is ResolvedMetadataExpressionNode { List: not null }
				? (binary.Left, binary.Right, op)
				: (binary.Right, binary.Left, Mirror(op));
			
			if (FindBound(binary, op, held) is { } bound)
				yield return bound;
			
			if (length is not ResolvedMetadataExpressionNode { List: { } list })
				continue;
			
			if (Unconvert(other) is ResolvedLiteralExpressionNode { Value: BigInteger c } &&
			    FindMinimum(compared, held, c) is { } minimum)
				yield return new(list, minimum, null);
			else if (FindPositionLoop(other) is { } position &&
			         (compared, held) is (TokenType.OpGreater, true) or (TokenType.OpLessEqual, false))
				yield return new(list, 0, position);
		}
	}
	
	private static IResolvedExpressionNode Unconvert(IResolvedExpressionNode node) =>
		node is ResolvedConversionExpressionNode { Source: var inner } ? Unconvert(inner) : node;
	
	private static BigInteger? FindMinimum(TokenType op, bool holds, BigInteger c) => (op, holds) switch
	{
		(TokenType.OpGreater, true) or (TokenType.OpLessEqual, false) => c + 1,
		(TokenType.OpGreaterEqual, true) or (TokenType.OpLess, false) or (TokenType.OpEqualEqual, true) or
			(TokenType.OpBangEqual, false) => c,
		(TokenType.OpEqualEqual, false) or (TokenType.OpBangEqual, true) when c.IsZero => 1,
		_ => null
	};
	
	private static LengthFact? FindBound(ResolvedBinaryOpExpressionNode binary, TokenType op, bool held)
	{
		var (position, other, compared) = FindPositionLoop(binary.Left) is { } left
			? (left, binary.Right, op)
			: (FindPositionLoop(binary.Right), binary.Left, Mirror(op));
		
		if (position is null || Unconvert(other) is not ResolvedLiteralExpressionNode { Value: BigInteger c })
			return null;
		
		return (compared, held) switch
		{
			(TokenType.OpLess, true) or (TokenType.OpGreaterEqual, false) => new(null, c, position),
			(TokenType.OpLessEqual, true) or (TokenType.OpGreater, false) => new(null, c + 1, position),
			_ => null
		};
	}
	
	private bool KnowsBelow(MetadataLoop position, BigInteger length) =>
		FindKnownLengths().Any(known => known.List is null && known.Position == position && known.Minimum <= length);
	
	private static TokenType Mirror(TokenType op) => op switch
	{
		TokenType.OpGreater => TokenType.OpLess,
		TokenType.OpLess => TokenType.OpGreater,
		TokenType.OpGreaterEqual => TokenType.OpLessEqual,
		TokenType.OpLessEqual => TokenType.OpGreaterEqual,
		_ => op
	};
}