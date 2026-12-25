using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
(
	ConstantEvaluator evaluator,
	TypePool typePool,
	Func<GlobalSymbol, GlobalInfo> getGlobalInfo,
	ErrorContainment containment,
	IReadOnlySet<FunctionSymbol> functionValues
) : IResolvedDeclarationNodeVisitor
{
	public IReadOnlyCollection<LoweredModule> Modules => _modules.Values;
	
	private readonly OrderedDictionary<ModuleSymbol, LoweredModule> _modules = [];
	
	private readonly Lazy<HashSet<FunctionSymbol>> _witnesses = new(() => typePool.Conformances
		.SelectMany(static conformance => conformance.Witnesses.Values.OfType<FunctionWitness>())
		.Select(static witness => witness.Function)
		.ToHashSet());
	
	private LoweredFile? currentFile;
	
	public static LoweredFunction LowerToInterpret(ResolvedFunctionNode node, ConstantEvaluator evaluator,
		TypePool typePool) => FunctionLowerer.Lower(node, evaluator, typePool, null, new([]), false);
	
	public void Lower(IResolvedDeclarationNode root) => VisitNode(root);
	
	private void VisitNode(IResolvedDeclarationNode node) => ((IResolvedDeclarationNodeVisitor)this).Visit(node);
	
	public void Visit(ResolvedFileNode node)
	{
		var moduleSymbol = node.Symbol.Module;
		if (!_modules.TryGetValue(moduleSymbol, out var loweredModule))
		{
			loweredModule = new(moduleSymbol);
			_modules[moduleSymbol] = loweredModule;
		}
		
		currentFile = new LoweredFile(node.Symbol);
		loweredModule.Files.Add(currentFile);
		currentFile.ImportedFunctions.AddRange(node.ImportedFunctions);
		
		foreach (var declaration in node.Declarations)
			VisitNode(declaration);
		
		currentFile = null;
	}
	
	public void Visit(ResolvedFunctionNode node)
	{
		if (!containment.IsSkipped(node))
			currentFile?.Functions.Add(FunctionLowerer.Lower(node, evaluator, typePool, getGlobalInfo, containment,
				node.IsInline || IsFoldedOnly(node.FunctionInfo.Symbol)));
	}
	
	private bool IsFoldedOnly(FunctionSymbol function) =>
		TypePool.FoldsAsConstant(function) && function.Visibility != Visibility.Public &&
		!functionValues.Contains(function) && !evaluator.FunctionValues.Contains(function) &&
		!_witnesses.Value.Contains(function);
	
	public void Visit(ResolvedRecordNode node)
	{
		foreach (var member in node.Members)
			VisitNode(member);
		
		currentFile?.Types.Add(node.Symbol);
	}
	
	public void Visit(ResolvedEnumNode node)
	{
		foreach (var member in node.Members)
			VisitNode(member);
		
		currentFile?.Types.Add(node.Symbol);
	}
	
	public void Visit(ResolvedFieldNode node)
	{
	}
	
	public void Visit(ResolvedTraitNode node)
	{
		foreach (var member in node.Members)
			VisitNode(member);
	}
	
	public void Visit(ResolvedImplNode node)
	{
		foreach (var member in node.Members)
			VisitNode(member);
	}
	
	public void Visit(ResolvedExternalFunctionNode node) => currentFile?.ExternalFunctions.Add(node.FunctionInfo);
	
	public void Visit(ResolvedGlobalNode node) => currentFile?.Globals.Add(node.Info);
}