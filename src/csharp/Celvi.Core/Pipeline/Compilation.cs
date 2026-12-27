using System.Collections.Immutable;
using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Pipeline;

public sealed class Compilation
{
	private readonly CompilationInput _input;
	private readonly NamingChecker _naming;
	private readonly List<DiagnosticList> _diagnostics;
	private readonly TemplateTable _templates = new();
	private readonly Phases _phases;
	private readonly Dictionary<string, List<(Token Name, Symbol Symbol)>> _names = [];
	private readonly Dictionary<FileNode, FileModel> _models = [];
	private readonly Action<Token, Symbol>? _recordName;
	private bool isCheckingOpenCopies;
	
	private Compilation(CompilationInput input, NamingChecker naming)
	{
		_input = input;
		_naming = naming;
		_diagnostics = [input.ParseDiagnostics, new(input.Files.SelectMany(naming.Check))];
		_recordName = input.ModelPath is null ? null : RecordName;
		foreach (var file in input.Files)
			file.UnusedBranches.Clear();
		
		foreach (var owner in input.Files.SelectMany(static file => file.WrittenDeclarations.Prepend(file))
			         .Where(Resolver.HasTemplates))
			Resolver.ResetTemplates(owner);
		
		_phases = new(input, _templates, _recordName, input.Probe);
	}
	
	public static CompiledAssembly Compile(CompilationInput input, CancellationToken ct)
	{
		var compilation = new Compilation(input, new(input.NamingRules));
		var assembly = compilation.Declare();
		if (compilation.Resolve(assembly, ct) is not var (files, panicAdapters))
			return new(assembly, compilation._phases.Signatures.Modules);
		
		ct.ThrowIfCancellationRequested();
		var functionValues = compilation.CheckTypes(files);
		var modules = compilation._phases.Lower(files, functionValues);
		ct.ThrowIfCancellationRequested();
		var flow = compilation.AnalyzeFlow(modules, ct);
		return new(assembly, compilation._phases.Signatures.Modules)
		{
			IsComplete = true,
			Diagnostics = compilation.MergeDiagnostics(flow),
			LayoutCycles = compilation._phases.Signatures.LayoutCycles,
			Files = files,
			Models = compilation.CreateModels(),
			LoweredModules = modules,
			PanicAdapters = panicAdapters
		};
	}
	
	private AssemblySymbol Declare()
	{
		_phases.Declare();
		var signatures = _phases.Signatures;
		_diagnostics.Add(new(_naming.CheckImplTypeParameters(_input.Files, signatures.DeclaresTypeParameter,
			signatures.GetFreeParameterNames)));
		
		_diagnostics.Add(new(_naming.CheckDerivedTypeParameters(_input.Files, signatures.GetDerivedParameterNames)));
		
		var assembly = signatures.FinishAssembly(_input.AssemblyName);
		var documentation = new Documentation(_input.Files, _phases.Symbols, signatures, _input.TypePool,
			_input.ReachableDependencies.Select(static dependency => dependency.Documentation).OfType<Documentation>(),
			_recordName, _input.Probe,
			_input.LintLevels.GetValueOrDefault(Lints.MissingDocumentation, LintLevel.Off) != LintLevel.Off);
		
		assembly.Documentation = documentation;
		_diagnostics.Add(documentation.Diagnostics);
		_diagnostics.Add(signatures.Diagnostics);
		return assembly;
	}
	
	private (ImmutableArray<ResolvedFileNode> Files, IReadOnlyDictionary<string, FunctionInfo> PanicAdapters)?
		Resolve(AssemblySymbol assembly, CancellationToken ct)
	{
		var resolver = _phases.Resolver;
		var resolved = new Dictionary<FileNode, ResolvedFileNode>();
		foreach (var file in _input.Files.OrderBy(file => file != _input.EditedFile))
		{
			ct.ThrowIfCancellationRequested();
			resolved[file] = _phases.Resolve(file);
			if (_input.Probe is { } probe && file == _input.EditedFile)
			{
				probe.Documentation = assembly.Documentation;
				return null;
			}
			
			if (_input.ModelPath is null)
				continue;
			
			_models[file] = new(file.FullPath, CreateModel(file.FullPath, resolved[file]), file,
				assembly.Documentation);
			
			if (file == _input.EditedFile)
				_input.EditedFileResolved?.Invoke(_models[file]);
		}
		
		var (files, panicAdapters) = resolver.AddPanicAdapters([.._input.Files.Select(file => resolved[file])]);
		resolver.ReportInfiniteInstantiations();
		_input.TypePool.CheckInstances();
		resolver.Diagnostics.AddRange(_input.TypePool.TakeInstanceErrors());
		resolver.ReportAtomicInstances();
		resolver.ReportTypeConstantInstances();
		
		_phases.Containment.AddDeclarations(files);
		CheckOpenCopies(ct);
		_diagnostics.Add(resolver.Diagnostics);
		_diagnostics.Add(new(resolver.FindUnusedDeclarations(files, _phases.Containment)));
		_diagnostics.Add(new(resolver.FindUnusedTestNames(files, _phases.Containment)));
		_diagnostics.Add(new(_naming.CheckLoopBindings(resolver.LoopBindings)));
		_diagnostics.Add(new(_naming.CheckLocalNames(_templates.Locals
			.Where(local => !_templates.IsOpen(local.Declaration))
			.Select(static local => (local.Name, local.Declaration)))));
		
		_diagnostics.Add(new(resolver.FindUnusedImports(files)));
		return (files, panicAdapters);
	}
	
	private IReadOnlySet<FunctionSymbol> CheckTypes(ImmutableArray<ResolvedFileNode> files)
	{
		var typeChecker = _phases.CheckTypes(files);
		_diagnostics.Add(typeChecker.Diagnostics);
		return typeChecker.FunctionValues;
	}
	
	private FlowResult AnalyzeFlow(IReadOnlyCollection<LoweredModule> modules, CancellationToken ct)
	{
		var files = modules.SelectMany(static module => module.Files).ToList();
		var flow = _phases.AnalyzeFlow([..files.SelectMany(static file => file.Functions)], ct);
		_diagnostics.Add(flow.Diagnostics);
		foreach (var file in files)
			file.Functions.RemoveAll(static function => function.IsCheckOnly);
		
		return flow;
	}
	
	private void CheckOpenCopies(CancellationToken ct)
	{
		isCheckingOpenCopies = true;
		new OpenCopyChecker(_input, _phases, _templates).Check(ct);
		isCheckingOpenCopies = false;
	}
	
	private DiagnosticList MergeDiagnostics(FlowResult flow)
	{
		_diagnostics.Add(new(_templates.Diagnostics));
		_diagnostics.Add(new(_phases.Resolver.FindUnreportedHeaders(_templates.Diagnostics)));
		var containment = _phases.Containment;
		var diagnostics = new DiagnosticList(TemplateDiagnostics.Merge(_diagnostics.SelectMany(static list => list),
				_templates, _input.Files,
				diagnostic => containment.FindOwner(diagnostic) ?? flow.Owners.GetValueOrDefault(diagnostic),
				containment.FindPart)
			.Select(diagnostic => Lints.Apply(diagnostic, _input.LintLevels))
			.OfType<Diagnostic>());
		
		if (_input.ModelPath is null && containment.FirstFailure is { } failure &&
		    !diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
			throw new InvalidOperationException(
				$"'{failure.GetText()}' in '{failure.Source.FilePath}' failed without an error");
		
		return diagnostics;
	}
	
	private ImmutableArray<FileModel> CreateModels() => _input.ModelPath is { } path
		? [.._input.Files.Select(file => _models[file]), new(path, CreateModel(path, null))]
		: [];
	
	private SemanticModel CreateModel(string path, ResolvedFileNode? file)
	{
		var signatures = _phases.Signatures;
		var typePool = _input.TypePool;
		return new(path, file, _names.GetValueOrDefault(path, []), signatures.FindFunctionInfo,
			signatures.FindGlobalInfo, signatures.DescribeTypeConstant, typePool.GetCaseValue, signatures.FindImports,
			typePool.FoldFunction, _phases.Resolver.FindSignatureExpressions(path),
			_phases.Resolver.FindTriedNames(path),
			property => typePool.TryGetTypeOfMember(property, out var type) ? type : null);
	}
	
	private void RecordName(Token name, Symbol symbol)
	{
		if (!isCheckingOpenCopies)
			_names.GetOrAdd(name.SourceLocation.Source.FilePath).Add((name, symbol));
	}
}