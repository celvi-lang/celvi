using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Pipeline;

internal sealed class OpenCopyChecker(CompilationInput input, Phases phases, TemplateTable templates)
{
	private readonly Dictionary<object, TemplateNode> _loops = new(ReferenceEqualityComparer.Instance);
	
	public void Check(CancellationToken ct)
	{
		if (templates.OpenRoots.Count == 0)
			return;
		
		var declared = phases.Symbols.DeclarationSymbols;
		var count = declared.Count;
		var containment = phases.Containment;
		var failure = containment.FirstFailure;
		var signatures = phases.Signatures.Diagnostics;
		var bodies = phases.Resolver.Diagnostics;
		var marks = (Signatures: signatures.Mark, Bodies: bodies.Mark);
		var view = new OpenView(templates);
		containment.IsResolving = false;
		var copies = new List<OpenCopy>();
		input.TypePool.CheckOpen(view, null, () =>
		{
			while (phases.Resolver.CreateOpenCopies() is { IsEmpty: false } added)
			{
				copies.AddRange(added);
				phases.Signatures.DeclareOpen(added);
				phases.Resolver.Generate();
			}
			
			phases.Signatures.CheckOpen(copies);
		});
		
		foreach (var copy in copies)
		{
			ct.ThrowIfCancellationRequested();
			foreach (var declaration in copy.Declarations)
				AddLoop(declaration, copy.Loop);
			
			input.TypePool.CheckOpen(view, copy, () =>
			{
				List<OpenCopy> outer = [..copies.Where(other => other.Owner == copy.Owner && other.IsAround(copy))];
				phases.Signatures.ListOpen(copy.Owner, outer, view.Hides);
				CheckBodies(phases.Resolve(copy));
				phases.Signatures.ListOpen(copy.Owner, [], static _ => false);
			});
		}
		
		Keep([..signatures.AddedSince(marks.Signatures), ..bodies.AddedSince(marks.Bodies)]);
		signatures.Rollback(marks.Signatures);
		bodies.Rollback(marks.Bodies);
		containment.FirstFailure = failure;
		input.TypePool.TakeInstanceErrors();
		declared.Truncate(count);
	}
	
	private void AddLoop(object declaration, TemplateNode loop)
	{
		_loops[declaration] = loop;
		foreach (var owned in (declaration as IDeclarationNode)?.OwnedDeclarations ?? [])
			AddLoop(owned, loop);
	}
	
	private void CheckBodies(ResolvedFileNode file)
	{
		phases.Containment.AddDeclarations([file]);
		var typeChecker = phases.CheckTypes([file]);
		var flow = phases.AnalyzeFlow([
			..phases.Lower([file], typeChecker.FunctionValues).SelectMany(static module => module.Files)
				.SelectMany(static lowered => lowered.Functions)
		]);
		
		Keep([..typeChecker.Diagnostics, ..flow.Diagnostics], flow.Owners);
	}
	
	private void Keep(IEnumerable<Diagnostic> diagnostics,
		IReadOnlyDictionary<Diagnostic, IDeclarationNode>? owners = null)
	{
		foreach (var diagnostic in diagnostics)
		{
			if (diagnostic.Severity != DiagnosticSeverity.Error ||
			    (phases.Containment.FindPart(diagnostic) ?? phases.Containment.FindOwner(diagnostic) ??
				    owners?.GetValueOrDefault(diagnostic)) is not { } owner ||
			    !_loops.TryGetValue(owner, out var loop))
				continue;
			
			templates.Diagnostics.Add(diagnostic);
			templates.Failed.Add(loop);
		}
	}
}