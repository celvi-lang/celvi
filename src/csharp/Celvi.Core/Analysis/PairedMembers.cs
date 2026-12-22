using System.Collections.Immutable;
using Celvi.Core.Binding;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Analysis;

public sealed record PairedMember
(
	LocalMember Local,
	MetadataLoop Source,
	MovePath Current,
	MovePath Visited,
	List<MovePath> Copies,
	bool IsCovered
);

public sealed class PairedMembers
(
	ImmutableArray<PairedMember> members,
	HashSet<MetadataLoop> loops,
	TypePool? typePool
)
{
	public static PairedMembers Empty { get; } = new([], [], null);
	
	public void Enter(InitState state)
	{
		foreach (var member in members)
		{
			Clear(state, member);
			if (!loops.Contains(member.Source))
				state.Assign(member.Current, SummarizeNext(state, member));
		}
	}
	
	public void Follow(InitState state, MetadataLoopInstruction instruction)
	{
		foreach (var member in members)
		{
			if (instruction.Step == MetadataLoopStep.SkipItem
				    ? instruction.Loop.Pairing is not var (local, source, _) || local != member.Local ||
				      source != member.Source
				    : instruction.Loop != member.Source)
				continue;
			
			switch (instruction.Step)
			{
				case MetadataLoopStep.Settle:
					Settle(state, member);
					break;
				
				case MetadataLoopStep.BeginItem:
					state.Assign(member.Current, SummarizeNext(state, member));
					break;
				
				case MetadataLoopStep.SkipItem:
					state.Assign(member.Current, PathSummary.None);
					break;
				
				case MetadataLoopStep.EndItem:
					state.Assign(member.Visited, Merge(state, member.Visited, member.Current).Mix());
					state.Assign(member.Current, PathSummary.None);
					break;
				
				case MetadataLoopStep.Finish when member.IsCovered:
					Finish(state, member);
					break;
				
				default:
					Settle(state, member);
					break;
			}
		}
	}
	
	public void Update(InitState state, MemoryEvent memoryEvent, MovePaths paths, Action transfer)
	{
		if (members.IsEmpty)
		{
			transfer();
			return;
		}
		
		var idle = members.SelectMany(static member => new[] { member.Current, member.Visited })
			.Where(path => !IsActive(state, path))
			.ToList();
		
		transfer();
		foreach (var path in idle)
			state.Assign(path, PathSummary.None);
		
		var place = memoryEvent switch
		{
			WriteEvent e => e.Place,
			AccessEvent { Kind: AccessKind.Move or AccessKind.Address } e => e.Place,
			_ => null
		};
		
		if (place is not null && paths.FindPrefix(place).Path is { } changed)
			Spread(state, changed);
	}
	
	public InitState View(InitState state, Place? place, MovePaths paths) =>
		place is not null && paths.FindPrefix(place).Path is { } path &&
		members.Any(member => IsWithin(path, member.Current))
			? state
			: View(state);
	
	public InitState View(InitState state)
	{
		if (!members.Any(member => IsActive(state, member.Current) || IsActive(state, member.Visited)))
			return state;
		
		var settled = state.Copy();
		foreach (var member in members)
		{
			foreach (var copy in member.Copies)
				settled.Assign(copy, Merge(settled, copy, member.Current, member.Visited));
		}
		
		foreach (var member in members)
			Clear(settled, member);
		
		return settled;
	}
	
	public MovePath? FindFlagSource(MovePath path) => members
		.Where(member => IsWithin(path, member.Current))
		.Select(static member => member.Copies is [var only] ? only : null)
		.FirstOrDefault();
	
	private void Settle(InitState state, PairedMember member)
	{
		if (IsActive(state, member.Current) || IsActive(state, member.Visited))
		{
			foreach (var copy in member.Copies)
				state.Assign(copy, Merge(state, copy, member.Current, member.Visited));
		}
		
		Clear(state, member);
		foreach (var copy in member.Copies)
			Spread(state, copy);
	}
	
	private void Finish(InitState state, PairedMember member)
	{
		var visited = state.Summarize(member.Visited);
		var result = visited.State == PathState.None ? new(PathState.Initialized, []) : visited;
		foreach (var copy in member.Copies)
			state.Assign(copy, result);
		
		Clear(state, member);
		foreach (var copy in member.Copies)
			Spread(state, copy);
	}
	
	private PathSummary SummarizeNext(InitState state, PairedMember member)
	{
		var others = members.Where(other => other != member && SharesCopies(other, member))
			.SelectMany(static other => new[] { other.Current, other.Visited })
			.Where(path => IsActive(state, path))
			.ToList();
		
		if (others.Count == 0 && member.Copies is [var only])
			return state.Summarize(only);
		
		var paths = member.Copies.Concat(others).ToLookup(path => typePool!.NeedsDrop(path.Type));
		var dropped = PathSummary.Merge(paths[true].Select(state.Summarize));
		var rest = PathSummary.Merge(paths[false].Select(state.Summarize));
		return (rest.State == PathState.Initialized && dropped.State != PathState.None
			? dropped
			: PathSummary.Merge([dropped, rest])).Mix();
	}
	
	private void Spread(InitState state, MovePath changed)
	{
		foreach (var member in members)
		{
			if (IsWithin(changed, member.Current))
			{
				foreach (var other in members.Where(other => other != member && SharesCopies(other, member)))
					Weaken(state, other, member.Current);
				
				continue;
			}
			
			if (member.Copies.Find(copy => IsWithin(changed, copy)) is { } changedCopy)
				Weaken(state, member, changedCopy);
		}
	}
	
	private static void Weaken(InitState state, PairedMember member, MovePath source)
	{
		foreach (var path in new[] { member.Current, member.Visited }.Where(path => IsActive(state, path)))
			state.Assign(path, Merge(state, path, source));
	}
	
	private static PathSummary Merge(InitState state, params MovePath[] paths) =>
		PathSummary.Merge(paths.Select(state.Summarize));
	
	private static void Clear(InitState state, PairedMember member)
	{
		state.Assign(member.Current, PathSummary.None);
		state.Assign(member.Visited, PathSummary.None);
	}
	
	private static bool SharesCopies(PairedMember first, PairedMember second) =>
		first.Copies.Intersect(second.Copies).Any();
	
	private static bool IsActive(InitState state, MovePath path) => state.GetOwnState(path) != PathState.None;
	
	private static bool IsWithin(MovePath path, MovePath outer) => path.Index >= outer.Index && path.Index < outer.End;
}
