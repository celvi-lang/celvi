using System.Diagnostics.CodeAnalysis;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed record DiagnosticText(string Message, string? Hint = null, string? Suggestion = null)
{
	public string? MissingName { get; init; }
	
	[return: NotNullIfNotNull(nameof(message))]
	public static implicit operator DiagnosticText?(string? message) => message is null ? null : new(message);
	
	public Diagnostic At(SourceLocation location) => new(DiagnosticSeverity.Error, location, Message)
	{
		MissingName = MissingName,
		Hints = Hint is null ? [] : [Hint],
		Fixes = Suggestion is null ? [] : [DiagnosticReporter.SuggestionFix(location, Suggestion)]
	};
}