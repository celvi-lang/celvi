using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Analysis;

public abstract record Projection;
public sealed record FieldProjection(FieldSymbol Field) : Projection;
public sealed record FormProjection(FieldSymbol Form) : Projection;

public sealed record PairProjection(LocalMember? Local, MetadataLoop Source, bool IsVisited) : Projection
{
	public required FieldSymbol Field { get; init; }
	
	public bool Equals(PairProjection? other) => other is not null && Local == other.Local &&
	                                             Source == other.Source && IsVisited == other.IsVisited;
	
	public override int GetHashCode() => HashCode.Combine(Local, Source, IsVisited);
}

public sealed record IndexProjection(BigInteger? Index) : Projection
{
	public Value? Source { get; init; }
	
	public bool Equals(IndexProjection? other) => other is not null && Index == other.Index;
	
	public override int GetHashCode() => Index.GetHashCode();
}

[SuppressMessage("ReSharper", "NotAccessedPositionalProperty.Global", Justification = "Compared by record equality")]
public sealed record PayloadProjection(EnumCaseSymbol Case, int Index) : Projection;

public sealed record DerefProjection : Projection;
public sealed record CaptureProjection : Projection;

public sealed record Place(VariableSymbol Root, ImmutableArray<Projection> Path)
{
	public Place Project(Projection projection) => this with { Path = Path.Add(projection) };
	
	public Place? PairedStorage => Path.FirstOrDefault(static projection => projection is PairProjection) is { } pair
		? this with { Path = Path[..(Path.IndexOf(pair) + 1)] }
		: null;
	
	public Place AddressedStorage => Path.FirstOrDefault(static projection => projection is IndexProjection) is
		{ } element
		? this with { Path = Path[..Path.IndexOf(element)] }
		: this;
}