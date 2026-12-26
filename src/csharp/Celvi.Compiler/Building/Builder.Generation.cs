using System.Collections.Immutable;
using Celvi.Compiler.Linking;
using Celvi.Compiler.Projects;
using Celvi.Core.Binding;
using Celvi.Core.CodeGen;
using Celvi.Core.Collections;
using Celvi.Core.Instantiation;
using Celvi.Core.Lowering;
using Celvi.Core.Pipeline;
using Celvi.Core.Symbols;

namespace Celvi.Compiler.Building;

public sealed partial class Builder
{
	private sealed class GeneratedCode
	{
		public List<string> ObjectFiles { get; } = [];
		public OrderedSet<ExternalLibrary> ExternalLibraries { get; } = [];
		public OrderedSet<string> ImportedFunctions { get; } = [];
		public OrderedSet<string> ImportedGlobals { get; } = [];
		public string? Bitcode { get; set; }
	}
	
	private async Task<AssemblyInfo> GenerateAsync(ProjectBuild build, CompiledAssembly compiled, TypePool typePool,
		AssemblyInfo checkedAssembly, ImmutableArray<FunctionInfo> weakFallbacks, SystemLinkPreference linkPreference,
		CancellationToken ct)
	{
		var project = build.Project;
		var config = CreateCodeGenConfig(build);
		var genericFunctions = compiled.GenericFunctions;
		var exports = new ExportSurface(compiled.Symbol, typePool, genericFunctions).Symbols;
		var program = Instantiator.Run(compiled,
			[..genericFunctions, ..build.AllDependencies.SelectMany(static d => d.GenericFunctions)], typePool, exports,
			options.Target.PointerBitSize);
		
		if (ReportErrors(project,
			    [program.Diagnostics, new(typePool.TakeInstanceErrors()), new(compiled.LayoutCycles)]))
			return checkedAssembly;
		
		if (options.Verbose)
			foreach (var module in program.Modules)
				output.WriteLine(LoweredModulePrinter.Print(module));
		
		var inputs = CreateCodeGenInputs(build, compiled, exports, weakFallbacks);
		using var codeGenerator = new CodeGenerator(compiled.Symbol, program, typePool, config, compiled.Modules,
			inputs);
		
		var generated = Generate(codeGenerator);
		if (ReportErrors(project, [new(typePool.TakeInstanceErrors()), new(compiled.LayoutCycles)]) ||
		    generated is null)
			return checkedAssembly;
		
		var ownLibraries = FindOwnLibraries(build, compiled.Symbol, generated);
		
		var outputDir = build.IsEntry ? GetEntryDirectory(project) : Path.Combine(GetOutputDirectory(project), "bin");
		if (await LinkAsync(build, compiled.Symbol, codeGenerator, config, generated, ownLibraries, outputDir,
			    linkPreference, ct) is not var (outputPath, debugSymbols))
			return checkedAssembly;
		
		if (build.OutputType.IsExecutable() && !CopyProgramFiles(build, ownLibraries, outputDir))
			return checkedAssembly;
		
		if (!_outputDirectories.ContainsKey(project.FilePath))
			output.ReportOutput(project.Name, outputPath);
		
		return new(compiled.Symbol, build.IsReferenceable ? ProjectOutputType.SharedLibrary : build.OutputType,
			outputPath, true)
		{
			Directory = checkedAssembly.Directory,
			ProjectPath = checkedAssembly.ProjectPath,
			Dependencies = checkedAssembly.Dependencies,
			PlainNames = checkedAssembly.PlainNames,
			ContainedLibraries = checkedAssembly.ContainedLibraries,
			Content = [..project.Project.Content ?? []],
			GenericFunctions = genericFunctions,
			Checks = config.Checks,
			HasStaticDrops = codeGenerator.HasStaticDrops,
			Exports = exports,
			ExportNames = codeGenerator.ExportNames,
			DebugSymbols = debugSymbols,
			Bitcode = generated.Bitcode,
			LibraryFiles = ownLibraries,
			ImportedFunctions = generated.ImportedFunctions,
			ImportedGlobals = generated.ImportedGlobals
		};
	}
	
	private ImmutableArray<string> FindOwnLibraries(ProjectBuild build, AssemblySymbol assembly,
		GeneratedCode generated) =>
	[
		..generated.ExternalLibraries
			.Select(library => ResolveLibrary(library.Origin,
				FindDeclaringDirectory(library.Declaration, assembly, build.Project.Directory, build.AllDependencies),
				options.Target))
			.ToOrderedSet()
	];
	
	private string GetObjectDirectory(ProjectBuild build) => Path.Combine(
		build.IsEntry ? GetEntryDirectory(build.Project) : GetOutputDirectory(build.Project), "obj");
	
	private CodeGenConfig CreateCodeGenConfig(ProjectBuild build)
	{
		var project = build.Project;
		var target = options.Target;
		var isStatic = build.OutputType == ProjectOutputType.StaticLibrary;
		var outputConfig = new OutputConfig(GetObjectDirectory(build), project.Name, options.EmitsIr,
			options.EmitsAssembly);
		
		var targetConfig = new TargetConfig(target.ToLlvm(), target.ToSystem(), target.ToArchitecture(),
			Features: target.ToLlvmFeatures());
		
		return new(outputConfig, targetConfig, options.OptimizeMode)
		{
			Checks = new(BuildFlags.ChecksBounds(project.Project),
				BuildFlags.ChecksOverflow(project.Project, options.OptimizeMode)),
			DebugInfo = project.Project.DebugInfo ?? true,
			ExportsSymbols = !isStatic,
			WritesBitcode = isStatic && options.OptimizeMode == OptimizeMode.Release,
			StartFunction = build.IsReferenceable ? Mangling.MangleStart(GetIdentity(project)) : null
		};
	}
	
	private static CodeGenInputs CreateCodeGenInputs(ProjectBuild build, CompiledAssembly compiled,
		IReadOnlySet<Symbol> exports, ImmutableArray<FunctionInfo> weakFallbacks)
	{
		var allDependencies = build.AllDependencies;
		var dropOrder = OrderForDrops(build.Dependencies);
		return new()
		{
			ForeignChecks = allDependencies
				.SelectMany(static d => d.GenericFunctions.Select(f => (f.Info.Symbol, d.Checks)))
				.ToDictionary(static pair => pair.Symbol, static pair => pair.Checks),
			ModuleChecks = allDependencies
				.SelectMany(static d => d.AssemblySymbol.SymbolTable.ModuleSymbols.Values.Select(m => (m, d.Checks)))
				.ToDictionary(static pair => pair.m, static pair => pair.Checks),
			Exports = exports,
			PanicAdapters = compiled.PanicAdapters,
			WeakFallbacks = weakFallbacks,
			StaticLibrarySymbols = allDependencies
				.Where(d => d.OutputType == ProjectOutputType.StaticLibrary && !build.Providers.ContainsKey(d.Name))
				.SelectMany(GetLibrarySymbols)
				.ToHashSet(),
			DynamicAssemblies = allDependencies
				.Where(static d => d.OutputType != ProjectOutputType.StaticLibrary)
				.Select(static d => d.Name)
				.Concat(build.Providers.Keys)
				.ToHashSet(),
			HostedRegistries =
			[
				..build.Contained
					.Where(static library => library.Exports.Any(static symbol => symbol is GlobalSymbol
					{
						ContainingType: NamedTypeSymbol { IsGenericDefinition: true }
					}))
					.Select(static library => library.Name)
					.ToOrderedSet()
			],
			ContainedAssemblies =
			[
				..dropOrder.Where(d => build.Contained.Contains(d) && d.HasStaticDrops).Select(static d => d.Name)
			],
			LoadedAssemblies =
			[
				..dropOrder.Where(static d => d.OutputType != ProjectOutputType.StaticLibrary && d.HasStaticDrops)
					.Select(static d => d.Name)
			],
			ContainedBitcode = [..build.Contained.Select(static library => library.Bitcode).OfType<string>()]
		};
	}
	
	private GeneratedCode? Generate(CodeGenerator codeGenerator)
	{
		var generated = new GeneratedCode();
		var failed = false;
		foreach (var result in codeGenerator.Generate())
		{
			if (!result.IsSuccess)
			{
				output.WriteLine($"Error: {result.ErrorMessage}");
				failed = true;
				continue;
			}
			
			generated.ObjectFiles.Add(result.OutputPath!);
			generated.Bitcode ??= result.BitcodePath;
			generated.ExternalLibraries.UnionWith(result.ExternalLibraries);
			generated.ImportedFunctions.UnionWith(result.ImportedFunctions);
			generated.ImportedGlobals.UnionWith(result.ImportedGlobals);
		}
		
		return failed ? null : generated;
	}
	
	private async Task<(string OutputPath, string? DebugSymbols)?> LinkAsync(ProjectBuild build,
		AssemblySymbol assembly, CodeGenerator codeGenerator, CodeGenConfig config, GeneratedCode generated,
		ImmutableArray<string> ownLibraries, string outputDir, SystemLinkPreference linkPreference,
		CancellationToken ct)
	{
		var project = build.Project;
		var target = options.Target;
		var outputBaseName = GetOutputBaseName(project);
		var outputPath = Path.Combine(outputDir, GetOutputFileName(outputBaseName, target, build.OutputType));
		if (project.FilePath == programProjectPath)
			programPath = outputPath;
		
		if (!Directory.Exists(outputDir))
			Directory.CreateDirectory(outputDir);
		
		string? moduleDefinition = null;
		var reexports = build.Contained.SelectMany(static library => library.ExportNames).ToOrderedSet();
		if (reexports.Count > 0 && !target.IsElf)
		{
			moduleDefinition = Path.Combine(GetObjectDirectory(build), $"{project.Name}.def");
			await File.WriteAllLinesAsync(moduleDefinition,
				["EXPORTS", ..reexports.Select(static name => $"\t\"{name.Name}\"{(name.IsData ? " DATA" : "")}")], ct);
		}
		
		var libFiles = build.OutputType == ProjectOutputType.StaticLibrary
			? []
			: ownLibraries
				.Concat(build.Contained.SelectMany(static library => library.LibraryFiles))
				.Concat(build.AllDependencies
					.Where(d => d.OutputType != ProjectOutputType.StaticLibrary ||
					            !build.Providers.ContainsKey(d.Name) && d.Bitcode is null)
					.Select(d => target.IsElf ? d.OutputPath : Path.ChangeExtension(d.OutputPath, ".lib")))
				.WhereNot(string.IsNullOrEmpty)
				.ToOrderedSet();
		
		var linkedType = build.IsReferenceable ? ProjectOutputType.SharedLibrary : build.OutputType;
		var linkedPath = Path.Combine(outputDir, GetOutputFileName(outputBaseName, target, linkedType));
		var linker = new Linker(Installation.ToolsDirectory, options.Verbose ? output.WriteLine : null);
		var request = new LinkRequest(linkedType, generated.ObjectFiles, linkedPath, libFiles!)
		{
			LinkPreference = linkPreference,
			DebugInfo = config.DebugInfo,
			Natvis = config.DebugInfo && target.Os == TargetTriple.OsTypes.Windows
				? WriteNatvis(GetObjectDirectory(build))
				: null,
			OptimizeMode = options.OptimizeMode,
			ModuleDefinition = moduleDefinition,
			KeptSymbols = target.IsElf ? [..reexports.Select(static name => name.Name)] : [],
			WideEntry = codeGenerator.UsesWideEntry,
			ForcedSymbols =
			[
				..generated.ImportedFunctions
					.Concat(build.Contained.SelectMany(static library => library.ImportedFunctions))
					.Concat(FindStaticGlobals(
						generated.ImportedGlobals
							.Concat(build.Contained.SelectMany(static library => library.ImportedGlobals)),
						libFiles,
						target))
					.ToOrderedSet()
			]
		};
		
		var toolchain = Toolchain.FromTargetTriple(target);
		if (linker.FindMissingLinker(request, toolchain) is { } missing)
		{
			output.WriteLine($"{project.FilePath}: Cannot find the linker '{missing}'");
			return null;
		}
		
		var (exitCode, errors) = await linker.LinkAsync(request, toolchain);
		if (exitCode != 0 && DescribeLinkErrors(errors, [
			    (assembly, project.Directory), ..build.Contained
				    .Select(static library => (library.AssemblySymbol, library.Directory!))
		    ], target, toolchain) is { } described)
		{
			ReportErrors(project, [described]);
			return null;
		}
		
		if (exitCode != 0)
			output.WriteError(errors);
		
		if (options.Verbose || exitCode != 0)
			output.WriteLine($"Linker finished with exit code {exitCode}");
		
		if (exitCode != 0)
			return null;
		
		if (!build.IsReferenceable)
			return (outputPath, toolchain.GetDebugSymbolsPath(request));
		
		return await LinkLauncherAsync(build, codeGenerator, config, linker, toolchain, linkedPath, outputPath,
			linkPreference)
			? (linkedPath, null)
			: null;
	}
	
	private async Task<bool> LinkLauncherAsync(ProjectBuild build, CodeGenerator codeGenerator, CodeGenConfig config,
		Linker linker, Toolchain toolchain, string linkedPath, string outputPath, SystemLinkPreference linkPreference)
	{
		var launcher = codeGenerator.GenerateLauncher(config.StartFunction!);
		if (!launcher.IsSuccess)
		{
			output.WriteLine($"Error: {launcher.ErrorMessage}");
			return false;
		}
		
		var request = new LinkRequest(build.OutputType, [launcher.OutputPath!], outputPath,
			options.Target.IsElf ? linkedPath : Path.ChangeExtension(linkedPath, ".lib"))
		{
			LinkPreference = linkPreference,
			OptimizeMode = options.OptimizeMode,
			WideEntry = codeGenerator.UsesWideEntry
		};
		
		var (exitCode, errors) = await linker.LinkAsync(request, toolchain);
		if (exitCode == 0)
			return true;
		
		output.WriteError(errors);
		output.WriteLine($"Linker finished with exit code {exitCode}");
		return false;
	}
	
	private bool CopyProgramFiles(ProjectBuild build, ImmutableArray<string> ownLibraries, string outputDir)
	{
		CopySharedLibraries(build.AllDependencies, outputDir);
		var problems = CopyOutputFiles(build.Project, build.AllDependencies,
			ownLibraries.Concat(build.AllDependencies.SelectMany(static dependency => dependency.LibraryFiles)),
			options.Target, outputDir);
		
		foreach (var problem in problems)
			AddProblem(ProjectDiagnostic.In(build.Project.FilePath, problem));
		
		return problems.Count == 0;
	}
}