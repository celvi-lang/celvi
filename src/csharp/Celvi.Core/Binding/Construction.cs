using System.Collections.Immutable;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public readonly record struct ConstructionParameter(string Name, TypeSymbol Type, FieldSymbol? Field = null);

public sealed record Construction
(
	ImmutableArray<ConstructionParameter> Parameters,
	FunctionSymbol? Constructor = null
);