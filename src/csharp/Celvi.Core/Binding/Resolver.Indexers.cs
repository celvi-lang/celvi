using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(IndexerExpressionNode node)
	{
		if (node == placeTarget || node == storeTarget ||
		    FindOpenLocal(node.Target) is not { Value: { } array } || !TypePool.ContainsInvalid(array.Type) ||
		    FindOpenLocal(node) is not { } element)
			return ResolveInstantiation(node) ?? ResolveExplicitFunctionValue(node) ?? RejectTypeValue(node) ??
				ResolveIndexing(node, VisitIndexed(node));
		
		VisitNode(node.Arguments[0], NativeSymbols.UIntSize);
		return Substitute(element);
	}
	
	private IResolvedExpressionNode VisitIndexed(IndexerExpressionNode node)
	{
		if (node != placeTarget)
			return VisitNode(node.Target);
		
		placeTarget = node.Target;
		var target = VisitNode(node.Target);
		placeTarget = node;
		return target;
	}
	
	private IResolvedExpressionNode? RejectTypeValue(IndexerExpressionNode node) =>
		node.Target is VarExpressionNode or AccessExpressionNode &&
		CurrentResolutionContext.TryResolveExpressionAsType(node) is { } type
			? type is InvalidType
				? new ResolvedInvalidExpressionNode(node, CurrentTargetType)
				: Error(node, "Cannot use types as values")
			: null;
	
	private IResolvedExpressionNode ResolveIndexing(IndexerExpressionNode node, IResolvedExpressionNode target)
	{
		if (target is ResolvedTypeOfExpressionNode { Type: MetadataListType list })
			return ResolveIndexedItem(node, target, list);
		
		target = AsPlace(target);
		if (!IsInvalid(target) && target.Type is UntypedType)
			target = MaterializeAsDefault(target);
		
		if (IsInvalid(target))
			return RejectIndexing(node, target, new ResolvedInvalidExpressionNode(node, CurrentTargetType));
		
		if (target.Type is PointerType { BaseType: var pointee } && HasIndexer(pointee))
			target = ResolveDereference(TokenType.OpStar, target, node);
		
		return target.Type switch
		{
			ArrayType { ElementType: var elementType } => ResolveBuiltInIndexing(node, target, elementType),
			StringType => ResolveBuiltInIndexing(node, target, NativeSymbols.UInt8),
			PointerType { BaseType: var baseType } pointer when baseType != NativeSymbols.Void &&
			                                                    baseType is not DynType =>
				ResolvePointerIndexing(node, target, pointer),
			var type when FindIndexers(type) is { Count: > 0 } declared =>
				ResolveDeclaredIndexing(node, target, declared),
			_ => RejectIndexing(node, target,
				Error(node, $"Cannot index into type '{target.Type.Name}'", target.Syntax))
		};
	}
	
	// Strings don't count, so a pointer to several strings can be indexed
	private bool HasIndexer(TypeSymbol type) => type is ArrayType || FindIndexers(type).Count > 0;
	
	private List<MethodSymbol> FindIndexers(TypeSymbol type) =>
		[..GetOperators(type, TokenType.OpOpenBracket).Where(static method => method.HasReceiver)];
	
	private ResolvedInvalidExpressionNode RejectIndexing(IndexerExpressionNode node, IResolvedExpressionNode target,
		ResolvedInvalidExpressionNode error)
	{
		var parts = new List<IResolvedExpressionNode> { target };
		foreach (var argument in node.Arguments)
		{
			if (argument is not TypeExpressionNode && CurrentResolutionContext.FindNamed(argument) is not TypeSymbol)
				parts.Add(VisitNode(argument));
		}
		
		return error.With([..parts]);
	}
	
	private IResolvedExpressionNode ResolveBuiltInIndexing(IndexerExpressionNode node, IResolvedExpressionNode target,
		TypeSymbol elementType)
	{
		if (node.Arguments.Length != 1)
			return RejectIndexing(node, target, Error(node, DescribeIndexCount(target.Type, 1), elementType));
		
		var index = VisitNode(node.Arguments[0], NativeSymbols.UIntSize);
		var place = new ResolvedIndexerExpressionNode(elementType, target, index, node);
		if (FindElement(target) is not { } element)
			return place;
		
		if (target is ResolvedArrayExpressionNode)
			return Substitute(element);
		
		survey!.Bind(place, element);
		return place;
	}
	
	private IResolvedExpressionNode ResolvePointerIndexing(IndexerExpressionNode node, IResolvedExpressionNode target,
		PointerType pointer)
	{
		if (node.Arguments.Length != 1)
			return RejectIndexing(node, target, Error(node, DescribeIndexCount(pointer, 1), pointer.BaseType));
		
		var index = VisitNode(node.Arguments[0], null);
		var offsetType = index.Type is IntegerType { IsSigned: false } ? NativeSymbols.UIntSize : NativeSymbols.IntSize;
		index = CoerceToType(index, offsetType);
		if (IsInvalid(index))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var offset = new PointerOffsetImpl(TokenType.OpPlus, pointer, offsetType);
		var address = new ResolvedBinaryOpExpressionNode(target, index, offset, node);
		return ReadPointee(target,
			new ResolvedUnaryOpExpressionNode(address, new NativeImpl(TokenType.OpStar, pointer.BaseType), node));
	}
	
	private IResolvedExpressionNode ResolveDeclaredIndexing(IndexerExpressionNode node, IResolvedExpressionNode target,
		List<MethodSymbol> declared)
	{
		var type = target.Type;
		if ((FindIndexer(type, ParameterMode.Value) ?? FindIndexer(type, ParameterMode.Mut)) is not { } indexer)
			return RejectIndexing(node, target, Error(node,
				ReportHiddenMember(node.SourceLocation, "[]", declared)));
		
		if (IsAmbiguousOperator(type, indexer))
			return RejectIndexing(node, target, Error(node, DescribeAmbiguousOperator("[]", type)));
		
		var info = GetFunctionInfo(indexer, type);
		var parameterTypes = info.Signature.ParameterTypes;
		if (node.Arguments.Length != parameterTypes.Length - 1)
			return RejectIndexing(node, target, IsUnfinished(indexer.Function)
				? new(node, CurrentTargetType)
				: Error(node, DescribeIndexCount(type, parameterTypes.Length - 1)));
		
		if (!GetOpenTypeParameters(info).IsEmpty)
		{
			var tried = Ask(() => node.Arguments.Select(argument => VisitNode(argument, null)).ToArray());
			if (AnyInvalid(tried.Value))
			{
				Use(tried);
				return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
			}
			
			var failures = new List<Diagnostic>();
			if (Specialize(new FunctionCallable(info, true), "[]", tried.Value, null,
				    node.SourceLocation, failures) is not FunctionCallable specialized)
			{
				Diagnostics.AddRange(failures);
				return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
			}
			
			info = specialized.Info;
			parameterTypes = info.Signature.ParameterTypes;
		}
		
		var indices = node.Arguments.Select((argument, i) => VisitNode(argument, parameterTypes[i + 1])).ToList();
		if (AnyInvalid([..indices]))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		TrackFunctionUse(info, node);
		return AsPlace(new ResolvedFunctionCallExpressionNode(info,
				[CreateReceiver(target, info, PlaceOperator.Indexer), ..indices], node)
			{ PlaceOperator = PlaceOperator.Indexer });
	}
	
	private static string DescribeIndexCount(TypeSymbol type, int count) => count == 1
		? $"Indexing '{type.Name}' takes one argument"
		: $"Indexing '{type.Name}' takes {count} arguments";
}