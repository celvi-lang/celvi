using System.Collections.Immutable;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<TypeSymbol, FunctionInfo> _nativeConstructors = [];
	
	public FunctionInfo GetSignature(FunctionSymbol function) => _signatures.Ask(function)!.Value;
	
	public FunctionInfo? FindSignature(FunctionSymbol function) => _signatures.Ask(function);
	
	public void KeepSignature(FunctionInfo info) => _signatures.Keep(info.Symbol, info);
	
	public void ForgetSignature(FunctionSymbol function) => _signatures.Forget(function);
	
	private FunctionInfo Instantiate((FunctionSymbol Function, ImmutableArray<TypeSymbol> Arguments) use) =>
		use.Arguments.IsEmpty
			? GetSignature(use.Function)
			: InstantiateFunction(GetSignature(use.Function), use.Arguments);
	
	public IReadOnlyList<FunctionInfo> GetConstructors(TypeSymbol type) => type switch
	{
		TypeParameterSymbol parameter => GetParameterConstructors(parameter),
		RecordSymbol record => [..FindConstructors(record, false).Select(Instantiate)],
		_ => _nativeConstructors.TryGetValue(type, out var constructor) ? [constructor] : []
	};
	
	public bool DeclaresConstructors(TypeSymbol type) =>
		type is RecordSymbol record && (FindConstructors(record, false).Any() ||
		                                GetConstructorBlocks(record).Any(static block => !block.Constructors.IsEmpty));
	
	private bool HasDefaultConstructor(RecordSymbol record)
	{
		var floor = GetConstructorFloor(record);
		return FindConstructors(record, false).Any(constructor =>
			constructor.Function.IsDefaultConstructor && constructor.Function.Visibility >= floor);
	}
	
	private IEnumerable<(FunctionSymbol Function, ImmutableArray<TypeSymbol> Arguments)> FindConstructors(
		RecordSymbol record, bool includesUnmet)
	{
		Open.ReliesOn(AnswerKind.Members, record);
		var written = GetMemberFunctions(record, FunctionKind.Constructor);
		var copies = ExpandInstance(record).Select(static copy => copy.Member).OfType<FunctionSymbol>()
			.Where(static function => function.Kind == FunctionKind.Constructor);
		
		ImmutableArray<TypeSymbol> arguments = record.IsGenericInstance ? record.TypeArguments : [];
		foreach (var constructor in written.Concat(copies))
			yield return (constructor, arguments);
		
		foreach (var block in GetConstructorBlocks(record))
		{
			if (BindBlock(block, GetShapeArguments(record)) is not { } bound ||
			    !includesUnmet && !Satisfies(block.TypeParameters, bound))
				continue;
			
			IEnumerable<FunctionSymbol> generated =
				record.IsGenericInstance ? ExpandImpl(block, record).Constructors : [];
			
			foreach (var constructor in generated.Concat(block.Constructors))
				yield return (constructor, bound);
		}
	}
	
	private static IEnumerable<FunctionSymbol> GetMemberFunctions(RecordSymbol record, FunctionKind kind) =>
		((RecordSymbol)record.Definition).Members
		.OfType<MethodSymbol>()
		.Select(static method => method.Function)
		.Where(function => function.Kind == kind);
	
	private IEnumerable<ImplSymbol> GetConstructorBlocks(RecordSymbol record) => GetBlocks(record, DeclaresConstructors)
		.Where(block => block.Target.OriginalDefinition == record.Definition && DeclaresConstructors(block.Impl))
		.Select(static block => block.Impl)
		.Distinct();
	
	private static bool DeclaresConstructors(ImplSymbol impl) => CanDeclareConstructors(impl) &&
	                                                             (!impl.Constructors.IsEmpty ||
	                                                              impl.Node.Forms.Any(static form =>
		                                                              form is ConstructorNode));
	
	private static bool CanDeclareConstructors(ImplSymbol impl) =>
		impl.Node.Traits.IsEmpty && !impl.IsExtension && impl.FreeParameters.IsEmpty;
	
	public IReadOnlyList<(FunctionInfo Info, TypeSymbol Owner)> GetDeclaredConstructors(RecordSymbol definition) =>
	[
		..FindConstructors(definition, true).Select(constructor => (Instantiate(constructor), (TypeSymbol)definition)),
		..GetInstanceBlockConstructors(definition)
	];
	
	private IEnumerable<(FunctionInfo Info, TypeSymbol Owner)> GetInstanceBlockConstructors(RecordSymbol definition)
	{
		var arguments = GetShapeArguments(definition);
		foreach (var block in GetConstructorBlocks(definition).Where(block => BindBlock(block, arguments) is null))
		{
			var owner = Instantiate(definition, GetOpenTarget(block, definition));
			if (BindBlock(block, GetShapeArguments(owner)) is not { } bound)
				continue;
			
			foreach (var constructor in block.Constructors)
				yield return (Instantiate((constructor, bound)), owner);
		}
	}
	
	private ImmutableArray<TypeSymbol> GetOpenTarget(ImplSymbol impl, RecordSymbol definition)
	{
		var slots = new Dictionary<TypeParameterSymbol, TypeSymbol>();
		for (var i = 0; i < impl.TargetArguments.Length; i++)
		{
			if (impl.TargetArguments[i] is TypeParameterSymbol slot && !impl.NestedParameters.Contains(slot))
				slots.TryAdd(slot, definition.TypeParameters[i]);
		}
		
		return [..impl.TargetArguments.Select(argument => Substitute(argument, slots))];
	}
	
	public IEnumerable<(FunctionInfo Constructor, DiagnosticText Violation)> FindUnmetConstructors(TypeSymbol type)
	{
		if (type is not RecordSymbol record)
			yield break;
		
		foreach (var block in GetConstructorBlocks(record))
		{
			if (BindBlock(block, GetShapeArguments(record)) is not { } bound ||
			    FindViolation(block.TypeParameters, bound, "new") is not { } violation)
				continue;
			
			foreach (var constructor in block.Constructors)
				yield return (Instantiate((constructor, bound)), violation);
		}
	}
	
	private List<FunctionInfo> GetParameterConstructors(TypeParameterSymbol parameter)
	{
		var constructors = new List<FunctionInfo>();
		var traitConstructors = GetBounds(parameter).SelectMany(bound => bound.Trait.Constructors
			.Select(constructor => Instantiate((constructor, [parameter, ..bound.Arguments]))));
		
		foreach (var constructor in GetConstructorBounds(parameter).Concat(traitConstructors))
		{
			if (!constructors.Any(existing => MatchesConstructor(existing.Signature, constructor.Signature)))
				constructors.Add(constructor);
		}
		
		return constructors;
	}
	
	public FunctionInfo? GetDestructor(TypeSymbol type)
	{
		if (type is not RecordSymbol { IsUnion: false } record ||
		    GetMemberFunctions(record, FunctionKind.Destructor).FirstOrDefault() is not { } destructor)
			return null;
		
		return Instantiate((destructor, record.IsGenericInstance ? record.TypeArguments : []));
	}
	
	private static bool IsConversion(MethodSymbol method) => method.Function is
	{
		Kind: FunctionKind.Method, Syntax: FunctionNode { Identifier.Type: TokenType.KeywordNew }
	};
	
	private IEnumerable<FunctionInfo> GetExplicitConversions(TypeSymbol type)
	{
		if (type is not NamedTypeSymbol named)
			return [];
		
		var definition = named.Definition;
		ImmutableArray<TypeSymbol> arguments = named.IsGenericInstance ? named.TypeArguments : [];
		return definition.Methods
			.Concat(GetBlocks(definition, static impl => impl.Functions.Any(IsConversion))
				.Where(block => block.Target == definition)
				.SelectMany(static block => block.Impl.Functions))
			.Where(IsConversion)
			.Select(static method => method.Function)
			.Select(function => Instantiate((function, arguments)))
			.Where(static info => info.Signature.ReturnType is not InvalidType);
	}
}