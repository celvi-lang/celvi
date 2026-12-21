using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<VarExpressionNode, ParameterSymbol> _splicedArguments =
		new(ReferenceEqualityComparer.Instance);
	
	private readonly Dictionary<SpliceGroup, MetadataListType> _splicedLists = new(ReferenceEqualityComparer.Instance);
	
	private readonly HashSet<IExpressionNode> _forwardedCalls = new(ReferenceEqualityComparer.Instance);
	
	private readonly Dictionary<VarExpressionNode, IResolvedExpressionNode> _packValues =
		new(ReferenceEqualityComparer.Instance);
	
	private MetadataLoop? FindItemMember(IExpressionNode variable, Token member, NativeMemberIntrinsic intrinsic) =>
		IsItemMember(variable, member, intrinsic) &&
		FindItemVariable(variable, false) is { Type: LoopItemType info } && HasIntrinsic(info, member, intrinsic)
			? info.Loop
			: null;
	
	private MetadataLoop? FindCalledItem(CallExpressionNode call) => call.Target switch
	{
		AccessExpressionNode access =>
			FindItemMember(access.Target, access.Member, NativeMemberIntrinsic.FunctionValue),
		CallExpressionNode { Target: AccessExpressionNode access } =>
			FindItemMember(access.Target, access.Member, NativeMemberIntrinsic.MethodOf),
		IndexerExpressionNode { Target: AccessExpressionNode access } =>
			FindItemMember(access.Target, access.Member, NativeMemberIntrinsic.FunctionValue),
		_ => null
	};
	
	private (Token Name, SpliceGroup Group, MetadataListType List)? FindPack(IExpressionNode argument) =>
		argument is SpreadExpressionNode { Value: VarExpressionNode variable } &&
		CurrentResolutionContext.Resolve(variable.Identifier.Text) is null &&
		FindSpliceGroup(variable.Identifier) is ({ IsPack: true } group, _) &&
		ResolveSpliceGroup(variable.Identifier) is ResolvedTypeOfExpressionNode { Type: MetadataListType list }
			? (variable.Identifier, group, list)
			: null;
	
	private IResolvedExpressionNode? ResolvePackCall(CallExpressionNode node)
	{
		if (node.Arguments.Select(FindPack).FirstOrDefault(static pack => pack is not null) is not var (name, group,
		    list))
			return null;
		
		var loop = list.FunctionLoop!;
		if (node.Arguments is [_] && FindCalledItem(node) == loop)
			return new ResolvedMetadataExpressionNode(MetadataKind.ForwardedCall,
				CurrentResolutionContext.Narrow(loop.ResultType), node)
			{
				Loop = loop,
				Subject = node.Target is CallExpressionNode { Arguments: [var receiver] }
					? VisitNode(receiver, null)
					: null
			};
		
		if (FindPackShape(loop) is { } shape)
			return Visit(ExpandPack(node, group, loop, shape));
		
		if (CurrentResolutionContext.KnownFits is { IsDefault: false } fits &&
		    fits.Any(fit => fit.Pack == group && IsSameCallee(fit.Callee, node.Target)))
			return new ResolvedMetadataExpressionNode(MetadataKind.ForwardedCall,
				new TypeParameterSymbol(node.SourceLocation.GetText().ToString(), []) { IsImplicit = true }, node)
			{
				Loop = loop
			};
		
		return Error(node, $"Cannot pass '{name.Text}' to '{node.Target.SourceLocation.GetText()}' outside a test " +
		                   $"of '{name.Text}.fit({node.Target.SourceLocation.GetText()})'", CurrentTargetType);
	}
	
	private FunctionType? FindPackShape(MetadataLoop loop) =>
		_narrowings.GetValueOrDefault(loop) is { } narrowed && _typePool.GetFunctionBounds(narrowed) is [var shape]
			? shape
			: null;
	
	private static int GetPackOffset(MetadataLoop loop) => loop.Kind == MetadataListKind.Methods ? 1 : 0;
	
	private CallExpressionNode ExpandPack(CallExpressionNode node, SpliceGroup group, MetadataLoop loop,
		FunctionType shape)
	{
		var offset = GetPackOffset(loop);
		var arguments = new List<IExpressionNode>();
		foreach (var argument in node.Arguments)
		{
			if (FindPack(argument) is not var (name, found, _) || found != group)
			{
				arguments.Add(argument);
				continue;
			}
			
			for (var k = offset; k < shape.ParameterTypes.Length; k++)
			{
				var value = new VarExpressionNode(name with { SourceLocation = argument.SourceLocation });
				_packValues[value] = new ResolvedMetadataExpressionNode(MetadataKind.PackValue,
					shape.ParameterTypes[k], value) { Loop = loop };
				
				arguments.Add(value);
			}
		}
		
		return new(node.Target, arguments, node.SourceLocation)
		{
			OpenParen = node.OpenParen,
			CloseParen = node.CloseParen
		};
	}
	
	private bool IsSameCallee(IExpressionNode first, IExpressionNode second) =>
		FindCallees(first) is { Count: > 0 } firsts && FindCallees(second) is { } seconds && firsts.SetEquals(seconds);
	
	private HashSet<FunctionSymbol>? FindCallees(IExpressionNode callee)
	{
		var context = CurrentResolutionContext;
		IEnumerable<FunctionSymbol>? functions = callee switch
		{
			VarExpressionNode variable => GetFunctions(context.Resolve(variable.Identifier.Text)),
			AccessExpressionNode access when context.ResolveModule(access.Target) is { } module =>
				GetFunctions(context.ResolveMember(module, access.Member.Text)),
			AccessExpressionNode access when context.TryResolveExpressionAsType(access.Target) is
				{ } type and not InvalidType => FindStatics(type, access.Member.Text)
				.Select(static method => method.Function),
			_ => null
		};
		
		return functions is null ? null : new(functions, ReferenceEqualityComparer.Instance);
	}
	
	private IResolvedExpressionNode? ResolveFit(CallExpressionNode node)
	{
		if (node.Target is not AccessExpressionNode { Target: VarExpressionNode variable } access ||
		    CurrentResolutionContext.Resolve(variable.Identifier.Text) is not null ||
		    FindSpliceGroup(variable.Identifier) is not var (group, _) ||
		    ResolveSpliceGroup(variable.Identifier) is not ResolvedTypeOfExpressionNode
		    {
			    Type: MetadataListType list
		    } ||
		    _typePool.ResolveMember(list, access.Member.Text) is not PropertySymbol
		    {
			    Getter: NativeAccessor { Intrinsic: NativeMemberIntrinsic.ListFit }
		    })
			return null;
		
		if (node.Arguments is not [var callee and (VarExpressionNode or AccessExpressionNode)])
			return Error(node, $"'{access.Member.Text}' takes one function", NativeSymbols.Bool);
		
		if (group.IsPack)
			return new ResolvedMetadataExpressionNode(MetadataKind.PackFits, NativeSymbols.Bool, node)
			{
				Loop = list.FunctionLoop
			};
		
		var call = new CallExpressionNode(callee, [new SpreadExpressionNode(variable, node.SourceLocation)],
			node.SourceLocation)
		{
			OpenParen = node.OpenParen,
			CloseParen = node.CloseParen
		};
		
		var captured = new List<Diagnostic>();
		var previous = Diagnostics.Redirect(captured);
		Visit(call);
		Diagnostics.Redirect(previous);
		return new ResolvedLiteralExpressionNode(NativeSymbols.Bool,
			captured.All(static diagnostic => diagnostic.Severity != DiagnosticSeverity.Error), node);
	}
	
	private (SpliceGroup, IExpressionNode)? FindFit(IResolvedExpressionNode test) => test is
		ResolvedMetadataExpressionNode
		{
			Kind: MetadataKind.PackFits,
			Syntax: CallExpressionNode
			{
				Target: AccessExpressionNode { Target: VarExpressionNode variable }, Arguments: [var callee]
			}
		} && FindSpliceGroup(variable.Identifier) is var (group, _)
		? (group, callee)
		: null;
	
	private string? FindUnknownResult(IExpressionNode node)
	{
		if (node is not CallExpressionNode call || _forwardedCalls.Contains(call) ||
		    FindCalledItem(call) is not { } loop ||
		    CurrentResolutionContext.Template?.Binding?.Items.ContainsKey(loop) != true && !_formLoops.Contains(loop) ||
		    CurrentResolutionContext.KnowsResult(loop))
			return null;
		
		return $"Cannot use the result of '{call.Target.SourceLocation.GetText()}' outside a test of " +
		       $"'{loop.VariableName}.hasResult'";
	}
	
	private void MarkForwarded(FunctionSymbol function, IExpressionNode returned)
	{
		if (returned is CallExpressionNode call && function.Syntax is FunctionNode
		    {
			    ReturnType: QualifiedTypeNode { Parts: [var variable, var member] }
		    } && FindCalledItem(call) is { } loop &&
		    FindItemMember(new VarExpressionNode(variable), member, NativeMemberIntrinsic.FunctionResult) == loop)
			_forwardedCalls.Add(call);
	}
	
	private (SpliceGroup Group, ImmutableArray<ParameterSymbol> Parameters)? FindSpliceGroup(Token name)
	{
		if (CurrentResolutionContext.ContainingFunction?.Symbol is not { Syntax: FunctionNode node } function ||
		    node.SpliceGroups.FirstOrDefault(group => group.Name?.Text == name.Text) is not { } found)
			return null;
		
		var offset = function.Parameters.Length - node.Parameters.Length;
		return (found,
			[..found.Parameters.Select(parameter => function.Parameters[offset + node.Parameters.IndexOf(parameter)])]);
	}
	
	private IResolvedExpressionNode? ResolveSpliceGroup(Token name)
	{
		if (FindSpliceGroup(name) is not var (group, parameters))
			return null;
		
		if (!_splicedLists.TryGetValue(group, out var list))
		{
			if (VisitNode(group.Source, null) is not ResolvedTypeOfExpressionNode { Type: MetadataListType source })
				return new ResolvedInvalidExpressionNode(new VarExpressionNode(name), CurrentTargetType);
			
			_splicedLists[group] = list = _typePool.GetSplicedListType(source, parameters, group.IsPack);
		}
		
		return new ResolvedTypeOfExpressionNode(list.Described, list, new VarExpressionNode(name));
	}
	
	private CallExpressionNode? ExpandSplicedArguments(CallExpressionNode node)
	{
		if (!node.Arguments.Any(argument => argument is SpreadExpressionNode { Value: VarExpressionNode variable } &&
		                                    CurrentResolutionContext.Resolve(variable.Identifier.Text) is null &&
		                                    FindSpliceGroup(variable.Identifier) is not null))
			return null;
		
		var arguments = new List<IExpressionNode>();
		foreach (var argument in node.Arguments)
		{
			if (argument is not SpreadExpressionNode { Value: VarExpressionNode variable } spread ||
			    CurrentResolutionContext.Resolve(variable.Identifier.Text) is not null ||
			    FindSpliceGroup(variable.Identifier) is not var (_, parameters))
			{
				arguments.Add(argument);
				continue;
			}
			
			foreach (var parameter in parameters)
			{
				var expanded = new VarExpressionNode(new(TokenType.Identifier, spread.SourceLocation, parameter.Name));
				_splicedArguments[expanded] = parameter;
				arguments.Add(expanded);
			}
		}
		
		return new(node.Target, arguments, node.SourceLocation)
		{
			OpenParen = node.OpenParen,
			CloseParen = node.CloseParen
		};
	}
}