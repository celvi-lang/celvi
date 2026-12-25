using Celvi.Core.Text;

namespace Celvi.Core.Binding.Constants;

internal enum FaultKind
{
	Panic,
	Unsupported,
	Steps,
	Depth
}

internal sealed class EvaluationFault(FaultKind kind, string message, SourceLocation location) : Exception(message)
{
	public FaultKind Kind { get; } = kind;
	public SourceLocation Location { get; } = location;
	public string? Function { get; init; }
	public bool IsChecked { get; init; }
	public string? Detail { get; init; }
}

internal sealed class AbortedEvaluation(StaticFault? fault = null) : Exception
{
	public StaticFault? Fault { get; } = fault;
}