using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedVarStatementNode node)
	{
		if (node.Symbol is { IsSynthesized: false, IsNamed: true })
			_locals.Add(node.Symbol);
		
		if (node.Initializer is { } initializer)
		{
			if (node.Symbol.IsMutable)
			{
				_vars.Add(node.Symbol);
				if (node.Syntax is VarStatementNode { Keyword: { } keyword })
					_varKeywords[node.Symbol] = keyword;
			}
			
			// Special case: If undef, don't check (it will throw an error)
			if (initializer is not ResolvedUndefExpressionNode)
				VisitConsumed(initializer);
		}
	}
	
	public void Visit(ResolvedUndefExpressionNode node) =>
		Diagnostics.Error(node.Syntax.SourceLocation, "Cannot use 'undef' outside variable initializers");
	
	private void ReportUnchangedVars()
	{
		foreach (var (local, diagnostics) in _declaredLocals)
		{
			if (!usedLocals.Contains(local) && !typePool.NeedsDrop(local.Type) && !diagnostics.Any(IsError))
				diagnostics.Add(new(DiagnosticSeverity.Hint, local.Identifier.SourceLocation,
					$"'{local.Name}' is never used")
				{
					Lint = Lints.UnusedLocal
				});
		}
		
		foreach (var (local, diagnostics) in _declaredVars)
		{
			if (!_changedVars.Contains(local) && (usedLocals.Contains(local) || typePool.NeedsDrop(local.Type)) &&
			    !diagnostics.Any(IsError))
				diagnostics.Add(new(DiagnosticSeverity.Hint, local.Identifier.SourceLocation,
					$"'{local.Name}' is never changed")
				{
					Fixes = _varKeywords.TryGetValue(local, out var keyword)
						? [DiagnosticFix.Replace("Change to 'val'", keyword.SourceLocation, "val")]
						: [],
					Lint = Lints.NeverChanged
				});
		}
		
		_declaredVars.Clear();
		_changedVars.Clear();
		_varKeywords.Clear();
		_declaredLocals.Clear();
	}
	
	private void MarkChanged(IResolvedExpressionNode place)
	{
		if (FindWrittenLocal(place) is not { } written)
			return;
		
		var local = written;
		while (local.Captured is { } captured)
		{
			local.FirstWrite ??= place.Syntax.SourceLocation;
			if (captured is not LocalVariableSymbol outer)
				return;
			
			local = outer;
		}
		
		_changedVars.Add(local);
	}
	
	private static LocalVariableSymbol? FindWrittenLocal(IResolvedExpressionNode place) => place switch
	{
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol local } => local,
		ResolvedAccessExpressionNode { Member: FieldSymbol } e => FindWrittenLocal(e.Target),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } e => FindWrittenLocal(e.Target),
		ResolvedAssignmentExpressionNode e => FindWrittenLocal(e.Left),
		ResolvedHeldExpressionNode e => FindWrittenLocal(e.Value),
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { Captured: not null } local }
		} => local,
		_ => null
	};
}