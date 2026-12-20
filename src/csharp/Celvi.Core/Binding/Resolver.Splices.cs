using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<VarExpressionNode, ParameterSymbol> _splicedArguments =
		new(ReferenceEqualityComparer.Instance);
	
	private readonly Dictionary<SpliceGroup, MetadataListType> _splicedLists = new(ReferenceEqualityComparer.Instance);
	
	private readonly HashSet<IExpressionNode> _forwardedCalls = new(ReferenceEqualityComparer.Instance);
	
	private MetadataLoop? FindItemMember(VarExpressionNode variable, Token member, NativeMemberIntrinsic intrinsic) =>
		CurrentResolutionContext.ResolveNear(variable.Identifier.Text) is LocalVariableSymbol
		{
			Type: LoopItemType info
		} &&
		_typePool.ResolveMember(info, member.Text) is PropertySymbol
		{
			Getter: NativeAccessor { Intrinsic: var found }
		} &&
		found == intrinsic
			? info.Loop
			: null;
	
	private MetadataLoop? FindCalledItem(CallExpressionNode call) => call.Target switch
	{
		AccessExpressionNode { Target: VarExpressionNode variable } access =>
			FindItemMember(variable, access.Member, NativeMemberIntrinsic.FunctionValue),
		CallExpressionNode { Target: AccessExpressionNode { Target: VarExpressionNode variable } access } =>
			FindItemMember(variable, access.Member, NativeMemberIntrinsic.MethodOf),
		_ => null
	};
	
	private string? FindUnknownResult(IExpressionNode node)
	{
		if (node is not CallExpressionNode call || _forwardedCalls.Contains(call) ||
		    FindCalledItem(call) is not { } loop ||
		    CurrentResolutionContext.Template?.Binding?.Items.ContainsKey(loop) != true ||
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
			
			_splicedLists[group] = list = _typePool.GetSplicedListType(source, parameters);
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