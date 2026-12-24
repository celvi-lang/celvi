using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Instantiation;

public sealed partial class FunctionCopier
{
	private List<MetadataLoopRegion> FindOutermostLoops(List<BasicBlock> part, BasicBlock start)
	{
		var loops = _source.MetadataLoops.Where(loop => loop.Head != start && part.Contains(loop.Head)).ToList();
		return [..loops.Where(loop => !loops.Any(other => other != loop && other.Blocks.Contains(loop.Head)))];
	}
	
	private void CopyLoop(MetadataLoopRegion region)
	{
		var (loop, head, blocks) = region;
		var described = MapType(loop.Described);
		if (loop.Kind == MetadataListKind.Fields && described is RecordSymbol { IsUnion: true })
			_diagnostics.Add(new(DiagnosticSeverity.Error, head.Terminator.SourceLocation,
				"Cannot list the fields of unions"));
		
		var found = _typePool.FindItems(loop, described, items);
		var passes = found.Select((_, k) => _copy.AddBlock($"{head.Label}.{k}"))
			.Append(_blocks[((ConditionalBranchTerminator)head.Terminator).FalseTarget])
			.ToList();
		
		_blocks[head].SetTerminator(new BranchTerminator(passes[0], SourceLocation.None));
		var (outerTypes, outerItems) = (types, items);
		for (var k = 0; k < found.Count; k++)
		{
			types = _typePool.ExtendCopy(outerTypes, loop, found[k]);
			items = new(outerItems) { [loop] = found[k] };
			types = _typePool.ActivateIndexed(_source.Info.Symbol, items, types, [])!;
			_blocks[head] = passes[k + 1];
			CopyBlocks(_order.Where(blocks.Contains), head, passes[k], $".{k}");
		}
		
		(types, items) = (outerTypes, outerItems);
	}
}