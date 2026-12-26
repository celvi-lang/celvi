using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Pipeline;

internal sealed record FlowResult(DiagnosticList Diagnostics, IReadOnlyDictionary<Diagnostic, IDeclarationNode> Owners);

internal sealed class Phases
{
	private readonly CompilationInput _input;
	
	public Phases(CompilationInput input, TemplateTable templates,
		Action<Token, Symbol>? recordName = null, CompletionProbe? probe = null)
	{
		_input = input;
		var symbols = new SymbolCollector();
		symbols.Collect(input.Files);
		Symbols = symbols.Table;
		Containment = new(input.Files);
		Signatures = new(input.AssemblyName, input.EntryPointName, symbols, input.TypePool, input.Dependencies,
			input.ReachableDependencies.Except(input.Dependencies), input.Aliases, input.PointerBitSize)
		{
			QualifiesEntryPoint = input.QualifiesEntryPoint,
			RecordName = recordName,
			Probe = probe,
			ProjectImports = input.ProjectImports,
			OwnPrelude = input.OwnPrelude,
			Containment = Containment
		};
		
		Signatures.Diagnostics.Gate = Containment;
		Resolver = new(Symbols, Signatures, input.TypePool, input.PointerBitSize)
		{
			Containment = Containment,
			RecordName = recordName,
			Probe = probe,
			ProjectImports = input.ProjectImports,
			Templates = templates
		};
		
		Resolver.Diagnostics.Gate = Containment;
		input.TypePool.EnterProject(Signatures, Resolver);
	}
	
	public SymbolTable Symbols { get; }
	public SignatureCollector Signatures { get; }
	public Resolver Resolver { get; }
	public ErrorContainment Containment { get; }
	
	public void Declare()
	{
		Signatures.Collect([.._input.Files], Resolver);
		Resolver.SettleLocalMembers();
	}
	
	public ResolvedFileNode Resolve(FileNode file)
	{
		Containment.IsResolving = true;
		return Resolver.Resolve(file);
	}
	
	public ResolvedFileNode Resolve(OpenCopy copy)
	{
		Containment.IsResolving = true;
		return Resolver.Resolve(copy);
	}
	
	public TypeChecker CheckTypes(IReadOnlyCollection<ResolvedFileNode> files)
	{
		var typeChecker = new TypeChecker(Signatures.Evaluator, _input.TypePool, Signatures.Modules, Containment,
			Resolver.UsedLocals);
		
		foreach (var file in files)
			typeChecker.Check(file);
		
		typeChecker.Complete();
		return typeChecker;
	}
	
	public IReadOnlyCollection<LoweredModule> Lower(IReadOnlyCollection<ResolvedFileNode> files,
		IReadOnlySet<FunctionSymbol> functionValues)
	{
		var lowerer = new Lowerer(Signatures.Evaluator, _input.TypePool,
			_input.TypePool.GetGlobal, Containment, functionValues);
		
		foreach (var file in files)
			lowerer.Lower(file);
		
		return lowerer.Modules;
	}
	
	public FlowResult AnalyzeFlow(IReadOnlyCollection<LoweredFunction> functions, CancellationToken ct = default)
	{
		var diagnostics = new DiagnosticList();
		var owners = new Dictionary<Diagnostic, IDeclarationNode>(ReferenceEqualityComparer.Instance);
		var controlFlow = new ControlFlowAnalyzer(diagnostics);
		var memory = new MemoryChecker(_input.TypePool, Signatures.Evaluator, diagnostics);
		foreach (var function in functions)
		{
			var mark = diagnostics.Mark;
			controlFlow.Analyze(function);
			RecordOwner(function, mark);
			function.Normalize();
		}
		
		ct.ThrowIfCancellationRequested();
		foreach (var function in functions.OrderBy(static function => function.Info.Symbol.Captures.IsEmpty))
		{
			var mark = diagnostics.Mark;
			memory.Check(function);
			RecordOwner(function, mark);
		}
		
		return new(diagnostics, owners);
		
		void RecordOwner(LoweredFunction function, int mark)
		{
			foreach (var diagnostic in diagnostics.AddedSince(mark))
				owners[diagnostic] = function.Info.Symbol.Syntax;
		}
	}
}