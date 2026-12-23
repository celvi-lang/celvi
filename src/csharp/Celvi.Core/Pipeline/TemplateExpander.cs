using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Pipeline;

internal sealed class TemplateExpander(CompilationInput input)
{
	private readonly TemplateTable _table = new();
	
	private readonly List<IDeclarationNode> _owners =
	[
		..input.Files.Where(Resolver.HasTemplates),
		..input.Files.SelectMany(static file => file.WrittenDeclarations).Where(Resolver.HasTemplates)
	];
	
	public TemplateTable Expand()
	{
		var order = new TemplateOrder(_owners, _table);
		while (order.TakeNext() is { Count: > 0 } next)
			order.Add(ExpandOnce(next));
		
		order.ReportDiagnostics();
		if (_table.StandIns.Values.Any(static templates => templates.Count > 0))
			CheckStandIns();
		
		return _table;
	}
	
	private List<TemplateExpansion> ExpandOnce(IReadOnlyList<IDeclarationNode> expanded)
	{
		var snapshot = input.TypePool.CreateSnapshot();
		input.TypePool.Reads = new();
		var phases = new Phases(input, _table, new());
		phases.Declare();
		
		var expander = phases.Resolver;
		expander.Diagnostics.Gate = null;
		List<TemplateExpansion> expansions = [..expanded.Select(owner => expander.ExpandOwner(owner, _owners))];
		expander.AddNewForms();
		snapshot.Restore();
		return expansions;
	}
	
	private void CheckStandIns()
	{
		var restores = _owners.Select(Resolver.PreserveMembers).ToList();
		var standIns = new TemplateTable();
		standIns.Merge(_table);
		foreach (var declaration in _table.StandInDeclarations)
			standIns.StandInDeclarations.Add(declaration);
		
		var roots = Resolver.AddStandIns(standIns);
		var snapshot = input.TypePool.CreateSnapshot();
		var phases = new Phases(input, standIns, standIns);
		phases.Declare();
		List<ResolvedFileNode> files =
		[
			..input.Files.Where(file => roots.Values.Any(root => root.FullPath == file.FullPath))
				.Select(phases.Resolve)
		];
		
		var typeChecker = phases.CheckTypes(files);
		var lowered = phases.Lower(files, typeChecker.FunctionValues);
		var owned = FindOwned(roots);
		var flow = phases.AnalyzeFlow(
		[
			..lowered
				.SelectMany(static module => module.Files)
				.SelectMany(static file => file.Functions)
				.Where(function => owned.ContainsKey(function.Info.Symbol.Syntax))
		]);
		
		foreach (var diagnostic in phases.Signatures.Diagnostics.Concat(phases.Resolver.Diagnostics)
			         .Concat(typeChecker.Diagnostics).Concat(flow.Diagnostics))
		{
			if (diagnostic.Severity != DiagnosticSeverity.Error ||
			    (phases.Containment.FindPart(diagnostic) ?? phases.Containment.FindOwner(diagnostic) ??
				    flow.Owners.GetValueOrDefault(diagnostic)) is not { } owner ||
			    !owned.TryGetValue(owner, out var template))
				continue;
			
			_table.Diagnostics.Add(diagnostic);
			_table.Failed.Add(template);
		}
		
		_table.Diagnostics.AddRange(phases.Resolver.FindUnreportedHeaders([.._table.Diagnostics]));
		snapshot.Restore();
		foreach (var restore in restores)
			restore();
	}
	
	private static Dictionary<object, TemplateNode> FindOwned(IReadOnlyDictionary<object, TemplateNode> roots)
	{
		var owned = new Dictionary<object, TemplateNode>(ReferenceEqualityComparer.Instance);
		foreach (var (root, template) in roots)
		{
			if (root is IDeclarationNode declaration)
				AddOwned(declaration, template, owned);
			else
				owned[root] = template;
		}
		
		return owned;
	}
	
	private static void AddOwned(IDeclarationNode declaration, TemplateNode template,
		Dictionary<object, TemplateNode> owned)
	{
		owned[declaration] = template;
		IEnumerable<IDeclarationNode> nested = declaration switch
		{
			RecordNode record => [..record.Members, ..record.Forms],
			EnumNode enumNode => enumNode.Members,
			TraitNode trait => [..trait.Members, ..trait.Forms],
			ImplNode impl => [..impl.Members, ..impl.Forms],
			PropertyNode property => property.Accessors,
			_ => []
		};
		
		foreach (var member in nested)
			AddOwned(member, template, owned);
	}
}