using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
(
	ConstantEvaluator evaluator,
	TypePool typePool,
	ModuleIndex modules,
	ErrorContainment containment,
	IReadOnlySet<LocalVariableSymbol> usedLocals
)
	: IResolvedStatementNodeVisitor, IResolvedDeclarationNodeVisitor, IResolvedExpressionNodeVisitor
{
	public DiagnosticList Diagnostics { get; } = new();
	public IReadOnlySet<FunctionSymbol> FunctionValues => _functionValues;
	
	private readonly HashSet<FunctionSymbol> _functionValues = [];
	private readonly Stack<(TypeSymbol? Type, FunctionSymbol Function)> _returns = [];
	private readonly List<(IResolvedDeclarationNode Node, List<Diagnostic> Diagnostics, bool IsInvalid)> _checked = [];
	private readonly Dictionary<FunctionSymbol, ResolvedFunctionNode> _inlineDeclarations = [];
	private readonly List<InlinedUse> _inlinedUses = [];
	private readonly KeptAddresses _keptAddresses = new();
	private readonly List<(IResolvedExpressionNode Value, List<Diagnostic> Diagnostics)> _returnedValues = [];
	private IResolvedDeclarationNode? currentDeclaration;
	private List<Diagnostic> currentDiagnostics = [];
	private List<Diagnostic> declarationDiagnostics = [];
	private IResolvedStatementNode? currentStatement;
	private bool isStatementBroken;
	private bool isLeftover;
	private readonly List<LocalVariableSymbol> _vars = [];
	private readonly List<(LocalVariableSymbol Local, List<Diagnostic> Diagnostics)> _declaredVars = [];
	private readonly Dictionary<LocalVariableSymbol, Token> _varKeywords = [];
	private readonly HashSet<LocalVariableSymbol> _changedVars = [];
	private readonly List<LocalVariableSymbol> _locals = [];
	private readonly List<(LocalVariableSymbol Local, List<Diagnostic> Diagnostics)> _declaredLocals = [];
	private readonly List<CheckedStatement> _statements = [];
	private bool sawInvalid;
	private bool isInWhenCall;
	private int continueDepth;
	private int breakDepth;
	private HashSet<LabelSymbol>? deferLabels;
	private FileSymbol currentFile = null!;
	private TypeSymbol? currentType;
	
	public void Check(ResolvedFileNode root) => VisitNode(root);
	
	public void Complete()
	{
		ReportKeptAddresses();
		foreach (var (node, _, isInvalid) in _checked)
		{
			if (isInvalid)
				containment.Skip(node);
		}
		
		var brokenUsers = AttachInlinedUses();
		foreach (var (syntax, _, found, target) in _statements)
		{
			target.AddRange(found);
			if (found.Any(IsError))
				containment.Mark(syntax);
		}
		
		ReportUnchangedVars();
		var failed = new List<IResolvedDeclarationNode>();
		foreach (var (node, diagnostics, _) in _checked)
		{
			if (containment.IsSkipped(node))
				continue;
			
			Diagnostics.AddRange(diagnostics);
			if (diagnostics.Any(IsError))
				failed.Add(node);
		}
		
		foreach (var node in failed)
			containment.Mark(node);
		
		foreach (var node in brokenUsers)
			containment.Skip(node);
		
		_statements.Clear();
		_checked.Clear();
		_inlineDeclarations.Clear();
		_inlinedUses.Clear();
	}
	
	private HashSet<IResolvedDeclarationNode> AttachInlinedUses()
	{
		var errors = _statements.Where(static entry => entry.Found.Any(IsError))
			.Select(static entry => entry.Node)
			.ToHashSet();
		
		var broken = _inlineDeclarations
			.Where(entry => containment.IsBroken(entry.Value) || errors.Contains(entry.Value))
			.Select(static entry => entry.Key)
			.ToHashSet();
		
		var changed = true;
		while (changed)
		{
			changed = false;
			foreach (var use in _inlinedUses)
			{
				if (use.User is ResolvedFunctionNode { IsInline: true } user && broken.Contains(use.Operator))
					changed |= broken.Add(user.FunctionInfo.Symbol);
			}
		}
		
		var users = new HashSet<IResolvedDeclarationNode>();
		foreach (var use in _inlinedUses)
		{
			if (broken.Contains(use.Operator))
			{
				users.Add(use.User);
				continue;
			}
			
			use.UserDiagnostics.AddRange(use.Diagnostics);
			if (use.Diagnostics.Any(IsError))
				users.Add(use.User);
		}
		
		return users;
	}
	
	private static bool IsError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error;
	
	private readonly record struct CheckedStatement
	(
		IStatementNode Syntax,
		IResolvedDeclarationNode Node,
		List<Diagnostic> Found,
		List<Diagnostic> Target
	);
	
	private readonly record struct InlinedUse
	(
		IResolvedDeclarationNode User,
		List<Diagnostic> UserDiagnostics,
		FunctionSymbol Operator,
		List<Diagnostic> Diagnostics
	);
	
	private void Contain(IResolvedDeclarationNode node, Action check)
	{
		if (containment.IsSkipped(node))
			return;
		
		var diagnostics = declarationDiagnostics = new List<Diagnostic>();
		var previous = Diagnostics.Redirect(diagnostics);
		var firstVar = _vars.Count;
		var firstLocal = _locals.Count;
		sawInvalid = false;
		var (outerDeclaration, outerDiagnostics) = (currentDeclaration, currentDiagnostics);
		(currentDeclaration, currentDiagnostics) = (node, diagnostics);
		check();
		(currentDeclaration, currentDiagnostics) = (outerDeclaration, outerDiagnostics);
		Diagnostics.Redirect(previous);
		if (!containment.IsBroken(node))
		{
			_declaredVars.AddRange(_vars.Skip(firstVar).Select(local => (local, diagnostics)));
			_declaredLocals.AddRange(_locals.Skip(firstLocal).Select(local => (local, diagnostics)));
		}
		
		_vars.RemoveRange(firstVar, _vars.Count - firstVar);
		_locals.RemoveRange(firstLocal, _locals.Count - firstLocal);
		_checked.Add((node, diagnostics, sawInvalid && node is ResolvedGlobalNode));
	}
	
	private void VisitNode(IResolvedStatementNode node)
	{
		var outer = (currentStatement, currentDiagnostics, isStatementBroken, isLeftover);
		var found = new List<Diagnostic>();
		isLeftover |= currentStatement is not null && containment.HasSyntaxErrors(currentStatement.Syntax);
		(currentStatement, currentDiagnostics) = (node, found);
		isStatementBroken = containment.IsBroken(node.Syntax) || containment.IsDiscarded(node.Syntax);
		var previous = Diagnostics.Redirect(found);
		((IResolvedStatementNodeVisitor)this).Visit(node);
		Diagnostics.Redirect(previous);
		if (!isStatementBroken)
			_statements.Add(new(node.Syntax, currentDeclaration!, found, declarationDiagnostics));
		else if (!containment.IsBroken(node.Syntax))
			containment.Mark(node.Syntax);
		
		if (isStatementBroken)
			containment.Mark(currentDeclaration!);
		
		(currentStatement, currentDiagnostics, isStatementBroken, isLeftover) = outer;
	}
	
	private void VisitNode(IResolvedDeclarationNode node) => ((IResolvedDeclarationNodeVisitor)this).Visit(node);
	
	private void VisitNode(IResolvedExpressionNode node)
	{
		if (TypePool.ContainsInvalid(node.Type))
			sawInvalid = isStatementBroken = true;
		
		((IResolvedExpressionNodeVisitor)this).Visit(node);
	}
	
	public void Visit(ResolvedFileNode node)
	{
		currentFile = node.Symbol;
		foreach (var declaration in node.Declarations)
			VisitNode(declaration);
	}
	
	public void Visit(ResolvedRecordNode node) => VisitMembers(node.Symbol, node.Members);
	
	public void Visit(ResolvedFieldNode node)
	{
	}
	
	public void Visit(ResolvedTraitNode node) => VisitMembers(node.Symbol.Self, node.Members);
	
	public void Visit(ResolvedImplNode node) => VisitMembers(node.Target, node.Members);
	
	public void Visit(ResolvedEnumNode node) => VisitMembers(node.Symbol, node.Members);
	
	private void VisitMembers(TypeSymbol type, IEnumerable<IResolvedDeclarationNode> members)
	{
		currentType = type;
		foreach (var member in members)
			VisitNode(member);
		
		currentType = null;
	}
	
	public void Visit(ResolvedExternalFunctionNode node)
	{
	}
	
	public void Visit(ResolvedBlockStatementNode node)
	{
		for (var i = 0; i < node.Statements.Length; i++)
		{
			isLeftover = i > 0 && containment.HasSyntaxErrors(node.Statements[i - 1].Syntax);
			VisitNode(node.Statements[i]);
		}
	}
	
	public void Visit(ResolvedExpressionStatementNode node)
	{
		if (node.Syntax is not ExpressionStatementNode { DiscardsValue: true } &&
		    !IsAllowedAsStatement(node.Expression))
		{
			if (isLeftover)
				isStatementBroken = true;
			else
				Diagnostics.Error(node.Syntax.SourceLocation, "Cannot use values as statements");
		}
		
		// ^Need to check for purity of expressions. Pure expressions as statements is either an error or a warning
		VisitNode(node.Expression);
	}
	
	public void Visit(ResolvedInvalidStatementNode node) => isStatementBroken = true;
	
	private bool IsAllowedAsStatement(IResolvedExpressionNode expression) => expression switch
	{
		ResolvedFunctionCallExpressionNode call => !IsGetterCall(call),
		ResolvedIndirectCallExpressionNode => true,
		ResolvedConstructorCallExpressionNode => true,
		ResolvedAssignmentExpressionNode => true,
		ResolvedPropertyAssignmentExpressionNode => true,
		ResolvedReturnExpressionNode or ResolvedBreakExpressionNode or ResolvedContinueExpressionNode => true,
		ResolvedAtomicExpressionNode => true,
		ResolvedErasedCallExpressionNode => true,
		ResolvedTrapExpressionNode => true,
		ResolvedQuestionExpressionNode => true,
		_ => false
	};
	
	private void ReportIfAny(Diagnostic? error)
	{
		if (error is not null)
			Diagnostics.Add(error);
	}
	
	public void Visit(ResolvedFunctionGroupExpressionNode node)
	{
	}
	
	public void Visit(ResolvedCaseNameExpressionNode node) => throw new InvalidOperationException();
	
	public void Visit(ResolvedInvalidExpressionNode node) => sawInvalid = isStatementBroken = true;
	
	public void Visit(ResolvedLiteralExpressionNode node)
	{
	}
	
	public void Visit(ResolvedSizeOfExpressionNode node)
	{
	}
	
	public void Visit(ResolvedValueParameterExpressionNode node)
	{
	}
	
	public void Visit(ResolvedTypeConstantExpressionNode node)
	{
	}
	
	public void Visit(ResolvedDefaultArgumentExpressionNode node)
	{
	}
	
	public void Visit(ResolvedAlignOfExpressionNode node)
	{
	}
	
	public void Visit(ResolvedNewExpressionNode node)
	{
	}
	
	public void Visit(ResolvedTrapExpressionNode node)
	{
	}
	
	public void Visit(ResolvedGlobalExpressionNode node)
	{
	}
}