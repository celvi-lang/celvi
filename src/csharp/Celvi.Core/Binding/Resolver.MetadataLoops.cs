using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<TypeParameterSymbol, MetadataLoop> _fieldTypeLoops = [];
	private readonly Dictionary<MetadataLoop, TypeParameterSymbol> _narrowings = [];
	private readonly HashSet<MetadataLoop> _writableLoops = [];
	private readonly HashSet<MetadataLoop> _readOnlyMethodLoops = [];
	private readonly HashSet<MetadataLoop> _valueArgumentLoops = [];
	private readonly Dictionary<TypeParameterSymbol, MetadataLoop> _instantiationLoops = [];
	private readonly Dictionary<TypeParameterSymbol, TypeParameterSymbol> _instantiationNarrowings = [];
	
	private ForHeader? ResolveFieldLoop(ForStatementNode node, IResolvedExpressionNode source)
	{
		if (source is not ResolvedTypeOfExpressionNode { Type: MetadataListType list })
			return null;
		
		if (node.BindingMode is { } mode)
			return RejectIteration(node, $"Cannot use '{mode.Text}' in loops over {DescribeList(list.Kind)}",
				mode.SourceLocation);
		
		if (list is { Kind: MetadataListKind.Fields, Described: RecordSymbol { IsUnion: true } })
			Diagnostics.Error(node.Source.SourceLocation, "Cannot list the fields of unions");
		
		var loop = new MetadataLoop(list, node.Binding.Text)
		{
			Owner = CurrentResolutionContext.ContainingFunction?.Symbol,
			View = ViewFields(list.Described)
		};
		
		if (loop.Kind != MetadataListKind.Cases)
			_fieldTypeLoops[loop.ItemType] = loop;
		
		var variable = new LocalVariableSymbol(node.Binding, _typePool.CreateLoopVariableType(loop), false)
		{
			IsLoopBinding = true
		};
		
		var bindsType = loop.BindsType;
		if (bindsType)
			Record(node.Binding, loop.ItemType);
		
		return new(bindsType ? null : variable, (body, label, index) =>
			new ResolvedMetadataLoopStatementNode(loop, variable, body, label, node) { Index = index })
		{
			Loop = loop,
			ScopedType = bindsType ? loop.ItemType : null
		};
	}
	
	private (MetadataLoop Loop, IExpressionNode? Argument)? MatchMetadataOf(IExpressionNode node,
		NativeMemberIntrinsic intrinsic)
	{
		if (node is not CallExpressionNode { Target: AccessExpressionNode { Target: var variable } access } of ||
		    !IsItemMember(variable, access.Member, intrinsic) ||
		    FindItemVariable(variable) is not { Type: LoopItemType info } local)
			return null;
		
		if (IsInLambda(info.Loop, variable, local.Name))
			return (info.Loop, null);
		
		if (of.Arguments is [var argument])
			return (info.Loop, argument);
		
		Diagnostics.Error(access.Member.SourceLocation, $"'{access.Member.Text}' takes one value");
		return (info.Loop, null);
	}
	
	private bool IsInLambda(MetadataLoop loop, ISyntaxNode node, string name)
	{
		var function = CurrentResolutionContext.ContainingFunction?.Symbol;
		if (function == loop.Owner || _templateNames.ContainsKey(loop) &&
		    (!_formLoops.Contains(loop) || function?.ContainingFunction is null))
			return false;
		
		Diagnostics.Error(node.SourceLocation, $"Cannot use '{name}' in lambdas");
		return true;
	}
	
	private bool DependsOnField(TypeSymbol type) =>
		TypePool.IsMetadataType(type) || _fieldTypeLoops.Keys.Any(parameter => Mentions(type, parameter));
	
	private void RecordLoopVariable(IExpressionNode syntax, IResolvedExpressionNode value)
	{
		if (syntax is VarExpressionNode variable && value is ResolvedVarExpressionNode
		    {
			    Symbol: LocalVariableSymbol local
		    })
			Record(variable.Identifier, local);
	}
}