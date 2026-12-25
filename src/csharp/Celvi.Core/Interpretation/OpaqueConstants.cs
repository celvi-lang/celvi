using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Symbols;

namespace Celvi.Core.Interpretation;

internal abstract class OpaqueConstant(TypeSymbol type) : Constant(type);

internal sealed class DynConstant(TypeSymbol type, Constant source) : OpaqueConstant(type)
{
	public Constant Source { get; } = source;
}

internal sealed class TemplateConstant
(
	TypeSymbol type,
	ImmutableArray<string> texts,
	Constant? text,
	Constant? values
) : OpaqueConstant(type)
{
	public ImmutableArray<string> Texts { get; } = texts;
	public Constant? Text { get; } = text;
	public Constant? Values { get; } = values;
}