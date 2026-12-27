using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedDeclarationNode Visit(FieldNode node) => new ResolvedFieldNode(node);
	
	public IResolvedDeclarationNode Visit(FileNode node)
	{
		var file = (FileSymbol)_symbolTable.DeclarationSymbols[node];
		_importedFunctions.Clear();
		_resolutionContexts.Push(CreateFileContext(file));
		
		var resolvedDeclarations = new List<IResolvedDeclarationNode>(node.Declarations.Length);
		ResolveTemplateHeaders(node.WrittenDeclarations);
		foreach (var declaration in GetChecked(node, node.Declarations))
			resolvedDeclarations.AddRange(InTemplate(declaration, written => [VisitNode(written)]));
		
		RecordPanicTarget(file, node);
		resolvedDeclarations.AddRange(_lambdas.Where(lambda => lambda.FunctionInfo.File == file));
		_lambdas.RemoveAll(lambda => lambda.FunctionInfo.File == file);
		_resolutionContexts.Pop();
		_extSignatureTypes.Report(Diagnostics);
		ReportTooLargeTypes();
		
		var result = new ResolvedFileNode(file, resolvedDeclarations, _importedFunctions.Values, node);
		_importedFunctions.Clear();
		return result;
	}
	
	private ResolutionContext CreateFileContext(FileSymbol file) => new()
	{
		File = file,
		Imports = _signatures.GetImports(file),
		Modules = _signatures.Modules,
		TypePool = _typePool,
		Diagnostics = Diagnostics,
		ExtSignatureTypes = _extSignatureTypes,
		Containment = Containment,
		EvaluateConstant = EvaluateConstant,
		FindValueParameterUse = FindValueParameterUse,
		MarkUsed = MarkUsed,
		MarkTestNameUsed = definition => Note(new TestNameUse(definition)),
		ResolveListedInstance = ResolveListedInstance,
		ResolveIndexedType = ResolveIndexedType,
		FindIndexedItem = FindItemVariable,
		KeepType = KeepType,
		NoteSizeCheck = check => Note(check),
		TrackInstance = TrackTypeInstance,
		RecordName = _recordName is null ? null : Record,
		Probe = Probe
	};
	
	private void ReportTooLargeTypes()
	{
		foreach (var (type, location, owner, errorOwner) in _typePool.SizeChecks)
		{
			if (owner is not null && TypePool.ContainsTypeParameters(type))
			{
				if (!_typePool.GenericSizeChecks.TryGetValue(owner, out var checks))
					_typePool.GenericSizeChecks[owner] = checks = [];
				
				checks.Add((type, location));
			}
			else if (_typePool.IsTooLarge(type, _pointerBitSize))
			{
				using var frame = Own(errorOwner);
				Diagnostics.Error(location, $"'{type.Name}' is too large");
			}
		}
		
		_typePool.SizeChecks.Clear();
	}
	
	public IResolvedDeclarationNode Visit(GlobalNode node)
	{
		var global = (GlobalSymbol)_symbolTable.DeclarationSymbols[node];
		var info = _typePool.GetGlobal(global);
		if (!global.IsImport && _typePool.ExceedsStaticStorage(info.Type, _pointerBitSize))
			Diagnostics.Error(node.Identifier.SourceLocation, $"Module variable '{global.Name}' is too large");
		
		return new ResolvedGlobalNode(info, node);
	}
	
	public IResolvedDeclarationNode Visit(ParameterNode node) => throw new InvalidOperationException();
	
	public IResolvedDeclarationNode Visit(TemplateNode node) => throw new InvalidOperationException();
	
	public IResolvedDeclarationNode Visit(LambdaDeclarationNode node) => throw new InvalidOperationException();
	
	public IResolvedDeclarationNode Visit(NativeConstructorNode node) => throw new InvalidOperationException();
	
	public IResolvedDeclarationNode Visit(NativeFStrPartNode node) => throw new InvalidOperationException();
	
	public IResolvedDeclarationNode Visit(GeneratedNode node) => throw new InvalidOperationException();
	
	public IResolvedDeclarationNode Visit(ConstructorConstraintNode node) => throw new InvalidOperationException();
	
	public IResolvedDeclarationNode Visit(PropertyNode node) => throw new InvalidOperationException();
	
	private List<IResolvedDeclarationNode> InTemplate(IDeclarationNode member,
		Func<IDeclarationNode, IEnumerable<IResolvedDeclarationNode>> visit)
	{
		if (!Templates.Choices.ContainsKey(member))
			return [..visit(member)];
		
		return InCopy(WithTemplate(CurrentResolutionContext, member), () => visit(member).ToList());
	}
	
	private List<IResolvedDeclarationNode> VisitMembers(IDeclarationNode owner, ResolutionContext context,
		ImmutableArray<IDeclarationNode> templates, IEnumerable<IDeclarationNode> members,
		Func<IDeclarationNode, IEnumerable<IResolvedDeclarationNode>> visit)
	{
		_resolutionContexts.Push(context);
		ResolveTemplateHeaders(templates);
		var resolved = GetChecked(owner, members).SelectMany(member => InTemplate(member, visit)).ToList();
		_resolutionContexts.Pop();
		return resolved;
	}
	
	private IEnumerable<IResolvedDeclarationNode> VisitMember(IDeclarationNode member) => member switch
	{
		PropertyNode property => property.Accessors.Select(accessor => VisitNode(accessor)),
		FunctionNode function => VisitFunctionMember(function),
		_ => [VisitNode(member)]
	};
	
	public IResolvedDeclarationNode Visit(RecordNode node)
	{
		var record = (RecordSymbol)_symbolTable.DeclarationSymbols[node];
		var members = VisitMembers(node, CurrentResolutionContext with { ContainingType = record },
			node.WrittenMembers, node.Members.Concat(node.Forms.Where(static form => form is not FieldNode)),
			VisitMember);
		
		return new ResolvedRecordNode(record, members, node);
	}
	
	public IResolvedDeclarationNode Visit(EnumNode node)
	{
		var enumType = (EnumSymbol)_symbolTable.DeclarationSymbols[node];
		var members = VisitMembers(node, CurrentResolutionContext with { ContainingType = enumType },
			node.WrittenMembers, node.Members, VisitMember);
		
		return new ResolvedEnumNode(enumType, members, node);
	}
	
	public IResolvedDeclarationNode Visit(TraitNode node)
	{
		var trait = (TraitSymbol)_symbolTable.DeclarationSymbols[node];
		RegisterDynMembers(trait);
		var members = VisitMembers(node,
			CurrentResolutionContext with { ContainingType = trait.Self, Trait = trait },
			[..node.WrittenMembers, ..node.RequirementTemplates], node.Members.Concat(node.Forms), VisitTraitMember);
		
		return new ResolvedTraitNode(trait, members, node);
	}
	
	public IResolvedDeclarationNode Visit(ImplNode node)
	{
		var impl = (ImplSymbol)_symbolTable.DeclarationSymbols[node];
		var target = _signatures.GetImplTarget(impl);
		var members = VisitMembers(node, WithImplBlock(CurrentResolutionContext, impl, target), node.WrittenMembers,
			node.Members.Concat(node.Forms), VisitImplMember);
		
		return new ResolvedImplNode(impl, target, members, node);
	}
	
	private ResolutionContext WithImplBlock(ResolutionContext context, ImplSymbol impl, TypeSymbol target)
	{
		var siblings = GetActiveMemberBlocks(target)
			.Where(block => block != impl && block.TypeParameters.IsEmpty)
			.ToList();
		
		var functions = siblings.SelectMany(block => block.Functions
			.Where(method => IsVisibleExtensionMember(block, method.Function.Visibility))).ToList();
		
		var properties = siblings.SelectMany(block => block.Properties
			.Where(property => IsVisibleExtensionMember(block, property.Visibility))).ToList();
		
		var constants = siblings.SelectMany(block => block.Constants
			.Where(constant => IsVisibleExtensionMember(block, constant.Visibility))).ToList();
		
		return context with
		{
			ContainingType = target,
			ImplBlock = impl,
			ResolveSiblingMember = name => ResolutionContext.ResolveStatic(functions, properties, name) ??
			                               constants.FirstOrDefault(constant => constant.Name == name)
		};
	}
	
	private IEnumerable<IResolvedDeclarationNode> VisitTraitMember(IDeclarationNode member) => member switch
	{
		PropertyNode property => property.Accessors.Where(static a => a.Body is not null).Select(a => VisitNode(a)),
		FunctionNode { Body: not null } function => VisitFunctionMember(function),
		_ => []
	};
	
	private IEnumerable<IResolvedDeclarationNode> VisitImplMember(IDeclarationNode member) => member switch
	{
		PropertyNode property => property.Accessors.Select(accessor => VisitNode(accessor)),
		FunctionNode function => VisitFunctionMember(function),
		ConstructorNode constructor when CurrentResolutionContext is
		{
			ImplBlock: { Node.Traits.IsEmpty: true, IsExtension: false, FreeParameters.IsEmpty: true },
			ContainingType: RecordSymbol
		} => [VisitNode(constructor)],
		_ => []
	};
}