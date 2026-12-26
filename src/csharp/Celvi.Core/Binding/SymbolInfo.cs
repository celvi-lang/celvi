using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public readonly record struct FunctionInfo
(
	string? MangledName,
	FunctionSymbol Symbol,
	FunctionSignature Signature,
	Scope? Scope,
	string? Origin,
	FileSymbol? File
)
{
	public ImmutableArray<TypeSymbol> TypeArguments { get; init; } = [];
	public string? MangledBase { get; init; }
	public FunctionSignature? Declared { get; init; }
	public FunctionSignature DeclaredSignature => Declared ?? Signature;
	public bool BindsDeclared { get; init; }
	public bool IsCopy => !TypeArguments.IsDefaultOrEmpty;
	
	public bool IsOpen => !Symbol.TypeParameters.IsEmpty &&
	                      (!IsCopy || TypeArguments.Any(TypePool.ContainsTypeParameters));
	
	public static FunctionInfo CreateInvalid(FunctionSymbol function) => new(null, function,
		new FunctionSignature(function.Parameters.Select(static _ => (TypeSymbol)NativeSymbols.Invalid),
			NativeSymbols.Invalid, false, function.Parameters.Select(static p => p.Mode)), Scope.Empty, null, null);
	
	public DynType? DynReceiver => Symbol.Trait is not null && IsCopy ? TypeArguments[0] as DynType : null;
	
	public bool Equals(FunctionInfo other) =>
		MangledName == other.MangledName && Symbol == other.Symbol && Signature == other.Signature &&
		Scope == other.Scope && Origin == other.Origin && File == other.File && Declared == other.Declared &&
		TypeArguments.AsSpan().SequenceEqual(other.TypeArguments.AsSpan());
	
	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add(MangledName);
		hash.Add(Symbol);
		hash.Add(Signature);
		hash.Add(Scope);
		hash.Add(Origin);
		hash.Add(File);
		hash.Add(Declared);
		foreach (var argument in TypeArguments.AsSpan())
			hash.Add(argument);
		
		return hash.ToHashCode();
	}
}

public readonly record struct NamePart(string Name, ImmutableArray<TypeSymbol> Arguments)
{
	public ImmutableArray<NamePart> Combined { get; init; } = [];
}

public readonly record struct VariableInfo(VariableSymbol Symbol, TypeSymbol Type);

public readonly record struct StaticFault(string Message, SourceLocation Location)
{
	public Constant? Wrapped { get; init; }
	public FileSymbol? File { get; init; }
	public bool IsReported { get; init; }
	public bool IsCyclic { get; init; }
}

public readonly record struct InstanceValue(Constant? Value, StaticFault? Fault = null)
{
	public Constant? Fold(bool wraps)
	{
		if (Fault is { } fault)
			return wraps ? fault.Wrapped : null;
		
		return Value is ParametricConstant ? null : Value;
	}
}

public readonly record struct GlobalInfo
(
	string MangledName,
	GlobalSymbol Symbol,
	TypeSymbol Type,
	IResolvedExpressionNode? Initializer,
	Constant? Value,
	FileSymbol File
)
{
	public StaticFault? Fault { get; init; }
	
	public IEnumerable<string> DebugScope =>
	[
		..File.Module.ModuleName.Parts.Select(static part => part.Text),
		..Symbol.ContainingType is { } owner ? [owner.Name] : Array.Empty<string>()
	];
}