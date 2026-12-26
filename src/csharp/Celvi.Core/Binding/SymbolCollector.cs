using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed class SymbolCollector : IDeclarationNodeVisitor<Symbol>
{
	private sealed record Owner
	(
		string Name,
		Visibility Visibility,
		ImmutableArray<TypeParameterSymbol> TypeParameters,
		ImmutableArray<TypeParameterSymbol> FreeParameters
	);
	
	private readonly Dictionary<IDeclarationNode, (Symbol Symbol, List<IDeclarationNode> Parts)> _known = [];
	private readonly Dictionary<EnumCaseNode, EnumCaseSymbol> _knownCases = [];
	private readonly Dictionary<FunctionSymbol, MethodSymbol> _methods = [];
	
	private List<IDeclarationNode> declared = [];
	private Owner? owner;
	private PropertyNode? property;
	
	public SymbolTable Table { get; } = new();
	
	public static ImmutableArray<TypeParameterSymbol> CreateTypeParameters(
		ImmutableArray<TypeParameterNode> parameters, string owner, bool isDerived = false) => parameters
		.Select(parameter => new TypeParameterSymbol(parameter.Identifier.Text, GetConstraintKeywords(parameter))
		{
			IsValue = parameter.ValueType is not null,
			DeclaresDefault = parameter.DefaultType is not null || parameter.DefaultValue is not null,
			IsDerived = isDerived,
			Owner = owner,
			Definition = parameter.Identifier,
			Splice = parameter.Splice,
			SpliceIndex = parameter.SpliceIndex
		})
		.ToImmutableArray();
	
	private static ImmutableArray<TypeParameterSymbol> CreateDerivedParameters(
		ImmutableArray<TypeParameterNode> nodes, string owner, IEnumerable<string> outer)
	{
		ImmutableArray<TypeParameterNode> declared = [..TypeParameterNode.CollectDeclared(nodes)];
		var known = nodes.Concat(declared)
			.Select(static node => node.Identifier.Text)
			.Concat(outer)
			.ToHashSet();
		
		return
		[
			..CreateTypeParameters(declared, owner, true),
			..TypeParameterNode.CollectBareNames(nodes)
				.Where(name => !known.Contains(name.Text))
				.FirstOfEach(static name => name.Text)
				.Select(name => new TypeParameterSymbol(name.Text, [])
				{
					IsDerived = true,
					IsImplicit = true,
					Owner = owner,
					Definition = name
				})
		];
	}
	
	public static ImmutableArray<TypeParameterSymbol> CreateAllTypeParameters(ImmutableArray<TypeParameterNode> nodes,
		string owner, IEnumerable<string> outer) =>
		CreateTypeParameters(nodes, owner).AddRange(CreateDerivedParameters(nodes, owner, outer));
	
	internal static IEnumerable<Token> GetConstraintKeywords(TypeParameterNode parameter) => parameter.Keywords.Concat(
		parameter.Constructors.Where(static constructor => constructor.Types.IsEmpty)
			.Select(static constructor => constructor.Keyword));
	
	private static string GetImplOwner(ITypeNode target) => target switch
	{
		GenericTypeNode generic => generic.Identifier.Text,
		IdentifierTypeNode identifier => identifier.Token.Text,
		_ => target.SourceLocation.GetText().ToString()
	};
	
	public void Collect(IEnumerable<FileNode> files)
	{
		Table.DeclarationSymbols.Clear();
		foreach (var file in files)
			VisitNode(file);
		
		foreach (var module in Table.ModuleSymbols.Values)
			ListSymbols(module);
	}
	
	public void Update(IDeclarationNode owner) => VisitNode(owner);
	
	public void Add(FileSymbol file, IEnumerable<IDeclarationNode> declarations)
	{
		foreach (var symbol in declarations.Select(VisitNode).Where(IsListed))
			file.Symbols.Set(symbol.Name, [..file.Symbols.GetValueOrDefault(symbol.Name, []), symbol]);
	}
	
	private static bool IsListed(Symbol symbol) => symbol is not (ImplSymbol or InvalidType);
	
	private void ListSymbols(ModuleSymbol module) => Table.SymbolsByModule.Set(module,
		GroupByName(module.Files.SelectMany(static file => file.Symbols.Values).SelectMany(static symbols => symbols)));
	
	private static OrderedTable<string, ImmutableArray<Symbol>> GroupByName(IEnumerable<Symbol> symbols) => symbols
		.GroupBy(static symbol => symbol.Name)
		.Select(static group => KeyValuePair.Create(group.Key, group.ToImmutableArray()))
		.ToOrderedTable();
	
	private Symbol VisitNode(IDeclarationNode node) => ((IDeclarationNodeVisitor<Symbol>)this).Visit(node);
	
	private Symbol FindOrVisit(IDeclarationNode node) =>
		Table.DeclarationSymbols.GetValueOrDefault(node) ?? VisitNode(node);
	
	private TSymbol Declare<TSymbol>(IDeclarationNode node, Func<TSymbol> create, Action<TSymbol>? fill = null)
		where TSymbol : Symbol
	{
		if (_known.GetValueOrDefault(node) is not (TSymbol symbol, var parts))
		{
			var outer = declared;
			declared = parts = [];
			symbol = create();
			_known[node] = (symbol, parts);
			declared = outer;
		}
		
		foreach (var part in parts)
			Table.DeclarationSymbols.Set(part, _known[part].Symbol);
		
		fill?.Invoke(symbol);
		Table.DeclarationSymbols.Set(node, symbol);
		declared.Add(node);
		return symbol;
	}
	
	private List<Symbol> VisitMembers(Owner newOwner, IEnumerable<IDeclarationNode> members)
	{
		owner = newOwner;
		var symbols = members.Select(VisitNode).ToList();
		owner = null;
		return symbols;
	}
	
	private MethodSymbol GetMethod(FunctionSymbol function)
	{
		if (!_methods.TryGetValue(function, out var method))
			_methods[function] = method = new(function.DeclaredName, function);
		
		return method;
	}
	
	private List<ParameterSymbol> DeclareParameters(IEnumerable<ParameterNode> nodes, ParameterMode mode) =>
	[
		..nodes.Select(node =>
			Declare(node, () => new ParameterSymbol(node.Identifier) { Mode = mode }))
	];
	
	public Symbol Visit(FileNode node)
	{
		if (Table.ModuleSymbols.GetValueOrDefault(node.ModuleName) is not { } module)
			Table.ModuleSymbols.Set(node.ModuleName, module = new(node.ModuleName));
		
		return Declare(node, () =>
		{
			var file = new FileSymbol(node, module);
			module.Files.Add(file);
			return file;
		}, file => file.Symbols = GroupByName(node.Declarations.Select(FindOrVisit).Where(IsListed)));
	}
	
	public Symbol Visit(ConstructorNode node) => Declare(node, () => new FunctionSymbol($"{owner!.Name}.new", node,
		GetMemberVisibility(node.Visibility), null,
		[
			new("self", node.SourceLocation) { Mode = ParameterMode.Mut, IsReceiver = true },
			..DeclareParameters(node.Parameters, ParameterMode.Value)
		], FunctionKind.Constructor)
	{
		DeclaredName = "new",
		TypeParameters = owner.TypeParameters
	});
	
	public Symbol Visit(DestructorNode node) => Declare(node, () => new FunctionSymbol($"{owner!.Name}.drop", node,
		GetMemberVisibility(null), null,
		[
			new("self", node.SourceLocation) { Mode = ParameterMode.Mut, IsReceiver = true, IsDestructorSelf = true }
		], FunctionKind.Destructor)
	{
		DeclaredName = "drop",
		TypeParameters = owner.TypeParameters
	});
	
	public Symbol Visit(FunctionNode node) => Declare(node, () => CreateFunction(node));
	
	private FunctionSymbol CreateFunction(FunctionNode node)
	{
		var parameters = new List<ParameterSymbol>(node.Parameters.Length + 1);
		if (node.Receiver is { } receiver)
			parameters.Add(new(receiver.Self) { Mode = GetReceiverMode(receiver.Mode) });
		
		var takesOperands = node.Receiver is null && node.Identifier.Type.IsOperator;
		parameters.AddRange(DeclareParameters(node.Parameters,
			takesOperands ? ParameterMode.Imm : ParameterMode.Value));
		
		var declaredName = property is null
			? node.Identifier.Text
			: $"{property.Identifier.Text}.{node.Identifier.Text}";
		
		ImmutableArray<TypeParameterSymbol> outer = owner?.TypeParameters ?? [];
		var typeParameters = CreateAllTypeParameters(node.TypeParameters, node.Identifier.Text,
			outer.Select(static parameter => parameter.Name)).AddRange(owner?.FreeParameters ?? []);
		
		return new(owner is null ? declaredName : $"{owner.Name}.{declaredName}", node,
			GetMemberVisibility(node.Visibility ?? property?.Visibility), null, parameters,
			node.Receiver is null ? FunctionKind.Free : FunctionKind.Method)
		{
			DeclaredName = declaredName,
			TypeParameters = outer.AddRange(typeParameters),
			DeclaredTypeParameters = typeParameters
		};
	}
	
	public Symbol Visit(ExternalFunctionNode node) => Declare(node, () => new FunctionSymbol(node.Identifier.Text, node,
		Visibility.FromKeyword(node.Visibility), null, DeclareParameters(node.Parameters, ParameterMode.Value),
		FunctionKind.External));
	
	public Symbol Visit(ParameterNode node) => throw new InvalidOperationException();
	
	public Symbol Visit(TemplateNode node) => NativeSymbols.Invalid;
	
	public Symbol Visit(NativeConstructorNode node) => throw new InvalidOperationException();
	
	public Symbol Visit(NativeFStrPartNode node) => throw new InvalidOperationException();
	
	public Symbol Visit(GeneratedNode node) => throw new InvalidOperationException();
	
	public Symbol Visit(ConstructorConstraintNode node) => throw new InvalidOperationException();
	
	public Symbol Visit(PropertyNode node) => Declare(node, () =>
	{
		property = node;
		var accessors = node.Accessors.Select(accessor => (FunctionSymbol)VisitNode(accessor)).ToList();
		property = null;
		var symbol = new PropertySymbol(node.Identifier.Text)
		{
			Node = node,
			Getter = FindAccessor(accessors, TokenType.KeywordGet),
			Setter = FindAccessor(accessors, TokenType.KeywordSet),
			Visibility = GetMemberVisibility(node.Visibility)
		};
		
		foreach (var accessor in accessors)
			accessor.Property = symbol;
		
		return symbol;
	});
	
	private static FunctionAccessor? FindAccessor(IEnumerable<FunctionSymbol> accessors, TokenType keyword) =>
		accessors.FirstOrDefault(accessor => ((FunctionNode)accessor.Syntax).Identifier.Type == keyword) is { } function
			? new(function)
			: null;
	
	private Visibility GetMemberVisibility(Token? keyword) => keyword is null && owner is not null
		? owner.Visibility switch
		{
			Visibility.Public => Visibility.Public,
			Visibility.Project => Visibility.Project,
			_ => Visibility.Module
		}
		: Visibility.FromKeyword(keyword);
	
	public Symbol Visit(LambdaDeclarationNode node) => throw new InvalidOperationException();
	
	public static ParameterMode GetReceiverMode(Token? keyword) => keyword?.Type switch
	{
		TokenType.KeywordMut => ParameterMode.Mut,
		TokenType.KeywordOwn => ParameterMode.Value,
		_ => ParameterMode.Imm
	};
	
	public Symbol Visit(RecordNode node) => Declare(node, () => new RecordSymbol(node,
		CreateAllTypeParameters(node.TypeParameters, node.Identifier.Text, [])), record =>
	{
		var context = new Owner(record.Name, record.Visibility, record.TypeParameters, []);
		var members = VisitMembers(context, node.Members);
		var forms = VisitMembers(context, node.Forms);
		record.Written = new()
		{
			Stored =
			[
				..members.Select(member => member is FunctionSymbol function ? GetMethod(function) : member)
					.OfType<MemberSymbol>()
			],
			StaticFields = [..members.OfType<GlobalSymbol>()],
			Properties = [..members.OfType<PropertySymbol>()],
			FieldForms = [..forms.OfType<FieldSymbol>()]
		};
		
		SetContainingType(members.Concat(forms), record);
	});
	
	private static void SetContainingType(IEnumerable<Symbol> members, NamedTypeSymbol type)
	{
		foreach (var member in members)
		{
			switch (member)
			{
				case GlobalSymbol global:
					global.ContainingType = type;
					break;
				
				case PropertySymbol property:
					property.ContainingType = type;
					break;
			}
		}
	}
	
	public Symbol Visit(EnumNode node) => Declare(node, () => new EnumSymbol(node,
		CreateAllTypeParameters(node.TypeParameters, node.Identifier.Text, [])), enumType =>
	{
		ImmutableArray<EnumCaseSymbol> cases = [..node.Cases.Select((enumCase, i) => DeclareCase(enumCase, i))];
		ImmutableArray<EnumCaseSymbol> forms = [..node.CaseForms.Select(form => DeclareCase(form, -1))];
		foreach (var enumCase in cases.Concat(forms))
			enumCase.Type = enumType;
		
		var members = VisitMembers(new(enumType.Name, enumType.Visibility, enumType.TypeParameters, []), node.Members);
		enumType.Written = new()
		{
			Cases = cases,
			CaseForms = forms,
			Functions = [..members.OfType<FunctionSymbol>().Select(GetMethod)],
			StaticFields = [..members.OfType<GlobalSymbol>()],
			Properties = [..members.OfType<PropertySymbol>()]
		};
		
		SetContainingType(members, enumType);
	});
	
	private EnumCaseSymbol DeclareCase(EnumCaseNode node, int index)
	{
		var payload = node.Payload.Select(field => (FieldSymbol)VisitNode(field)).ToList();
		if (!_knownCases.TryGetValue(node, out var enumCase))
			_knownCases[node] = enumCase = new(node, index, payload);
		
		enumCase.Index = index;
		return enumCase;
	}
	
	public Symbol Visit(TraitNode node) => Declare(node, () => CreateTrait(node), trait =>
	{
		var context = new Owner(trait.Name, trait.Visibility, [trait.Self, ..trait.TypeParameters], []);
		var members = VisitMembers(context, node.Members);
		var forms = VisitMembers(context, node.Forms);
		trait.Written = CreateMembers(members);
		foreach (var constant in trait.Written.Constants.Concat(forms.OfType<GlobalSymbol>()))
			constant.Trait = trait;
		
		foreach (var function in GetFunctions(members.Concat(forms)))
			function.Trait = trait;
		
		foreach (var member in members.Concat(forms).OfType<PropertySymbol>())
		{
			member.ContainingType = trait.Self;
			member.Trait = trait;
		}
	});
	
	private static TraitSymbol CreateTrait(TraitNode node)
	{
		var self = new TypeParameterSymbol(NativeSymbols.SelfName, GetConstraintKeywords(node.Requirements)
			.Where(static keyword => keyword.Type != TokenType.KeywordTrait)) { IsSelf = true };
		
		return new(node, self)
		{
			TypeParameters = CreateAllTypeParameters(node.TypeParameters, node.Identifier.Text, [self.Name])
		};
	}
	
	public Symbol Visit(ImplNode node) => Declare(node, () => CreateImpl(node), impl =>
	{
		var target = node.IsBlanket
			? $"[{node.Target.SourceLocation.GetText()}]"
			: node.Target.SourceLocation.GetText().ToString();
		
		var traits = string.Join("+", node.Traits.Select(static trait => trait.SourceLocation.GetText().ToString()));
		var free = impl.FreeParameters.AddRange(impl.FreeCandidates);
		var context = node.Traits.IsEmpty
			? new Owner(target, Visibility.Public, impl.TypeParameters, free)
			: new Owner($"{target}.{traits}", Visibility.Public, impl.TypeParameters.AddRange(free), []);
		
		var members = VisitMembers(context, node.Members);
		var forms = VisitMembers(context, node.Forms);
		impl.Written = CreateMembers(members);
		foreach (var constant in impl.Written.Constants.Concat(forms.OfType<GlobalSymbol>()))
			constant.Impl = impl;
		
		foreach (var function in GetFunctions(members.Concat(forms)))
			function.Impl = impl;
		
		foreach (var member in members.Concat(forms).OfType<PropertySymbol>())
			member.Impl = impl;
	});
	
	private static ImplSymbol CreateImpl(ImplNode node)
	{
		var owner = GetImplOwner(node.Target);
		var slots = CreateTypeParameters(node.TypeParameters, owner);
		var nested = CreateTypeParameters([..TypeParameterNode.CollectNestedLeaves(node.TypeParameters)], owner);
		ImmutableArray<TypeParameterNode> declared = [..TypeParameterNode.CollectDeclared(node.TypeParameters)];
		return new(node, slots.AddRange(nested))
		{
			TargetArguments = [..slots],
			NestedParameters = nested,
			NestedArguments = [..nested],
			FreeParameters = CreateTypeParameters(declared, owner),
			FreeCandidates =
			[
				..TypeParameterNode.CollectBareNames(node.TypeParameters)
					.Where(name => declared.All(parameter => parameter.Identifier.Text != name.Text))
					.FirstOfEach(static name => name.Text)
					.Select(name => new TypeParameterSymbol(name.Text, []) { Owner = owner, Definition = name })
			]
		};
	}
	
	private BlockMembers CreateMembers(List<Symbol> members) => new()
	{
		Functions =
		[
			..members.OfType<FunctionSymbol>()
				.Where(static function => function.Kind != FunctionKind.Constructor)
				.Select(GetMethod)
		],
		Properties = [..members.OfType<PropertySymbol>()],
		Constructors =
			[..members.OfType<FunctionSymbol>().Where(static function => function.Kind == FunctionKind.Constructor)],
		Constants = [..members.OfType<GlobalSymbol>().Where(static global => global.IsConstant)]
	};
	
	private static IEnumerable<FunctionSymbol> GetFunctions(IEnumerable<Symbol> members) => members
		.SelectMany(static IEnumerable<FunctionSymbol?> (member) => member switch
		{
			FunctionSymbol function => [function],
			PropertySymbol property =>
				[(property.Getter as FunctionAccessor)?.Function, (property.Setter as FunctionAccessor)?.Function],
			_ => []
		})
		.OfType<FunctionSymbol>();
	
	public Symbol Visit(GlobalNode node) =>
		Declare(node, () => new GlobalSymbol(node, GetMemberVisibility(node.Visibility)));
	
	public Symbol Visit(FieldNode node) =>
		Declare(node, () => new FieldSymbol(node.Identifier.Text, node, true));
}