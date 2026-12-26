using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Symbols;

public enum MetadataListKind
{
	Fields,
	Cases,
	TypeArguments,
	Payload,
	Functions,
	Methods,
	Constants,
	Properties,
	Parameters,
	TypeParameters,
	Variables,
	Types,
	Traits,
	GenericTypes,
	GenericTraits,
	Modules
}

public sealed class TypeInfoType(TypeSymbol described, string name) : TypeSymbol(name)
{
	public TypeSymbol Described { get; } = described;
}

public sealed class ModuleType(ModulePathSymbol path, ModuleIndex index)
	: TypeSymbol(path.Path.Length == 0 ? "mod" : path.Path)
{
	public ModulePathSymbol Path { get; } = path;
	public ModuleIndex Index { get; } = index;
	
	public static bool Describes(TypeSymbol type) => type is ModuleType or TypeParameterSymbol { IsModule: true };
	
	public static string DescribeForm(TypeSymbol described) => Describes(described) ? "modOf" : "typeOf";
}

public sealed class ModuleInfoType(TypeSymbol described, string name) : TypeSymbol(name)
{
	public TypeSymbol Described { get; } = described;
}

public sealed class MetadataListType(TypeSymbol described, MetadataListKind kind, string name) : TypeSymbol(name)
{
	public TypeSymbol Described { get; } = described;
	public MetadataListKind Kind { get; } = kind;
	public MetadataLoop? CaseLoop { get; init; }
	public MetadataLoop? FunctionLoop { get; init; }
	public ImmutableArray<ParameterSymbol>? SplicedParameters { get; init; }
	public bool IsPack { get; init; }
	public string Member { get; init; } = "";
}

public enum ProjectionKind
{
	Size,
	Alignment,
	Length
}

public sealed record MetadataProjection(ProjectionKind Kind, TypeSymbol Subject, FieldView? View);

public sealed class LoopItemType(MetadataLoop loop) : TypeSymbol(loop.ItemName)
{
	public MetadataLoop Loop { get; } = loop;
}

public sealed class MetadataLoop(MetadataListType list, string variableName)
{
	public TypeSymbol Described { get; } = list.Described;
	public MetadataListKind Kind { get; } = list.Kind;
	public MetadataLoop? CaseLoop { get; } = list.CaseLoop;
	public MetadataLoop? FunctionLoop { get; } = list.FunctionLoop;
	public ImmutableArray<ParameterSymbol>? SplicedParameters { get; } = list.SplicedParameters;
	public int? FixedIndex { get; init; }
	public MetadataLoop? PositionLoop { get; init; }
	public Pairing? Pairing { get; init; }
	public MetadataListType List { get; } = list;
	public MetadataListType? ParameterList { get; set; }
	public MetadataListType? TypeParameterList { get; set; }
	public List<MetadataInstantiation> Instantiations { get; } = [];
	public List<TypeDerivation> Derivations { get; } = [];
	
	public MetadataInstantiation? FindInstantiation(TypeSymbol standIn) =>
		Instantiations.FirstOrDefault(instantiation => instantiation.StandIn == standIn);
	
	public string VariableName { get; } = variableName;
	
	public string ItemName { get; } =
		$"{ModuleType.DescribeForm(list.Described)}[{list.Described.Name}].{DescribeItem(list.Kind)}";
	
	public MetadataListType? PayloadList { get; set; }
	
	public bool BindsType =>
		Kind is MetadataListKind.Types or MetadataListKind.TypeArguments or MetadataListKind.Traits;
	
	public TypeParameterSymbol ItemType => field ??=
		new(BindsType || Kind == MetadataListKind.Modules ? VariableName : $"{VariableName}.type",
			Kind == MetadataListKind.Traits ? [new Token(TokenType.KeywordTrait, SourceLocation.None)] : [])
		{
			IsImplicit = true,
			IsModule = Kind == MetadataListKind.Modules
		};
	
	public TypeParameterSymbol ValueType => field ??= new($"{VariableName}.type", []) { IsImplicit = true };
	public TypeParameterSymbol ResultType => field ??= new($"{VariableName}.result", []) { IsImplicit = true };
	public LoopFieldSymbol Member => field ??= new(this, VariableName, false);
	public LoopFieldSymbol WritableMember => field ??= new(this, VariableName, true);
	public List<TypeParameterSymbol> Narrowed { get; } = [];
	public FunctionSymbol? Owner { get; init; }
	public required FieldView View { get; init; }
	
	private static string DescribeItem(MetadataListKind kind) => kind switch
	{
		MetadataListKind.Fields => "field",
		MetadataListKind.Cases => "case",
		MetadataListKind.TypeArguments => "typeArgument",
		MetadataListKind.Functions => "function",
		MetadataListKind.Methods => "method",
		MetadataListKind.Constants => "constant",
		MetadataListKind.Properties => "property",
		MetadataListKind.Parameters => "parameter",
		MetadataListKind.TypeParameters => "typeParameter",
		MetadataListKind.Variables => "variable",
		MetadataListKind.Types => "type",
		MetadataListKind.Traits => "trait",
		MetadataListKind.GenericTypes => "genericType",
		MetadataListKind.GenericTraits => "genericTrait",
		MetadataListKind.Modules => "module",
		_ => "case.field"
	};
}

public sealed record Pairing(LocalMember Local, MetadataLoop Source, TypeSymbol? Type)
{
	public bool IsWritable { get; init; }
	public bool IsReadOnlyMethod { get; init; }
	public ImmutableArray<(IResolvedExpressionNode Test, bool Holds)> Facts { get; init; } = [];
}

public sealed record LocalOrigin(TypeSymbol Listed, MetadataListKind Kind, MetadataItem Item);

public sealed class LocalMember(Token name, object declaration, int loopCount)
{
	public Token Name { get; } = name;
	public object Declaration { get; } = declaration;
	public int LoopCount { get; } = loopCount;
	public Symbol? Example { get; init; }
	public HashSet<object> Forms { get; } = new(ReferenceEqualityComparer.Instance);
	public Dictionary<object, Lazy<LocalOrigin?>> Copies { get; } = new(ReferenceEqualityComparer.Instance);
	public required Lazy<(MetadataLoop Loop, TypeSymbol? Type)?> Declared { get; init; }
	public required IReadOnlyList<(IResolvedExpressionNode Test, bool Holds)> Facts { get; init; }
}

public sealed record FieldView(ModuleIndex? Modules, FileSymbol File, TypeSymbol? Within, bool SeesAll)
{
	public Func<object?, bool>? Hides { get; init; }
	public IReadOnlyList<IDeclarationNode> Owners { get; init; } = [];
	
	public FieldView Of(TypeSymbol described) =>
		Hides is not null && described is NamedTypeSymbol { IsGenericInstance: true }
			? this with { Hides = null, Owners = [] }
			: this;
	
	public bool CanRead(TypeSymbol owner, FieldSymbol field) => CanUse(owner, field.Visibility, field.Node);
	
	public bool CanUse(TypeSymbol owner, Visibility visibility, object? declaration) =>
		Hides?.Invoke(declaration) != true && (SeesAll || IsAttributed(declaration) ||
		                                       Modules?.IsAccessible(owner, visibility, File, Within) != false);
	
	public bool Covers(FieldView other) => Hides is null && (SeesAll || !other.SeesAll &&
		File.Module == other.File.Module && (other.Within is null || IsWithin(other.Within)));
	
	private bool IsWithin(TypeSymbol outer)
	{
		for (var type = Within; type is not null; type = type.ContainingType)
		{
			if (type.OriginalDefinition == outer.OriginalDefinition)
				return true;
		}
		
		return false;
	}
	
	public bool CanSee(EnumCaseSymbol enumCase) => Hides?.Invoke(enumCase.Node) != true;
	
	public bool CanWrite(TypeSymbol owner, FieldSymbol field) => CanUse(owner, field.WriteVisibility, field.Node);
	
	public bool CanSee(Symbol symbol) => Hides?.Invoke(GetDeclaration(symbol)) != true &&
	                                     (HasAttributes(symbol) || Modules?.IsVisible(symbol, File) != false);
	
	public static bool HasAttributes(Symbol symbol) => IsAttributed(GetDeclaration(symbol));
	
	public bool CanWrite(GlobalSymbol global) =>
		IsAttributed(global.Syntax) || Modules?.IsVisible(global, global.WriteVisibility, File) != false;
	
	public static object? GetDeclaration(Symbol symbol) => symbol switch
	{
		FunctionSymbol function => function.Syntax,
		GlobalSymbol global => global.Syntax,
		RecordSymbol record => record.Node,
		EnumSymbol enumType => enumType.Node,
		TraitSymbol trait => trait.Node,
		PropertySymbol property => property.Node,
		_ => null
	};
	
	private static bool IsAttributed(object? declaration) => declaration switch
	{
		FieldNode field => !field.Attributes.IsEmpty,
		FunctionNode function => !function.Attributes.IsEmpty,
		GlobalNode global => !global.Attributes.IsEmpty,
		PropertyNode property => !property.Attributes.IsEmpty,
		TraitNode trait => !trait.Attributes.IsEmpty,
		RecordNode record => !record.Attributes.IsEmpty,
		EnumNode enumType => !enumType.Attributes.IsEmpty,
		_ => false
	};
}

public sealed class LoopFieldSymbol(MetadataLoop loop, string name, bool isWritable) : FieldSymbol(name, null, true)
{
	public MetadataLoop Loop { get; } = loop;
	public bool IsWritable { get; } = isWritable;
}

public sealed class MetadataInstantiation(TypeParameterSymbol standIn, ImmutableArray<TypeSymbol> arguments)
{
	public TypeParameterSymbol StandIn { get; } = standIn;
	public ImmutableArray<TypeSymbol> Arguments { get; } = arguments;
	public List<TypeParameterSymbol> Narrowed { get; } = [];
}

public enum DerivationSource
{
	Attribute,
	Conformance
}

public sealed record TypeDerivation
(
	DerivationSource Source,
	TypeSymbol? Subject,
	TypeSymbol Pattern,
	ImmutableArray<TypeParameterSymbol> Variables
);

public sealed record LengthFact(MetadataListType? List, BigInteger Minimum, MetadataLoop? Position);

public sealed record MetadataItem(int Index, string Name, FieldSymbol? Field, EnumCaseSymbol? Case, TypeSymbol? Type)
{
	public TypeSymbol? Type
	{
		get => field ??= FindType?.Invoke();
		init;
	} = Type;
	
	public Func<TypeSymbol>? FindType { get; init; }
	
	public FunctionInfo? Function
	{
		get => field ??= FindFunction?.Invoke();
		init;
	}
	
	public Func<FunctionInfo>? FindFunction { get; init; }
	
	public FunctionSymbol? Symbol
	{
		get => field ?? Function?.Symbol;
		init;
	}
	
	public FunctionInfo? Setter { get; init; }
	public GlobalInfo? Global { get; init; }
	public object? Declaration { get; init; }
	public TemplateBinding? Copy { get; init; }
	public TypeSymbol? ValueType { get; init; }
	public Symbol? Definition { get; init; }
	public bool IsModuleLevel { get; init; }
	
	public ImmutableArray<TypeParameterSymbol> DeclaredTypeParameters => Definition switch
	{
		NamedTypeSymbol type => type.TypeParameters,
		TraitSymbol trait => trait.TypeParameters,
		_ => Symbol?.DeclaredTypeParameters ?? []
	};
}

public sealed record InstanceCopy
(
	Symbol Member,
	TypeSymbol? Type,
	int Slot,
	IReadOnlyDictionary<MetadataLoop, MetadataItem> Items
);

public sealed record CaseCopy
(
	EnumCaseSymbol Case,
	ImmutableArray<TypeSymbol> Payload,
	ImmutableArray<BigInteger> Values,
	IReadOnlyDictionary<MetadataLoop, MetadataItem> Items
);

public sealed record AttributeValue(TypeSymbol Type, Constant Value, SourceLocation Location);