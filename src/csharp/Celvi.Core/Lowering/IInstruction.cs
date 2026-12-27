using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public interface IInstruction
{
	SourceLocation SourceLocation { get; }
}

public sealed class BeginScopeInstruction(int scopeId, SourceLocation sourceLocation) : IInstruction
{
	public int ScopeId { get; } = scopeId;
	public SourceLocation SourceLocation { get; } = sourceLocation;
}

public sealed class EndScopeInstruction(int scopeId, SourceLocation sourceLocation) : IInstruction
{
	public int ScopeId { get; } = scopeId;
	public SourceLocation SourceLocation { get; } = sourceLocation;
}

public enum MetadataLoopStep
{
	Settle,
	BeginItem,
	SkipItem,
	EndItem,
	Finish
}

public sealed class MetadataLoopInstruction(MetadataLoop loop, MetadataLoopStep step, SourceLocation sourceLocation)
	: IInstruction
{
	public MetadataLoop Loop { get; } = loop;
	public MetadataLoopStep Step { get; } = step;
	public SourceLocation SourceLocation { get; } = sourceLocation;
}

public sealed class LocalVarInstruction
(
	LocalVariableSymbol symbol,
	Value initializer,
	SourceLocation sourceLocation,
	int scopeId = 0
) : IInstruction
{
	public LocalVariableSymbol Symbol { get; } = symbol;
	public Value Initializer { get; } = initializer;
	public int ScopeId { get; } = scopeId;
	public SourceLocation SourceLocation { get; } = sourceLocation;
}

public sealed class SkippedInstruction(IEnumerable<VariableSymbol> variables, SourceLocation sourceLocation)
	: IInstruction
{
	public ImmutableArray<VariableSymbol> Variables { get; } = [..variables];
	public SourceLocation SourceLocation { get; } = sourceLocation;
}

public sealed class ExpressionInstruction(Value value) : IInstruction
{
	public Value Value { get; } = value;
	public SourceLocation SourceLocation { get; } = value.SourceLocation;
}

public sealed class AssignInstruction(Value target, Value value, SourceLocation sourceLocation) : IInstruction
{
	public Value Target { get; } = target;
	public Value Value { get; } = value;
	public SourceLocation SourceLocation { get; } = sourceLocation;
}

public sealed class ConstructInstruction(Value target, CallValue call) : IInstruction
{
	public Value Target { get; } = target;
	public CallValue Call { get; } = call;
	public SourceLocation SourceLocation { get; } = call.SourceLocation;
}

public sealed class DropElementsInstruction
(
	Value array,
	BigInteger start,
	BigInteger? count,
	SourceLocation sourceLocation,
	Value? guard
) : IInstruction
{
	public Value Array { get; } = array;
	public BigInteger Start { get; } = start;
	public BigInteger? Count { get; } = count;
	public SourceLocation SourceLocation { get; } = sourceLocation;
	public Value? Guard { get; } = guard;
	public Value? Flags { get; init; }
}

public sealed class DropInstruction
(
	Value value,
	SourceLocation sourceLocation,
	Value? guard = null,
	bool isReassignment = false
) : IInstruction
{
	public Value Value { get; } = value;
	public SourceLocation SourceLocation { get; } = sourceLocation;
	public Value? Guard { get; } = guard;
	public bool IsReassignment { get; } = isReassignment;
	public bool LeavesEmpty { get; init; }
}