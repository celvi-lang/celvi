using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(ModOfExpressionNode node)
	{
		var symbol = CurrentResolutionContext.Resolve(node.Path[0]);
		foreach (var part in node.Path.Skip(1))
		{
			symbol = (symbol as ModulePathSymbol)?.Children.GetValueOrDefault(part.Text);
			if (symbol is not null)
				Record(part, symbol);
		}
		
		if (symbol is not ModulePathSymbol path)
			return Error(node, $"'{string.Join('.', node.Path.Select(static part => part.Text))}' is not a module");
		
		var module = _typePool.GetModuleType(path, CurrentResolutionContext.Modules!);
		return new ResolvedTypeOfExpressionNode(module, _typePool.GetModuleInfoType(module), node);
	}
	
	public IResolvedExpressionNode Visit(TypeOfExpressionNode node)
	{
		var context = CurrentResolutionContext;
		var described = FindTemplateType(node.Target) ?? (context.NamesTrait(node.Target)
			? context.ResolveTraitReference(node.Target) ?? NativeSymbols.Invalid
			: (context with { UntestedArguments = default }).ResolveType(node.Target));
		
		if (described is TypeParameterSymbol parameter && _fieldTypeLoops.TryGetValue(parameter, out var loop) &&
		    loop.BindsType)
			return new ResolvedTypeOfExpressionNode(loop.ItemType, _typePool.CreateLoopVariableType(loop), node);
		
		return IsInvalid(described)
			? new ResolvedInvalidExpressionNode(node, CurrentTargetType)
			: new ResolvedTypeOfExpressionNode(described, _typePool.GetTypeInfoType(described), node);
	}
	
	private TypeParameterSymbol? FindTemplateType(ITypeNode target)
	{
		if (target is not IdentifierTypeNode { Token: var name } ||
		    CurrentResolutionContext.Template?.Resolve(name.Text) is not TypeParameterSymbol templated)
			return null;
		
		Record(name, templated);
		return templated;
	}
	
	private IResolvedExpressionNode ResolveMetadataMember(AccessExpressionNode node, IResolvedExpressionNode target)
	{
		var name = node.Member.Text;
		if (_typePool.ResolveMember(target.Type, name) is not PropertySymbol
		    {
			    Getter: NativeAccessor { Intrinsic: var intrinsic }
		    } property)
			return Error(node, DescribeMissingMember(target.Type, name), node.Member.SourceLocation);
		
		Record(node.Member, property);
		RecordLoopVariable(node.Target, target);
		
		if (target.Type is LoopItemType { Loop: var used } &&
		    IsInLambda(used, node.Target, node.Target.SourceLocation.GetText().ToString()))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		return (intrinsic, target.Type) switch
		{
			(NativeMemberIntrinsic.TypeName, TypeInfoType info) => DescribeTypeName(node, info.Described, false),
			(NativeMemberIntrinsic.TypeName, ModuleInfoType info) => DescribeTypeName(node, info.Described, false),
			(NativeMemberIntrinsic.ModulePath, ModuleInfoType info) => DescribeTypeName(node, info.Described, true),
			(NativeMemberIntrinsic.ModuleFunctions or NativeMemberIntrinsic.ModuleConstants
				or NativeMemberIntrinsic.ModuleVariables or NativeMemberIntrinsic.ModuleTypes
				or NativeMemberIntrinsic.ModuleTraits or NativeMemberIntrinsic.ModuleGenericTypes
				or NativeMemberIntrinsic.ModuleGenericTraits or NativeMemberIntrinsic.ModuleModules,
				ModuleInfoType info) =>
				new ResolvedTypeOfExpressionNode(info.Described, _typePool.GetTypeOfMember(property), node),
			(NativeMemberIntrinsic.VariableValue, LoopItemType info) => ResolveVariableValue(node, info.Loop),
			(NativeMemberIntrinsic.TypeFields or NativeMemberIntrinsic.TypeCases or NativeMemberIntrinsic.TypeArguments
				or NativeMemberIntrinsic.TypeFunctions or NativeMemberIntrinsic.TypeMethods
				or NativeMemberIntrinsic.TypeConstants or NativeMemberIntrinsic.TypeProperties, TypeInfoType info) =>
				new ResolvedTypeOfExpressionNode(info.Described, _typePool.GetTypeOfMember(property), node),
			(NativeMemberIntrinsic.ListLength, MetadataListType list) => CountItems(node, list),
			(NativeMemberIntrinsic.ItemName, LoopItemType info) =>
				DescribeItem(MetadataKind.ItemName, NativeSymbols.UntypedString, node, info.Loop),
			(NativeMemberIntrinsic.ItemVisibility, LoopItemType info) =>
				DescribeItem(MetadataKind.Visibility, NativeSymbols.VisibilityType, node, info.Loop),
			(NativeMemberIntrinsic.TypeVisibility, TypeInfoType info) =>
				new ResolvedMetadataExpressionNode(MetadataKind.Visibility, NativeSymbols.VisibilityType, node)
				{
					Described = info.Described
				},
			(NativeMemberIntrinsic.FieldType, LoopItemType
			{
				Loop.Kind: MetadataListKind.GenericTypes or MetadataListKind.GenericTraits
			}) => Error(node, $"'{node.SourceLocation.GetText()}' needs generic arguments"),
			(NativeMemberIntrinsic.FunctionResult, LoopItemType info) when !KnowsResult(info.Loop) =>
				Error(node,
					$"Cannot use '{node.SourceLocation.GetText()}' outside a test of '{info.Loop.VariableName}.hasResult'"),
			(NativeMemberIntrinsic.FunctionResult, LoopItemType info) =>
				new ResolvedTypeOfExpressionNode(info.Loop.ResultType, _typePool.GetTypeOfMember(property), node),
			(NativeMemberIntrinsic.FieldType, LoopItemType info) =>
				new ResolvedTypeOfExpressionNode(info.Loop.ItemType, _typePool.GetTypeOfMember(property), node),
			(NativeMemberIntrinsic.CaseValue, LoopItemType info) => ResolveCaseValue(node, info.Loop),
			(NativeMemberIntrinsic.CaseFields, LoopItemType info) =>
				new ResolvedTypeOfExpressionNode(info.Loop.Described, _typePool.GetPayloadListType(info.Loop), node),
			(NativeMemberIntrinsic.CaseHasDefault, LoopItemType info) =>
				DescribeItem(MetadataKind.CaseHasDefault, NativeSymbols.Bool, node, info.Loop),
			(NativeMemberIntrinsic.FieldIsWritable, LoopItemType info) =>
				DescribeItem(MetadataKind.FieldIsWritable, NativeSymbols.Bool, node, info.Loop),
			(NativeMemberIntrinsic.FunctionValue, LoopItemType info) =>
				UseItem(MetadataKind.FunctionValue, GetItemValueType(info.Loop), node, info.Loop),
			(NativeMemberIntrinsic.MethodIsMut, LoopItemType info) =>
				DescribeItem(MetadataKind.MethodIsMut, NativeSymbols.Bool, node, info.Loop),
			(NativeMemberIntrinsic.ArgumentIsValue or NativeMemberIntrinsic.ArgumentValue
				or NativeMemberIntrinsic.ArgumentType, TypeInfoType { Described: TypeParameterSymbol parameter }) when
				_fieldTypeLoops.TryGetValue(parameter, out var arguments) =>
				ResolveArgumentMember(node, intrinsic, arguments, property),
			(NativeMemberIntrinsic.ConstantValue, LoopItemType info) =>
				UseItem(MetadataKind.ConstantValue, GetItemValueType(info.Loop), node, info.Loop),
			(NativeMemberIntrinsic.FunctionHasResult, LoopItemType info) =>
				DescribeItem(MetadataKind.FunctionHasResult, NativeSymbols.Bool, node, info.Loop),
			(NativeMemberIntrinsic.FunctionIsGeneric, LoopItemType info) =>
				DescribeItem(MetadataKind.FunctionIsGeneric, NativeSymbols.Bool, node, info.Loop),
			(NativeMemberIntrinsic.FunctionTypeParameters, LoopItemType info) =>
				new ResolvedTypeOfExpressionNode(info.Loop.Described, _typePool.GetTypeParameterListType(info.Loop),
					node),
			(NativeMemberIntrinsic.FunctionParameters, LoopItemType info) =>
				new ResolvedTypeOfExpressionNode(info.Loop.Described, _typePool.GetParameterListType(info.Loop), node),
			(NativeMemberIntrinsic.MethodOf or NativeMemberIntrinsic.PropertyOf, LoopItemType) => Error(node,
				$"Cannot use '{node.SourceLocation.GetText().ToString()}' outside a call"),
			_ => Error(node, "Cannot use methods as values", node.Member.SourceLocation)
		};
	}
	
	private ResolvedUnaryOpExpressionNode ResolveVariableValue(AccessExpressionNode node, MetadataLoop loop)
	{
		var type = GetItemValueType(loop);
		var address = UseItem(MetadataKind.VariableAddress,
			_typePool.GetPointerType(type, !_writableLoops.Contains(loop)), node, loop);
		
		return new ResolvedUnaryOpExpressionNode(address, new NativeImpl(TokenType.OpStar, type), node);
	}
	
	private IResolvedExpressionNode ResolveArgumentMember(AccessExpressionNode node, NativeMemberIntrinsic intrinsic,
		MetadataLoop loop, PropertySymbol property)
	{
		if (intrinsic == NativeMemberIntrinsic.ArgumentIsValue)
			return DescribeItem(MetadataKind.ArgumentIsValue, NativeSymbols.Bool, node, loop);
		
		if (!_valueArgumentLoops.Contains(loop))
			return Error(node, $"Cannot use '{node.SourceLocation.GetText().ToString()}' outside a test of 'isValue'");
		
		return intrinsic == NativeMemberIntrinsic.ArgumentValue
			? DescribeItem(MetadataKind.ArgumentValue, NativeSymbols.UntypedInteger, node, loop)
			: new ResolvedTypeOfExpressionNode(loop.ValueType, _typePool.GetTypeOfMember(property), node);
	}
	
	private ResolvedMetadataExpressionNode UseItem(MetadataKind kind, TypeSymbol type, IExpressionNode node,
		MetadataLoop loop)
	{
		MarkItemsUsed(loop);
		return DescribeItem(kind, type, node, loop);
	}
	
	private void MarkItemsUsed(MetadataLoop loop)
	{
		foreach (var item in FindReadItems(loop, CurrentResolutionContext.Template?.Binding ?? new(_typePool)))
		{
			MarkUsed(item.Symbol);
			MarkUsed(item.Global?.Symbol);
		}
	}
	
	private List<MetadataItem> FindReadItems(MetadataLoop loop, TemplateBinding binding)
	{
		if (binding.Items.TryGetValue(loop, out var copied))
			return [copied];
		
		var described = _typePool.Substitute(loop.Described, binding.Substitution);
		return TypePool.DependsOnItem(loop) || TypePool.ContainsTypeParameters(described)
			? []
			: _typePool.FindItems(loop, described, binding.Items);
	}
	
	private static ResolvedMetadataExpressionNode DescribeItem(MetadataKind kind, TypeSymbol type, IExpressionNode node,
		MetadataLoop loop) => new(kind, type, node) { Loop = loop };
	
	private static IResolvedExpressionNode DescribeTypeName(IExpressionNode node, TypeSymbol described, bool isPath) =>
		TypePool.ContainsTypeParameters(described)
			? new ResolvedMetadataExpressionNode(isPath ? MetadataKind.ModulePath : MetadataKind.TypeName,
				NativeSymbols.UntypedString, node)
			{
				Described = described
			}
			: new ResolvedLiteralExpressionNode(NativeSymbols.UntypedString, TypePool.DescribeName(described, isPath),
				node);
	
	private IResolvedExpressionNode CountItems(IExpressionNode node, MetadataListType list)
	{
		if (list is { Kind: MetadataListKind.Fields, Described: RecordSymbol { IsUnion: true } })
			return Error(node, "Cannot list the fields of unions");
		
		if ((list.CaseLoop ?? list.FunctionLoop) is { } loop)
			return new ResolvedMetadataExpressionNode(MetadataKind.ListLength, NativeSymbols.UIntSize, node)
			{
				Loop = loop,
				ListKind = list.CaseLoop is null ? list.Kind : MetadataListKind.Payload,
				List = list
			};
		
		var view = ViewFields(list.Described);
		return TypePool.ContainsTypeParameters(list.Described)
			? new ResolvedMetadataExpressionNode(MetadataKind.ListLength, NativeSymbols.UIntSize, node)
			{
				Described = list.Described,
				ListKind = list.Kind,
				List = list,
				View = view
			}
			: new ResolvedLiteralExpressionNode(NativeSymbols.UIntSize,
				new BigInteger(_typePool.CountItems(list.Described, list.Kind, view)), node);
	}
	
	private FieldView ViewFields(TypeSymbol described)
	{
		var context = CurrentResolutionContext;
		var view = new FieldView(context.Modules, context.File, context.ContainingType,
			described is TypeParameterSymbol { IsSelf: true });
		
		if (expandingOwner is not { } owner)
			return view;
		
		return view with { Hides = found => Templates.Hides(found, owner), Owners = [owner] };
	}
	
	private static string DescribeList(MetadataListKind kind) => kind switch
	{
		MetadataListKind.Fields or MetadataListKind.Payload => "fields",
		MetadataListKind.Cases => "cases",
		MetadataListKind.Functions => "functions",
		MetadataListKind.Methods => "methods",
		MetadataListKind.Constants => "constants",
		MetadataListKind.Properties => "properties",
		MetadataListKind.Parameters => "parameters",
		MetadataListKind.Variables => "variables",
		MetadataListKind.Types => "types",
		MetadataListKind.Traits => "traits",
		MetadataListKind.GenericTypes => "generic types",
		MetadataListKind.GenericTraits => "generic traits",
		MetadataListKind.Modules => "modules",
		_ => "type arguments"
	};
}