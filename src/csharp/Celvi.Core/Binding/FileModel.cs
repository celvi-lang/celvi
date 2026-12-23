using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed record FileModel
(
	string Path,
	SemanticModel Model,
	FileNode? Syntax = null,
	Documentation? Documentation = null
);