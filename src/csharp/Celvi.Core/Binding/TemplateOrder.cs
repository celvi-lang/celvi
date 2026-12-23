using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed record TemplateExpansion
(
	IDeclarationNode Owner,
	TemplateTable Table,
	IReadOnlyDictionary<TemplateNode, HashSet<IDeclarationNode>> Reads,
	bool IsSettled
);

public sealed class TemplateOrder(List<IDeclarationNode> owners, TemplateTable table)
{
	private readonly HashSet<IDeclarationNode> _finished = new(ReferenceEqualityComparer.Instance);
	
	private readonly HashSet<IDeclarationNode> _outdated = new(ReferenceEqualityComparer.Instance);
	
	private readonly Dictionary<TemplateNode, HashSet<IDeclarationNode>> _reads = [];
	
	private readonly Dictionary<IDeclarationNode, List<Diagnostic>> _diagnostics =
		new(ReferenceEqualityComparer.Instance);
	
	private bool isCyclic;
	
	public IReadOnlyList<IDeclarationNode> TakeNext()
	{
		var unfinished = owners.Where(owner => !_finished.Contains(owner)).ToList();
		foreach (var owner in unfinished)
			Resolver.ResetTemplates(owner);
		
		var ready = unfinished.Where(IsReady).ToList();
		if (ready.Count == 0)
			ready = unfinished.Where(_outdated.Contains).ToList();
		
		isCyclic = ready.Count == 0;
		return isCyclic ? ReportCycles(unfinished) : ready;
	}
	
	public void Add(IReadOnlyList<TemplateExpansion> expansions)
	{
		foreach (var (template, reads) in expansions.SelectMany(static expansion => expansion.Reads))
			_reads[template] = reads;
		
		_outdated.ExceptWith(expansions.Select(static expansion => expansion.Owner));
		var ready = expansions.Where(expansion => isCyclic || IsReady(expansion.Owner)).ToList();
		var settled = ready.Where(static expansion => expansion.IsSettled).ToList();
		foreach (var expansion in isCyclic || settled.Count == 0 ? ready : settled)
			Finish(expansion);
		
		var finished = expansions.Select(static expansion => expansion.Owner).Where(_finished.Contains).ToList();
		_outdated.UnionWith(owners.Where(owner => GetReads(owner).Any(finished.Contains)));
	}
	
	public void ReportDiagnostics() =>
		table.Diagnostics.AddRange(owners.SelectMany(owner => _diagnostics.GetValueOrDefault(owner) ?? []));
	
	private bool IsReady(IDeclarationNode owner) => GetReads(owner).All(_finished.Contains);
	
	private IEnumerable<IDeclarationNode> GetReads(IDeclarationNode owner) =>
		Resolver.GetWrittenTemplates(owner).SelectMany(GetReads);
	
	private IEnumerable<IDeclarationNode> GetReads(TemplateNode template) => _reads.GetValueOrDefault(template) ?? [];
	
	private void Finish(TemplateExpansion expansion)
	{
		_finished.Add(expansion.Owner);
		_diagnostics[expansion.Owner] = [..expansion.Table.Diagnostics];
		expansion.Table.Diagnostics.Clear();
		table.Merge(expansion.Table);
		if (expansion.Owner is FileNode file)
			owners.AddRange(file.Declarations.Where(expansion.Table.Identities.ContainsKey));
	}
	
	private List<IDeclarationNode> ReportCycles(List<IDeclarationNode> unfinished)
	{
		var cyclic = unfinished.Where(owner => Reaches(owner, owner)).ToList();
		foreach (var template in cyclic.SelectMany(owner => Resolver.GetWrittenTemplates(owner)
				         .Where(template => GetReads(template).Any(read => read == owner || Reaches(read, owner))))
			         .OrderBy(static template => template.FullPath, StringComparer.Ordinal)
			         .ThenBy(static template => template.Start))
			table.Diagnostics.Add(new(DiagnosticSeverity.Error, template.Keyword.SourceLocation,
				Resolver.DependsOnThemselves));
		
		return cyclic;
	}
	
	private bool Reaches(IDeclarationNode from, IDeclarationNode target)
	{
		var seen = new HashSet<IDeclarationNode>(ReferenceEqualityComparer.Instance);
		var pending = new Stack<IDeclarationNode>(GetReads(from));
		while (pending.TryPop(out var current))
		{
			if (current == target)
				return true;
			
			if (_finished.Contains(current) || !seen.Add(current))
				continue;
			
			foreach (var next in GetReads(current))
				pending.Push(next);
		}
		
		return false;
	}
}