using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private static readonly string[] _literalKeywords = ["true", "false", "null"];
	
	public IResolvedExpressionNode Visit(VarExpressionNode node)
	{
		ProbeName(node.Identifier);
		if (node.Identifier.IsDiscard)
			return Error(node, "Cannot use '_' as a value");
		
		if (ResolveTargetCase(node.Identifier, node) is { } targetCase)
			return targetCase;
		
		if (_splicedArguments.TryGetValue(node, out var spliced))
			return ResolveSymbolValue(node, spliced);
		
		if (_packValues.TryGetValue(node, out var packValue))
			return packValue;
		
		var resolutionContext = CurrentResolutionContext;
		var varName = node.Identifier.Text;
		var symbol = resolutionContext.Resolve(varName);
		if (symbol is null && ResolveSpliceGroup(node.Identifier) is { } group)
			return group;
		
		return symbol is null
			? Error(node, ReportUndefinedSymbol(node, node.Identifier))
			: ResolveSymbolValue(node, symbol);
	}
	
	private IResolvedExpressionNode ResolveSymbolValue(IExpressionNode node, Symbol symbol)
	{
		if (symbol is LocalVariableSymbol used)
			MarkUsed(used);
		else
			MarkUsed(symbol);
		
		if (symbol is LocalVariableSymbol { IsUncertain: true })
			Containment?.SilenceStatement();
		
		switch (symbol)
		{
			case LocalVariableSymbol { IsAlias: true, Type: PointerType } binding:
				return ResolveDereference(TokenType.OpStar,
					new ResolvedVarExpressionNode(binding, CurrentResolutionContext.Narrow(binding.Type), node), node);
			
			case LocalVariableSymbol v when survey?.Find(v) is { } open && node != storeTarget && node != placeTarget:
				return Substitute(open);
			
			case LocalVariableSymbol v:
				return new ResolvedVarExpressionNode(v, CurrentResolutionContext.Narrow(v.Type), node);
			
			case GlobalSymbol { Trait: { } trait } constant:
				return ResolveTypeConstant(node,
					new(trait.Self, _typePool.GetTraitType(trait, [..trait.TypeParameters]), constant));
			
			case GlobalSymbol { Impl: { } impl } constant when CurrentResolutionContext.ContainingType is { } target &&
			                                                   FindRequirement(impl, target, constant.Name) is { } use:
				return ResolveTypeConstant(node, use);
			
			case GlobalSymbol { Impl: { } impl } constant
				when (impl.IsExtension || Templates.IsForm(constant.Syntax)) &&
				     CurrentResolutionContext.ContainingType is { } target:
				return ResolveTypeConstant(node, new(target, null, constant));
			
			case GlobalSymbol g:
				return new ResolvedGlobalExpressionNode(g, _typePool.GetGlobalType(g), node);
			
			case PropertySymbol property:
				return ResolvePropertyUse(node, node.SourceLocation, property, property.ContainingType!, null);
			
			case ParameterSymbol { Mode: ParameterMode.Mut } parameter:
				var pointer = new ResolvedVarExpressionNode(parameter,
					CurrentResolutionContext.Narrow(_signatures.GetVariableType(parameter)), node);
				
				return pointer.Type is PointerType ? ResolveDereference(TokenType.OpStar, pointer, node) : pointer;
			
			case VariableSymbol v:
				return new ResolvedVarExpressionNode(v, CurrentResolutionContext.Narrow(_signatures.GetVariableType(v)),
					node);
			
			case AmbiguousSymbol when TypeOverloads.FindFamily(symbol) is [var member, ..]:
				return RejectNamedValue(node, member, member is TraitSymbol
					? "Cannot use traits as values"
					: "Cannot use types as values");
			
			case FunctionSymbol or AmbiguousSymbol:
				return ResolveFunctionValue(node, symbol);
			
			case ModulePathSymbol:
				return RejectNamedValue(node, symbol, "Cannot use modules as values");
			
			case TypeParameterSymbol { IsValue: true } parameter:
				return new ResolvedValueParameterExpressionNode(parameter, node);
			
			case TraitSymbol or TypeParameterSymbol { IsTrait: true }:
				return RejectNamedValue(node, symbol, "Cannot use traits as values");
			
			case CapturedSymbol captured when node is VarExpressionNode variable:
				return ResolveCapture(variable, captured);
			
			case TypeSymbol:
				return RejectNamedValue(node, symbol, "Cannot use types as values");
			
			default:
				return Error(node, $"Symbol '{GetName(node)}' is not a variable");
		}
	}
	
	private static string GetName(IExpressionNode node) => node switch
	{
		VarExpressionNode v => v.Identifier.Text,
		AccessExpressionNode a => $"{GetName(a.Target)}.{a.Member.Text}",
		_ => node.SourceLocation.GetText().ToString()
	};
	
	private ResolvedInvalidExpressionNode RejectNamedValue(IExpressionNode node, Symbol symbol, string message)
	{
		if (FindCallName(node) is { } name)
			Record(name, symbol);
		
		return Error(node, message);
	}
	
	public IResolvedExpressionNode Visit(TypeExpressionNode node) =>
		Error(node, "Cannot use types as values");
	
	private void RejectBuiltInName(Token name)
	{
		if (NativeSymbols.IsBuiltInName(name.Text))
			Diagnostics.Error(name.SourceLocation, $"Cannot use '{name.Text}' as a name");
	}
	
	private IEnumerable<string> GetVisibleSymbolNames() =>
		CurrentResolutionContext.GetAllSymbols().Select(static s => s.Name).ToOrderedSet();
	
	private Diagnostic ReportUndefinedSymbol(ISyntaxNode node, Token written, SourceLocation? nameLocation = null) =>
		ReportHiddenSymbol(node, written.Text) ?? ReportMisplacedName(node.SourceLocation, written) ??
		ReportMissingSymbol(node, written.Text, nameLocation);
	
	private Diagnostic ReportUndefinedName(ISyntaxNode node, string name) =>
		ReportHiddenSymbol(node, name) ?? ReportMissingSymbol(node, name, null);
	
	private Diagnostic? ReportHiddenSymbol(ISyntaxNode node, string name) =>
		CurrentResolutionContext.ReportHidden(name, node.SourceLocation) ??
		ReportHiddenStatic(name, node.SourceLocation);
	
	private Diagnostic ReportMissingSymbol(ISyntaxNode node, string name, SourceLocation? nameLocation) =>
		CurrentResolutionContext.WithImportFixes(DiagnosticReporter.ReportUndefinedSymbol(node, name,
			[
				CurrentScope.Symbols.Select(static symbol => symbol.Name),
				GetVisibleSymbolNames().Concat(_literalKeywords)
			], nameLocation), name,
			static symbol => symbol is FunctionSymbol or GlobalSymbol or NamedTypeSymbol);
	
	private Diagnostic? ReportMisplacedName(SourceLocation location, Token written)
	{
		var name = written.Text;
		var message = written.Type switch
		{
			_ when name == NativeSymbols.Never.Name => "'never' can only be a return type",
			TokenType.KeywordSelf when CurrentResolutionContext.ContainingType is not null =>
				"Cannot use 'self' in static functions",
			_ when CurrentResolutionContext.ContainingType is { } type &&
			       GetMethods(type, name).Any(static method => method.HasReceiver) =>
				"Cannot call methods without a receiver",
			_ when CurrentResolutionContext.ContainingFunction is not null &&
			       CurrentResolutionContext.GetAllSymbols().OfType<EnumSymbol>().Any(type => HasCase(type, name)) =>
				$"Cannot infer the type of '{name}'",
			_ => null
		};
		
		return message is null ? null : new(DiagnosticSeverity.Error, location, message);
	}
}