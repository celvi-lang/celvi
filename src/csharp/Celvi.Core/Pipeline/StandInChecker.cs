using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Pipeline;

internal sealed class StandInChecker
{
	private readonly CompilationInput _input;
	private readonly StateSnapshot? _untouched;
	
	public StandInChecker(CompilationInput input)
	{
		_input = input;
		var owners = input.Files.SelectMany(static file => file.WrittenDeclarations.Prepend(file))
			.Where(Resolver.HasTemplates).ToList();
		
		owners.ForEach(Resolver.ResetTemplates);
		_untouched = owners.Count == 0 ? null : input.TypePool.CreateSnapshot();
	}
	
	public void Check(TemplateTable table, IReadOnlyList<IDeclarationNode> owners)
	{
		if (table.StandIns.Values.All(static templates => templates.Count == 0))
			return;
		
		var finished = _input.TypePool.CreateSnapshot();
		_untouched!.Restore();
		var restores = owners.Concat(_input.Files).Select(Resolver.PreserveMembers).ToList();
		var standIns = new TemplateTable();
		standIns.Merge(table);
		var roots = Resolver.AddStandIns(standIns);
		var phases = new Phases(_input, standIns);
		phases.Declare(false);
		List<ResolvedFileNode> files =
		[
			.._input.Files.Where(file => roots.Values.Any(root => root.FullPath == file.FullPath))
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
			
			table.Diagnostics.Add(diagnostic);
			table.Failed.Add(template);
		}
		
		table.Diagnostics.AddRange(phases.Resolver.FindUnreportedHeaders([..table.Diagnostics]));
		finished.Restore();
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
		foreach (var member in declaration.OwnedDeclarations)
			AddOwned(member, template, owned);
	}
}