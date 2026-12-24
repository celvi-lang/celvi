namespace Celvi.Core.Lowering;

public sealed class BasicBlock(string label, ControlFlowGraph owner)
{
	public string Label { get; } = label;
	public ControlFlowGraph Owner { get; } = owner;
	public List<IInstruction> Instructions { get; } = [];
	public IBlockTerminator Terminator { get; private set; } = UndefinedTerminator.Instance;
	
	public void SetTerminatorRaw(IBlockTerminator terminator)
		=> Terminator = terminator;
	
	public void SetTerminator(IBlockTerminator terminator) =>
		Owner.SetTerminator(this, terminator);
	
	public void FillTerminator(IBlockTerminator terminator)
	{
		if (Terminator is UndefinedTerminator)
			Owner.SetTerminator(this, terminator);
	}
	
	public bool HasPredecessor() => Owner.HasPredecessor(this);
	public IReadOnlyList<BasicBlock> GetPredecessors() => Owner.GetPredecessors(this);
}