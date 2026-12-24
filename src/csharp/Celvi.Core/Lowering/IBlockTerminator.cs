using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Collections;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public interface IBlockTerminator
{
	SourceLocation SourceLocation { get; }
}

public sealed class UndefinedTerminator : IBlockTerminator
{
	public static UndefinedTerminator Instance { get; } = new();
	public SourceLocation SourceLocation => SourceLocation.None;
	
	private UndefinedTerminator()
	{
	}
}

public sealed class UnreachableTerminator(SourceLocation sourceLocation) : IBlockTerminator
{
	public SourceLocation SourceLocation { get; } = sourceLocation;
	public bool Traps { get; init; }
}

public sealed class ReturnTerminator : IBlockTerminator
{
	public static ReturnTerminator Void { get; } = new(null, SourceLocation.None);
	
	public Value? Value { get; }
	public SourceLocation SourceLocation { get; }
	
	private ReturnTerminator(Value? value, SourceLocation sourceLocation)
	{
		Value = value;
		SourceLocation = sourceLocation;
	}
	
	public static ReturnTerminator FromValue(Value? value, SourceLocation sourceLocation) =>
		value is null && sourceLocation == SourceLocation.None ? Void : new(value, sourceLocation);
}

public sealed class BranchTerminator(BasicBlock target, SourceLocation sourceLocation) : IBlockTerminator
{
	public BasicBlock Target { get; } = target;
	public SourceLocation SourceLocation { get; } = sourceLocation;
}

public sealed class SwitchTerminator
(
	Value value,
	BasicBlock defaultTarget,
	ImmutableArray<(BigInteger Value, BasicBlock Target)> cases,
	SourceLocation sourceLocation
) : IBlockTerminator
{
	public Value Value { get; } = value;
	public BasicBlock DefaultTarget { get; } = defaultTarget;
	public ImmutableArray<(BigInteger Value, BasicBlock Target)> Cases { get; } = cases;
	public SourceLocation SourceLocation { get; } = sourceLocation;
	
	public BasicBlock[] Targets => [..Cases.Select(static c => c.Target).Prepend(DefaultTarget).ToOrderedSet()];
}

public sealed class ConditionalBranchTerminator
(
	Value condition,
	BasicBlock trueTarget,
	BasicBlock falseTarget,
	SourceLocation sourceLocation = default
) : IBlockTerminator
{
	public Value Condition { get; } = condition;
	public BasicBlock TrueTarget { get; } = trueTarget;
	public BasicBlock FalseTarget { get; } = falseTarget;
	public bool? DecidedCondition { get; set; }
	public SourceLocation SourceLocation { get; } = sourceLocation;
}