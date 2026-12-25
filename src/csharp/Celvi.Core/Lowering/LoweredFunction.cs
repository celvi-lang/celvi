using System.Text.RegularExpressions;
using Celvi.Core.Binding;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed record MetadataLoopRegion(MetadataLoop Loop, BasicBlock Head, HashSet<BasicBlock> Blocks);

public sealed record StatementStart
(
	SourceLocation Location,
	BasicBlock Block,
	StatementStart? Parent,
	StatementStart? Previous
);

public enum GeneratedKind
{
	None,
	Drop,
	Adapter,
	Arguments
}

public sealed class LoweredFunction(FunctionInfo info)
{
	public FunctionInfo Info { get; } = info;
	public int RegisterCount { get; private set; }
	public ControlFlowGraph Blocks { get; } = new();
	public List<StatementStart> Statements { get; } = [];
	public SourceLocation ExitLocation { get; set; } = SourceLocation.None;
	public bool IsCheckOnly { get; init; }
	public GeneratedKind Generated { get; init; }
	public List<SourceLocation> SkippedCode { get; } = [];
	public List<SourceLocation> InlinedBodies { get; } = [];
	public List<SourceLocation> InlineReturns { get; } = [];
	public List<MetadataLoopRegion> MetadataLoops { get; } = [];
	
	public BasicBlock AddBlock(string label) => Blocks.Add(new(label, Blocks));
	
	public RegisterValue CreateRegister(Value definition) => new(RegisterCount++, definition);
	
	public bool IsInlined(SourceLocation location) =>
		InlinedBodies.Any(body => Contains(body, location)) && !InlineReturns.Any(value => Contains(value, location));
	
	private static bool Contains(SourceLocation outer, SourceLocation inner) =>
		outer.Source == inner.Source && outer.Range.Contains(inner.Range);
	
	public bool SkipsName(string name) =>
		SkippedCode.Any(code => Regex.IsMatch(code.GetText(), $@"\b{Regex.Escape(name)}\b"));
	
	public void Normalize()
	{
		switch (Blocks.Count)
		{
			case 0:
				AddBlock("entry").SetTerminator(ReturnTerminator.Void);
				break;
			
			default:
			{
				Blocks.RemoveUnreachable();
				IBlockTerminator exit = Info.Signature.ReturnType == NativeSymbols.Void
					? ReturnTerminator.FromValue(null, ExitLocation)
					: new UnreachableTerminator(SourceLocation.None);
				
				foreach (var block in Blocks)
					block.FillTerminator(exit);
				
				break;
			}
		}
	}
}