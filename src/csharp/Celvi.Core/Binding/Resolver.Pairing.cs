using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private sealed record WrittenLocal(Token Name, object Declaration, ImmutableArray<TemplateNode> Chain);
	
	private readonly List<LocalMember> _localMembers = [];
	
	public void RegisterLocalMembers(IEnumerable<IDeclarationNode> declarations)
	{
		var found = Templates.Locals.ToLookup(static local => local.Name.SourceLocation);
		foreach (var owner in declarations.Where(static owner =>
			         owner is RecordNode or EnumNode && HasTemplates(owner)))
		{
			var definition = (NamedTypeSymbol)_symbolTable.DeclarationSymbols[owner];
			List<LocalMember> locals =
			[
				..GetWrittenTemplates(owner).SelectMany(static template => FindWrittenLocals(template, []))
					.Select(written =>
						CreateLocalMember(owner, definition, written, found[written.Name.SourceLocation]))
			];
			
			_localMembers.AddRange(locals);
			_typePool.SetLocalMembers(definition, locals);
		}
	}
	
	public void SettleLocalMembers()
	{
		foreach (var local in _localMembers)
		{
			_ = local.Declared.Value;
			foreach (var copy in local.Copies.Values)
				_ = copy.Value;
		}
	}
	
	private static IEnumerable<WrittenLocal> FindWrittenLocals(TemplateNode template,
		ImmutableArray<TemplateNode> outer)
	{
		var chain = outer.Add(template);
		var locals = template.LocalNames.ToDictionary(index => template.SourceTokens[index].SourceLocation,
			index => template.SourceTokens[index + 1]);
		
		foreach (var declaration in template.Members.Where(static member => member is not TemplateNode)
			         .Concat<object>(template.Cases))
		{
			if (GetDeclaredName(declaration) is { } name && locals.TryGetValue(name.SourceLocation, out var local))
				yield return new(local, declaration, chain);
		}
		
		var nested = template.Members.OfType<TemplateNode>().SelectMany(member => FindWrittenLocals(member, chain))
			.Concat(template.Else is { } otherwise ? FindWrittenLocals(otherwise, outer) : []);
		
		foreach (var local in nested)
			yield return local;
	}
	
	private LocalMember CreateLocalMember(IDeclarationNode owner, NamedTypeSymbol definition, WrittenLocal written,
		IEnumerable<(ImmutableArray<TemplateChoice> Choices, object Declaration, Token Name)> found)
	{
		var context = _signatures.MemberContexts[owner];
		var outer = Templates.Choices.TryGetValue(owner, out var choices) ? choices : [];
		var copies = found.Where(copy => Templates.Owners.GetValueOrDefault(copy.Declaration) == owner)
			.Select(copy => (copy.Choices, copy.Declaration, Symbol: FindDeclared(definition, copy.Declaration)))
			.Where(static copy => copy.Symbol is not null)
			.ToList();
		
		var (chain, declaration) = copies is [var first, ..]
			? (first.Choices.Skip(outer.Length).Select(static choice => choice.Template).ToImmutableArray(),
				first.Declaration)
			: (written.Chain, written.Declaration);
		
		var declared = new Lazy<(MetadataLoop, TypeSymbol?)?>(() =>
			DescribeLocal(owner, context, outer, chain, declaration));
		
		var local = new LocalMember(written.Name, declaration, chain.Count(static template => template.IsLoop))
		{
			Example = copies.FirstOrDefault().Symbol,
			Declared = declared
		};
		
		foreach (var copy in copies)
		{
			if (copy.Choices.Any(static choice => choice is { Template.IsLoop: true, Key: null }))
				local.Forms.Add(copy.Declaration);
			else
				local.Copies[copy.Declaration] = new(() => declared.Value is var (loop, _) &&
				                                           WithTemplate(context, copy.Declaration).Template?.Binding is
					                                           { } binding
					? new(_typePool.Substitute(loop.Described, binding.Substitution), loop.Kind, binding.Items[loop])
					: null);
		}
		
		return local;
	}
	
	private Symbol? FindDeclared(NamedTypeSymbol owner, object declaration) => declaration switch
	{
		EnumCaseNode node => (owner as EnumSymbol)?.Cases.Concat(((EnumSymbol)owner).CaseForms)
			.FirstOrDefault(enumCase => enumCase.Node == node),
		IDeclarationNode node => _symbolTable.DeclarationSymbols.GetValueOrDefault(node),
		_ => null
	};
	
	private (MetadataLoop, TypeSymbol?)? DescribeLocal(IDeclarationNode owner, ResolutionContext context,
		ImmutableArray<TemplateChoice> outer, ImmutableArray<TemplateNode> chain, object declaration)
	{
		var previous = Diagnostics.Redirect([]);
		var outerOwner = expandingOwner;
		expandingOwner = owner;
		try
		{
			context = context with { Diagnostics = Diagnostics };
			var binding = BindChoices(context, outer);
			MetadataLoop? found = null;
			foreach (var template in chain)
			{
				if (template.Binding is not { } name)
				{
					binding = BindCondition(GetTemplateCondition(template, context, binding), binding,
						!template.IsElse);
					
					continue;
				}
				
				if (GetTemplateLoop(template, context, binding) is not { } loop)
					return null;
				
				found = loop;
				binding = binding.With(name.Text, GetTemplateName(loop, name),
					GetTemplateIndex(loop, template, context),
					loop);
			}
			
			if (found is null)
				return null;
			
			var type = ResolveDeclaredType(declaration, context with { Template = TemplateScope.Of(binding) });
			return (found, type is null || IsInvalid(type) ? null : _typePool.Substitute(type, binding.Substitution));
		}
		finally
		{
			expandingOwner = outerOwner;
			Diagnostics.Redirect(previous);
		}
	}
	
	private TypeSymbol? ResolveDeclaredType(object declaration, ResolutionContext context)
	{
		switch (declaration)
		{
			case FieldNode field:
				return context.ResolveType(field.Type);
			
			case GlobalNode global:
				return context.ResolveType(global.Type);
			
			case PropertyNode property:
				var type = property.Type ?? property.Accessors.FirstOrDefault(static accessor =>
					accessor.Identifier.Type == TokenType.KeywordGet)?.ReturnType;
				
				return type is null ? null : context.ResolveType(type);
			
			case FunctionNode { TypeParameters.IsEmpty: true, SpliceGroups.IsEmpty: true } function when
				!function.Parameters.Any(static parameter => parameter.IsVariadic):
				return _typePool.GetFunctionType(false,
					function.Parameters.Select(parameter =>
						_typePool.GetPassedType(context.ResolveType(parameter.Type), ParameterMode.Value)),
					function.ReturnType is { } result ? context.ResolveReturnType(result) : NativeSymbols.Void);
			
			default:
				return null;
		}
	}
	
	private IResolvedExpressionNode? TryResolvePairing(IsExpressionNode node)
	{
		if (node.Pattern is not
		    {
			    Hash: null, Kind: PatternKind.Value,
			    Value: AccessExpressionNode { Target: TypeOfExpressionNode target } access
		    } || FindItemLoop(node.Value) is not { } source)
			return null;
		
		RejectConstantPattern(node.Pattern);
		var loop = IsInLambda(source, node.Value, node.Value.SourceLocation.GetText().ToString())
			? null
			: ResolvePairing(access, target, source, node.Pattern.Binding);
		
		if (loop is null)
			return new ResolvedInvalidExpressionNode(node, NativeSymbols.Bool)
			{
				Bindings = node.Pattern.Binding?.CaseName is { IsDiscard: false } unbound
					? [new(unbound, NativeSymbols.Invalid, false)]
					: []
			};
		
		var subject = new ResolvedMetadataExpressionNode(MetadataKind.PairTest, NativeSymbols.Bool, node.Value)
		{
			Loop = loop,
			Described = loop.Described
		};
		
		var pattern = new ResolvedPattern(null, [])
		{
			PairLoop = loop,
			TypeBinding = node.Pattern.Binding?.CaseName is { IsDiscard: false } token ? BindItem(loop, token) : null
		};
		
		return new ResolvedIsExpressionNode(subject, pattern, false, false, node);
	}
	
	private MetadataLoop? FindItemLoop(IExpressionNode value)
	{
		if (ResolveTestedType(value) is TypeParameterSymbol parameter &&
		    _fieldTypeLoops.TryGetValue(parameter, out var bound) && bound.BindsType)
			return bound;
		
		return value is VarExpressionNode or IndexerExpressionNode && FindItemVariable(value) is
			{ Type: LoopItemType item }
			? item.Loop
			: null;
	}
	
	private LocalVariableSymbol BindItem(MetadataLoop loop, Token name)
	{
		if (loop.Owner is null)
			return (LocalVariableSymbol)GetTemplateName(loop, name);
		
		_typePool.IndexedLoops.GetOrAdd(loop.Owner).Add(loop);
		return new(name, _typePool.CreateLoopVariableType(loop), false) { IsLoopBinding = true };
	}
	
	private MetadataLoop? ResolvePairing(AccessExpressionNode access, TypeOfExpressionNode target,
		MetadataLoop source, PatternNode? binding)
	{
		var name = access.Member;
		if (binding?.Mode is { } mode)
			Diagnostics.Add(new(DiagnosticSeverity.Error, mode.SourceLocation,
				$"Cannot use '{mode.Text}' in this pattern"));
		
		if (VisitNode(target) is not ResolvedTypeOfExpressionNode { Type: TypeInfoType { Described: var owner } info })
			return null;
		
		var view = ViewFields(owner);
		if (expandingOwner is { } expanding && GetDeclaration(owner.OriginalDefinition) == expanding)
			return RejectPairing(name, "Generated declarations depend on themselves");
		
		if (_typePool.FindLocalMembers(owner, name.Text) is not [var local, .. var others])
			return RejectPairing(name, $"'{owner.Name}' generates no members named '{name.Text}'");
		
		if (others.Count > 0)
			return RejectPairing(name, $"'{name.Text}' names more than one member of '{owner.Name}'");
		
		if (local.LoopCount != 1)
			return RejectPairing(name, $"Cannot pair with '{name.Text}': its template has {(local.LoopCount == 0
				? "no loop"
				: "more than one loop")}");
		
		if (GetListKind(local) is not { } kind)
			return RejectPairing(name, $"Cannot pair with '{name.Text}': 'typeOf' doesn't list it");
		
		if (local.Example is { } example && FindHidden(owner, example, view) is { } visibility)
		{
			Diagnostics.Add(DiagnosticReporter.ReportHidden(name.SourceLocation, name.Text, visibility, true));
			return null;
		}
		
		var loop = new MetadataLoop(_typePool.GetListType(info, kind), binding?.CaseName.Text ?? name.Text)
		{
			Owner = CurrentResolutionContext.ContainingFunction?.Symbol,
			View = view,
			Pairing = new(local, source, DescribePaired(local, owner, source))
			{
				IsWritable = local.Example switch
				{
					FieldSymbol field => view.CanWrite(owner, field),
					PropertySymbol { Setter: FunctionAccessor { Function: var setter } } property =>
						view.CanUse(owner, setter.Visibility, property.Node),
					null => local.Declaration is FieldNode,
					_ => false
				},
				IsReadOnlyMethod = local.Declaration is FunctionNode
				{
					Receiver.Mode: not { Type: TokenType.KeywordMut }
				}
			}
		};
		
		if (kind != MetadataListKind.Cases)
			_fieldTypeLoops[loop.ItemType] = loop;
		
		return loop;
	}
	
	private MetadataLoop? RejectPairing(Token name, string message)
	{
		Diagnostics.Add(new(DiagnosticSeverity.Error, name.SourceLocation, message));
		return null;
	}
	
	private static MetadataListKind? GetListKind(LocalMember local) => local.Declaration switch
	{
		FieldNode => MetadataListKind.Fields,
		EnumCaseNode => MetadataListKind.Cases,
		GlobalNode { IsConstant: true } => MetadataListKind.Constants,
		FunctionNode { Receiver: null } => MetadataListKind.Functions,
		FunctionNode { Receiver.Mode: not { Type: TokenType.KeywordOwn } } => MetadataListKind.Methods,
		PropertyNode property when property.Accessors.All(static accessor =>
			accessor.Receiver is { Mode: not { Type: TokenType.KeywordOwn } }) => MetadataListKind.Properties,
		_ => null
	};
	
	private static Visibility? FindHidden(TypeSymbol owner, Symbol example, FieldView view)
	{
		(Visibility, object?)? used = example switch
		{
			FieldSymbol field => (field.Visibility, field.Node),
			FunctionSymbol function => (function.Visibility, function.Syntax),
			PropertySymbol property => (property.Visibility, property.Node),
			GlobalSymbol global => (global.Visibility, global.Syntax),
			_ => null
		};
		
		return used is var (visibility, declaration) && !view.CanUse(owner, visibility, declaration)
			? visibility
			: null;
	}
	
	private TypeSymbol? DescribePaired(LocalMember local, TypeSymbol owner, MetadataLoop source)
	{
		if (local.Declared.Value is not ({ } loop, { } type))
			return null;
		
		var map = TypePool.CreateMap(owner.OriginalDefinition is NamedTypeSymbol definition
			? definition.TypeParameters
			: [], owner.TypeArguments);
		
		map[loop.ResultType] = source.ResultType;
		foreach (var parameter in loop.Narrowed.Prepend(loop.ItemType))
			map[parameter] = source.ItemType;
		
		return TypePool.FindTypeParameters(type).All(parameter =>
			map.ContainsKey(parameter) || parameter.Projection is not null || parameter.ConstantOwner is not null)
			? _typePool.Substitute(type, map)
			: null;
	}
}