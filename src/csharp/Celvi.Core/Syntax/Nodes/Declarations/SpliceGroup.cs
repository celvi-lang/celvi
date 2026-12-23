using System.Collections.Immutable;
using Celvi.Core.Text;

namespace Celvi.Core.Syntax.Nodes;

public sealed class SpliceGroup(Token? name, IExpressionNode source, SourceLocation sourceLocation)
{
	public Token? Name { get; } = name;
	public IExpressionNode Source { get; } = source;
	public SourceLocation SourceLocation { get; } = sourceLocation;
	public ImmutableArray<ParameterNode> Parameters { get; internal set; } = [];
	public bool IsPack { get; internal set; }
}

public sealed record SplicedParameter(string Name, ImmutableArray<Token> Keywords = default, bool IsValue = false);
public sealed record SpliceExpansion(ImmutableArray<SplicedParameter> Parameters, string? Error, bool IsPack = false);

public sealed class SplicedTypeNode(SpliceGroup group, int index) : ITypeNode
{
	public SpliceGroup Group { get; } = group;
	public int Index { get; } = index;
	public bool IsValueType { get; init; }
	public SourceLocation SourceLocation => Group.SourceLocation;
}