using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private LocalName? FindLocalName(object declaration, Token name)
	{
		var owner = Templates.Owners[declaration];
		var definition = _symbolTable.DeclarationSymbols.GetValueOrDefault(owner) as NamedTypeSymbol;
		return FindDeclared(definition, declaration) is { } symbol ? new(name.Text, symbol, owner) : null;
	}
	
	private static Dictionary<SourceLocation, Token> TakeLocalNames(TemplateNode template,
		ImmutableArray<Token>.Builder tokens)
	{
		var locals = new Dictionary<SourceLocation, Token>();
		foreach (var index in template.LocalNames.OrderDescending())
		{
			locals[tokens[index].SourceLocation] = tokens[index + 1];
			tokens.RemoveAt(index + 1);
		}
		
		return locals;
	}
	
	private void AddLocalNames(TemplateNode copy, Dictionary<SourceLocation, Token> locals,
		ImmutableArray<TemplateChoice> choices)
	{
		IEnumerable<object> declarations =
			[..copy.Members.Where(static member => member is not TemplateNode), ..copy.Cases];
		
		IEnumerable<object> siblings = expandingOwner switch
		{
			null => [],
			EnumNode enumNode => [..enumNode.WrittenMembers, ..enumNode.WrittenCases],
			var owner => GetWritten(owner)
		};
		
		var written = siblings.Select(GetDeclaredName).OfType<Token>();
		var named = new List<Token>();
		foreach (var declaration in declarations)
		{
			if (GetDeclaredName(declaration) is not { } name || !locals.TryGetValue(name.SourceLocation, out var local))
				continue;
			
			Expansion.Locals.Add((choices, declaration, local));
			named.Add(local);
		}
		
		foreach (var clash in named.Concat(written).GroupBy(static name => name.Text).Where(group =>
			         group.Count() > 1 && group.Any(named.Contains)))
		{
			foreach (var name in clash)
				Diagnostics.Error(name.SourceLocation, $"'{name.Text}' names more than one member");
		}
	}
	
	private Symbol? FindLocal(TypeSymbol type, string name) =>
		CurrentResolutionContext.Template is { Binding.Locals.IsEmpty: false } ? FindLocalOf(type, name) : null;
	
	private Symbol? FindLocalOf(TypeSymbol type, string name)
	{
		var context = CurrentResolutionContext;
		var template = context.Template!;
		if (type == context.Trait?.Self ||
		    type is TypeParameterSymbol { Origin: { } origin } && origin == context.Trait?.Self)
			return template.FindLocal(name, context.Trait!.Node);
		
		if (context.ImplBlock is { } impl && context.ContainingType is { } target && IsOwn(target) &&
		    template.FindLocal(name, impl.Node) is { } found)
			return found;
		
		return type.OriginalDefinition switch
		{
			RecordSymbol record when IsOwn(record) => template.FindLocal(name, record.Node),
			EnumSymbol enumType when IsOwn(enumType) => template.FindLocal(name, enumType.Node),
			_ => null
		};
		
		bool IsOwn(TypeSymbol own) => type == own || type == context.Narrow(own);
	}
	
	private MethodSymbol? FindLocalFunction(TypeSymbol type, MethodQuery query)
	{
		if (query.Name is not { } name || FindLocal(type, name) is not FunctionSymbol function)
			return null;
		
		return function.Trait is { } trait && type is TypeParameterSymbol parameter
			? new MethodSymbol(name, function)
			{
				TraitArguments = GetNarrowedBounds(parameter).First(bound => bound.Trait == trait).Arguments
			}
			: new MethodSymbol(name, function);
	}
	
	private static Token? GetDeclaredName(object declaration) => declaration switch
	{
		FieldNode field => field.Identifier,
		FunctionNode function => function.Identifier,
		GlobalNode global => global.Identifier,
		PropertyNode property => property.Identifier,
		RecordNode record => record.Identifier,
		EnumNode enumNode => enumNode.Identifier,
		TraitNode trait => trait.Identifier,
		EnumCaseNode enumCase => enumCase.Identifier,
		_ => null
	};
	
	private SpliceExpansion RejectSplice(IExpressionNode source, string message)
	{
		Diagnostics.Error(source.SourceLocation, message);
		return new([], message);
	}
	
	private SpliceExpansion DescribeSplice(ResolutionContext context, IExpressionNode source)
	{
		if (context.FindSplicedFunction(source) is not var (function, offset))
			return RejectSplice(source, $"Cannot splice '{source.SourceLocation.GetText()}'");
		
		if (function.Signature.IsVariadic || function.Signature.HasVariadicParameter)
			return RejectSplice(source, "Cannot splice the parameters of variadic functions");
		
		return new(
			[
				..function.Symbol.Parameters.Skip(offset)
					.Select(static parameter => new SplicedParameter(parameter.Name))
			],
			null);
	}
	
	private SpliceExpansion DescribeTypeSplice(ResolutionContext context, IExpressionNode source) =>
		context.FindSplicedTypeParameters(source) is { } parameters
			? new([
				..parameters.Select(static parameter => new SplicedParameter(parameter.Name, parameter.Keywords,
					parameter.IsValue))
			], null)
			: RejectSplice(source, $"Cannot splice '{source.SourceLocation.GetText()}'");
	
	private static (TemplateNode Copy, Dictionary<SourceLocation, Token> Locals)? ParseCopy(TemplateNode template,
		TemplateOutput output, Func<Token, string?> findName, Func<IExpressionNode, SpliceExpansion> splice,
		Func<IExpressionNode, SpliceExpansion> spliceTypes)
	{
		var tokens = template.SourceTokens.ToBuilder();
		foreach (var index in template.NameIndexes)
		{
			if (findName(tokens[index]) is not { } name)
				return null;
			
			tokens[index] = new(TokenType.Identifier, tokens[index].SourceLocation, name);
		}
		
		var locals = TakeLocalNames(template, tokens);
		var parser = new FileParser(tokens.ToImmutable(), template.FileName, template.FullPath, template.Flags)
		{
			ExpandSplice = splice,
			ExpandTypeSplice = spliceTypes
		};
		
		var parsed = Parse();
		return (template.IsElse ? parsed?.Else : parsed) is { } copy ? (copy, locals) : null;
		
		TemplateNode? Parse()
		{
			if (output.InRequirements)
				return parser.ParseRequirementTemplateAt(template.Start);
			
			return output.AtTopLevel
				? parser.ParseTopLevelTemplateAt(template.Start)
				: parser.ParseTemplateAt(template.Start, output.MatchedType, output.InEnum);
		}
	}
	
	private string? ComputeName(Token token, ResolutionContext context)
	{
		var index = 0;
		var expression = new ExpressionParser([token, new(TokenType.EndOfFile, token.SourceLocation)]).Parse(ref index);
		if (EvaluateConstant(expression, context, NativeSymbols.Str) is not StringConstant name)
			return null;
		
		var scanned = new Scanner(new StringSource(name.Text, "")).ScanToken(0);
		if (scanned.Token.Type == TokenType.Identifier && scanned.Token.Text == name.Text && !scanned.Token.IsDiscard)
			return name.Text;
		
		Diagnostics.Error(token.SourceLocation, $"'{name.Text}' is not a valid name");
		return null;
	}
}