using System.Collections.Immutable;
using Celvi.Compiler.Linking;
using Celvi.Compiler.Projects;
using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Collections;
using Celvi.Core.Lowering;
using Celvi.Core.Pipeline;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Compiler.Building;

public sealed partial class Builder
{
	private sealed record ProjectBuild(ProjectInfo Project, ImmutableArray<AssemblyInfo> Dependencies)
	{
		public required bool IsEntry { get; init; }
		public required ProjectOutputType OutputType { get; init; }
		public required ImmutableArray<AssemblyInfo> AllDependencies { get; init; }
		public required OrderedTable<string, List<AssemblyInfo>> Providers { get; init; }
		public required IReadOnlyList<AssemblyInfo> Contained { get; init; }
		
		public bool IsReferenceable =>
			!IsEntry && Project.Project.Referenceable == true && OutputType.IsExecutable();
	}
	
	private async Task<AssemblyInfo> BuildProject(ProjectInfo project, ImmutableArray<ProjectInfo> references,
		TypePool typePool, IEnumerable<AssemblyInfo> dependencies, SystemLinkPreference linkPreference,
		CancellationToken ct)
	{
		var build = PlanBuild(project, [..dependencies]);
		var entryPointName = build.IsEntry ? options.Entry
			: build.OutputType.IsExecutable() ? SignatureCollector.MainName
			: null;
		
		var flags = CreateFlags(project.Project);
		var (files, projectImports, parseDiagnostics, inactiveCode) =
			await ProcessProject(project, references, flags, ct);
		
		ImmutableArray<ImportExpression> ownPrelude = options.ChecksOnly
			? [..await ParseImportList(project, nameof(CelviProject.Prelude), flags, new DiagnosticList(), ct)]
			: [];
		
		if (files.Length == 0)
			return FinishEmptyProject(build, parseDiagnostics, entryPointName);
		
		var compiled = Compilation.Compile(new()
		{
			AssemblyName = GetIdentity(project),
			Files = files,
			TypePool = typePool,
			PointerBitSize = options.Target.PointerBitSize,
			NamingRules = NamingRules.Create(project.Project.Naming),
			LintLevels = project.Project.LintLevels,
			ParseDiagnostics = parseDiagnostics,
			EntryPointName = entryPointName,
			QualifiesEntryPoint = build.IsEntry,
			ProjectImports = projectImports,
			OwnPrelude = ownPrelude,
			Dependencies = [..build.Dependencies.Select(static dependency => dependency.AssemblySymbol)],
			ReachableDependencies = [..build.AllDependencies.Select(static dependency => dependency.AssemblySymbol)],
			Aliases = FindAliases(project, build.Dependencies),
			ModelPath = options.ChecksOnly ? project.FilePath : null,
			EditedFile = files.FirstOrDefault(file => IsEdited(file.FullPath)),
			EditedFileResolved = editedFile?.Resolved,
			Probe = probe
		}, ct);
		
		var plainNames = GetPlainNames(compiled.Symbol);
		var weakDefinitions = FindWeakDefinitions(build, compiled.Symbol);
		ReportLibraryProblems(build, compiled, plainNames, weakDefinitions);
		
		var checkedAssembly = new AssemblyInfo(compiled.Symbol, build.OutputType, null, false)
		{
			PlainNames = plainNames,
			ContainedLibraries = [..build.Contained.Select(static library => library.Name)]
		};
		
		if (!compiled.IsComplete)
			return checkedAssembly with { Succeeded = true };
		
		if (options.Verbose)
			foreach (var module in compiled.LoweredModules)
				output.WriteLine(LoweredModulePrinter.Print(module));
		
		_projects.Add(new(project.FilePath,
			[..compiled.Diagnostics.Where(diagnostic => !IsBundled(project) || IsError(diagnostic))], compiled.Files)
		{
			Models = compiled.Models,
			InactiveCode = [..inactiveCode, ..files.SelectMany(static file => file.UnusedBranches)],
			Documentation = compiled.Symbol.Documentation,
			IsBundled = IsBundled(project)
		});
		
		if (ReportErrors(project, [compiled.Diagnostics]))
			return checkedAssembly;
		
		Report(project, compiled.Diagnostics);
		checkedAssembly = checkedAssembly with
		{
			Directory = project.Directory,
			ProjectPath = project.FilePath,
			Dependencies = build.Dependencies
		};
		
		if (options.ChecksOnly || !generatesCode)
			return checkedAssembly with { Succeeded = true };
		
		return await GenerateAsync(build, compiled, typePool, checkedAssembly,
			FindWeakFallbacks(build, plainNames, weakDefinitions), linkPreference, ct);
	}
	
	private ProjectBuild PlanBuild(ProjectInfo project, ImmutableArray<AssemblyInfo> dependencies)
	{
		var isEntry = options.Entry is not null && project.FilePath == entryProjectPath;
		var outputType = isEntry ? ProjectOutputType.Executable : project.Project.OutputType;
		var allDependencies = CollectDependencies(dependencies);
		var providers = FindProviders(allDependencies);
		return new(project, dependencies)
		{
			IsEntry = isEntry,
			OutputType = outputType,
			AllDependencies = allDependencies,
			Providers = providers,
			Contained = outputType == ProjectOutputType.StaticLibrary
				? []
				:
				[
					..allDependencies.Where(dependency => dependency.OutputType == ProjectOutputType.StaticLibrary &&
					                                      !providers.ContainsKey(dependency.Name))
				]
		};
	}
	
	private AssemblyInfo FinishEmptyProject(ProjectBuild build, DiagnosticList diagnostics, string? entryPointName)
	{
		var empty = new AssemblyInfo(new(GetIdentity(build.Project), SymbolTable.Empty, SignatureTable.Empty, null),
			build.OutputType, null, false);
		
		if (ReportErrors(build.Project, [diagnostics]))
			return empty;
		
		if (!build.OutputType.IsExecutable())
			return empty with { Succeeded = true };
		
		Report(build.Project, [
			new(DiagnosticSeverity.Error, SourceLocation.None, $"The program has no '{entryPointName}' function")
		]);
		
		return empty;
	}
	
	private static List<IGrouping<string, (FunctionInfo Info, string Owner)>> FindWeakDefinitions(ProjectBuild build,
		AssemblySymbol assembly) => build.Contained
		.SelectMany(static library => GetWeakDefinitions(library.AssemblySymbol)
			.Select(info => (Info: info, Owner: library.Name)))
		.Concat(GetWeakDefinitions(assembly).Select(info => (Info: info, Owner: build.Project.Name)))
		.GroupBy(static pair => pair.Info.Symbol.ExternalName!)
		.ToList();
	
	private static ImmutableArray<FunctionInfo> FindWeakFallbacks(ProjectBuild build, ImmutableArray<string> plainNames,
		List<IGrouping<string, (FunctionInfo Info, string Owner)>> weakDefinitions)
	{
		if (build.OutputType == ProjectOutputType.StaticLibrary)
			return [];
		
		HashSet<string> definedNames =
			[..plainNames, ..build.AllDependencies.SelectMany(static library => library.PlainNames)];
		
		return
		[
			..weakDefinitions.Where(sameName => !definedNames.Contains(sameName.Key))
				.Select(static sameName => sameName.First().Info)
		];
	}
	
	private void ReportLibraryProblems(ProjectBuild build, CompiledAssembly compiled, ImmutableArray<string> plainNames,
		List<IGrouping<string, (FunctionInfo Info, string Owner)>> weakDefinitions)
	{
		var isLinked = build.OutputType != ProjectOutputType.StaticLibrary;
		var duplicated = build.Providers
			.Where(pair => isLinked && pair.Value.Count > 1)
			.Select(static pair =>
				$"'{pair.Key}' is linked into {DescribeProjects([..pair.Value.Select(static p => p.Name)])}");
		
		var aliasConflicts = compiled.Modules.AliasConflicts
			.Select(static alias => $"'{alias}' names a project reference and a module");
		
		var plainNameConflicts = build.Contained
			.SelectMany(static library => library.PlainNames.Select(name => (Name: name, Owner: library.Name)))
			.Concat(plainNames.Select(name => (Name: name, Owner: build.Project.Name)))
			.GroupBy(static pair => pair.Name)
			.Where(static sameName => sameName.Count() > 1)
			.Select(static sameName =>
				$"'{sameName.Key}' is defined by {DescribeProjects([..sameName.Select(static pair => pair.Owner)])}");
		
		var weakConflicts = weakDefinitions
			.Where(sameName => isLinked && sameName.Select(static pair => pair.Owner).Distinct().Count() > 1)
			.Select(static sameName => $"'{sameName.Key}' has weak definitions in " +
			                           DescribeProjects([..sameName.Select(static pair => pair.Owner).Distinct()]));
		
		foreach (var problem in duplicated.Concat(aliasConflicts).Concat(plainNameConflicts).Concat(weakConflicts))
		{
			AddProblem(ProjectDiagnostic.In(build.Project.FilePath, problem));
			generatesCode = false;
		}
	}
	
	private bool ReportErrors(ProjectInfo project, List<DiagnosticList> diagnostics)
	{
		if (diagnostics.All(static list => list.ErrorCount == 0))
			return false;
		
		Report(project, diagnostics.SelectMany(static list => list));
		return true;
	}
	
	private void Report(ProjectInfo project, IEnumerable<Diagnostic> diagnostics)
	{
		if (!IsBundled(project))
			output.Report(diagnostics);
		else
			_standardLibraryErrors.AddRange(diagnostics.Where(IsError));
	}
	
	private static bool IsError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error;
}