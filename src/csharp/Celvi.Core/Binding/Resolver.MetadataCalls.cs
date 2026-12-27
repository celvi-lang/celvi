using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private IResolvedExpressionNode? ResolveMetadataReceiver(MetadataLoop loop, IExpressionNode argument,
		bool isWritable)
	{
		if (ResolveDescribed(loop.Described, argument) is not { } receiver)
			return null;
		
		if (!isWritable)
			return TakeImplicitAddress(receiver);
		
		if (IsWritablePlace(receiver))
			return new ResolvedMutArgumentExpressionNode(MakeWritable(receiver),
				_typePool.GetPointerType(receiver.Type),
				argument);
		
		Diagnostics.Error(argument.SourceLocation, $"Cannot change '{argument.SourceLocation.GetText().ToString()}'");
		return null;
	}
	
	private IResolvedExpressionNode? ResolveDescribed(TypeSymbol described, IExpressionNode syntax)
	{
		var value = AsPlace(VisitNode(syntax, null));
		return IsInvalid(value) ? null : AsDescribed(described, value, syntax);
	}
	
	private IResolvedExpressionNode? AsDescribed(TypeSymbol described, IResolvedExpressionNode value,
		IExpressionNode syntax)
	{
		if (value.Type is PointerType { BaseType: var pointee } && IsDescribedBy(pointee, described))
			return new ResolvedUnaryOpExpressionNode(value, new NativeImpl(TokenType.OpStar, pointee), syntax);
		
		if (IsDescribedBy(value.Type, described))
			return value;
		
		Diagnostics.Error(syntax.SourceLocation, $"Cannot convert type '{value.Type.Name}' to '{described.Name}'");
		return null;
	}
	
	private bool KnowsResult(MetadataLoop loop) => CurrentResolutionContext.KnowsResult(loop);
	
	private TypeSymbol? FindForwardedInstance(MetadataLoop loop, MetadataInstantiation instantiation) =>
		CurrentResolutionContext.Template?.Binding?.Items.GetValueOrDefault(loop) is { } item
			? _typePool.InstantiateForwarded(item, instantiation.Arguments)
			: null;
	
	private IEnumerable<TypeParameterSymbol> FindPatternParameters(TypeSymbol pattern) =>
		pattern is TypeParameterSymbol standIn && _instantiationLoops.GetValueOrDefault(standIn) is { } loop
			? loop.FindInstantiation(standIn)!.Arguments.SelectMany(TypePool.FindTypeParameters)
			: TypePool.FindTypeParameters(pattern);
	
	private bool IsListedShape(TypeSymbol bound) =>
		bound is TypeParameterSymbol standIn &&
		_instantiationLoops.GetValueOrDefault(standIn)?.Kind == MetadataListKind.GenericTypes;
	
	private TypeSymbol? ResolveListedInstance(ListedInstance listed)
	{
		var (context, variable, member, resolveArguments, location, isTrait) = listed;
		if (context.ResolveNear(variable.Text) is not LocalVariableSymbol { Type: LoopItemType info } local ||
		    info.Loop.Kind is not (MetadataListKind.Functions or MetadataListKind.Methods
			    or MetadataListKind.GenericTypes or MetadataListKind.GenericTraits) ||
		    _typePool.ResolveMember(info, member.Text) is not PropertySymbol
		    {
			    Getter: NativeAccessor { Intrinsic: NativeMemberIntrinsic.FieldType }
		    })
			return null;
		
		MarkUsed(local);
		Record(variable, local);
		if (ResolveInstantiationArguments(info.Loop, resolveArguments()) is not { } instantiation)
			return NativeSymbols.Invalid;
		
		if (_instantiationNarrowings.TryGetValue(instantiation.StandIn, out var narrowed))
			return narrowed;
		
		if (FindForwardedInstance(info.Loop, instantiation) is { } forwarded)
			return forwarded;
		
		if (isTrait && info.Loop.Kind is MetadataListKind.GenericTraits or MetadataListKind.GenericTypes)
			return instantiation.StandIn;
		
		Diagnostics.Error(location, $"Cannot use '{location.GetText()}' outside a test of it");
		return NativeSymbols.Invalid;
	}
	
	private MetadataInstantiation? ResolveInstantiationArguments(MetadataLoop loop, IndexerExpressionNode node) =>
		ResolveInstantiationArguments(loop, CurrentResolutionContext.ResolveGenericArgumentExpressions(node.Arguments));
	
	private MetadataInstantiation? ResolveInstantiationArguments(MetadataLoop loop,
		ImmutableArray<TypeSymbol> arguments)
	{
		if (arguments.Any(IsInvalid))
			return null;
		
		if (loop.Instantiations.FirstOrDefault(found => found.Arguments.SequenceEqual(arguments)) is { } existing)
			return existing;
		
		var standIn = new TypeParameterSymbol(
			$"{loop.VariableName}.type[{string.Join(", ", arguments.Select(static argument => argument.Name))}]",
			loop.Kind == MetadataListKind.GenericTraits ? [new Token(TokenType.KeywordTrait, SourceLocation.None)] : [])
		{
			IsImplicit = true
		};
		
		var instantiation = new MetadataInstantiation(standIn, arguments);
		loop.Instantiations.Add(instantiation);
		_instantiationLoops[standIn] = loop;
		return instantiation;
	}
	
	private IResolvedExpressionNode? ResolveInstantiation(IndexerExpressionNode node)
	{
		if (node.Target is not AccessExpressionNode { Target: var variable } access ||
		    !IsItemMember(variable, access.Member, NativeMemberIntrinsic.FieldType) &&
		    !IsItemMember(variable, access.Member, NativeMemberIntrinsic.FunctionValue) ||
		    FindItemVariable(variable) is not
		    {
			    Type: LoopItemType
			    {
				    Loop.Kind: MetadataListKind.Functions or MetadataListKind.Methods or MetadataListKind.GenericTypes
				    or MetadataListKind.GenericTraits
			    } info
		    } local ||
		    _typePool.ResolveMember(info, access.Member.Text) is not PropertySymbol
		    {
			    Getter: NativeAccessor { Intrinsic: var intrinsic }
		    } || intrinsic is not (NativeMemberIntrinsic.FieldType or NativeMemberIntrinsic.FunctionValue))
			return null;
		
		if (IsInLambda(info.Loop, variable, local.Name) ||
		    ResolveInstantiationArguments(info.Loop, node) is not { } instantiation)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var standIn = instantiation.StandIn;
		if (intrinsic == NativeMemberIntrinsic.FieldType)
			return new ResolvedTypeOfExpressionNode(standIn, _typePool.GetTypeInfoType(standIn), node);
		
		MarkItemsUsed(info.Loop);
		var type = FindForwardedInstance(info.Loop, instantiation) ??
		           _instantiationNarrowings.GetValueOrDefault(standIn, standIn);
		
		return new ResolvedMetadataExpressionNode(MetadataKind.FunctionValue, type, node)
		{
			Loop = info.Loop,
			Described = standIn
		};
	}
	
	private IResolvedExpressionNode? TryVisitMethodCall(CallExpressionNode node)
	{
		var bound = node.Target is IndexerExpressionNode { Target: var inner } ? inner : node.Target;
		if (MatchMetadataOf(bound, NativeMemberIntrinsic.MethodOf) is not var (loop, argument))
			return null;
		
		var instantiation = node.Target is IndexerExpressionNode indexer
			? ResolveInstantiationArguments(loop, indexer)
			: null;
		
		if (argument is null || node.Target is IndexerExpressionNode && instantiation is null ||
		    ResolveMetadataReceiver(loop, argument, !_readOnlyMethodLoops.Contains(loop)) is not { } receiver)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var method = new ResolvedMetadataExpressionNode(MetadataKind.BoundMethod,
			instantiation is { StandIn: var standIn }
				? _instantiationNarrowings.GetValueOrDefault(standIn, standIn)
				: GetItemValueType(loop), node.Target)
		{
			Loop = loop,
			Described = instantiation?.StandIn,
			Subject = receiver
		};
		
		return VisitIndirectCall(node, method);
	}
	
	private IResolvedExpressionNode? TryVisitPropertyRead(CallExpressionNode node)
	{
		if (MatchMetadataOf(node, NativeMemberIntrinsic.PropertyOf) is not var (loop, argument))
			return null;
		
		if (argument is null || ResolveMetadataReceiver(loop, argument, false) is not { } receiver)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var getter = new ResolvedMetadataExpressionNode(MetadataKind.BoundMethod,
			_typePool.GetFunctionType(false, [], GetItemValueType(loop)), node)
		{
			Loop = loop,
			Subject = receiver
		};
		
		return VisitIndirectCall(new CallExpressionNode(node.Target, [], node.SourceLocation)
		{
			OpenParen = node.OpenParen
		}, getter);
	}
	
	private IResolvedExpressionNode? TryVisitPropertyStore(BinaryOpExpressionNode node)
	{
		if (node.Op.Type != TokenType.OpEqual ||
		    MatchMetadataOf(node.Left, NativeMemberIntrinsic.PropertyOf) is not var (loop, argument))
			return null;
		
		if (!_writableLoops.Contains(loop))
			return Error(node, $"Cannot change '{node.Left.SourceLocation.GetText().ToString()}'", node.Left);
		
		if (argument is null || ResolveMetadataReceiver(loop, argument, true) is not { } receiver)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var setter = new ResolvedMetadataExpressionNode(MetadataKind.BoundSetter,
			_typePool.GetFunctionType(false, [GetItemValueType(loop)], NativeSymbols.Void),
			node.Left)
		{
			Loop = loop,
			Subject = receiver
		};
		
		return VisitIndirectCall(new CallExpressionNode(node.Left, [node.Right], node.SourceLocation)
		{
			OpenParen = node.Op
		}, setter);
	}
	
	private IResolvedExpressionNode? TryVisitFieldOf(CallExpressionNode node)
	{
		if (node.Target is not AccessExpressionNode { Target: var variable } access ||
		    !IsItemMember(variable, access.Member, NativeMemberIntrinsic.FieldOf) ||
		    FindItemVariable(variable) is not { Type: LoopItemType info } local)
			return null;
		
		if (IsInLambda(info.Loop, variable, local.Name))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (node.Arguments is not [var argument])
			return Error(node, $"'{access.Member.Text}' takes one value", access.Member.SourceLocation);
		
		if (ResolveDescribed(info.Loop.Described, argument) is not { } receiver)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (info.Loop.CaseLoop is { } caseLoop && !ReadsKnownCase(receiver, caseLoop))
			return Error(node,
				$"'{argument.SourceLocation.GetText().ToString()}' might not be '{caseLoop.VariableName}'", argument);
		
		return new ResolvedAccessExpressionNode(receiver,
			_writableLoops.Contains(info.Loop) ? info.Loop.WritableMember : info.Loop.Member,
			GetItemValueType(info.Loop), node);
	}
}