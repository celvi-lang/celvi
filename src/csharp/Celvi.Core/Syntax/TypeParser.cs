using System.Collections.Immutable;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Syntax;

public sealed class TypeParser(ImmutableArray<Token> tokens, List<Token>? contextualKeywords = null)
	: BaseParser<ITypeNode>(tokens, contextualKeywords)
{
	private static readonly Dictionary<string, TokenType> _externalKeywords =
		new[] { TokenType.KeywordExt }.ToDictionary(static t => t.Representation);
	
	public delegate TypeParameterNode DeclaredParameterParser(ref int index);
	
	public Action<Diagnostic>? ReportRecovered { get; init; }
	public DeclaredParameterParser? ParseDeclaredParameter { get; init; }
	public List<TypeParameterNode>? Declared { get; init; }
	
	public override ITypeNode Parse(ref int index) => ParseType(ref index);
	
	protected override void ReportSeparatorError(Diagnostic diagnostic)
	{
		if (ReportRecovered is not { } report)
			throw new ParseException(diagnostic);
		
		report(diagnostic);
	}
	
	private DescribedTypeNode ParseDescribedType(ref int index, Token typeOf)
	{
		if (!Match(ref index, TokenType.OpOpenParen))
			throw Expected(index, "'('");
		
		var target = ParseType(ref index);
		if (!Match(ref index, TokenType.OpCloseParen))
			throw Expected(index, "')'");
		
		if (!Match(ref index, TokenType.OpDot) || !Match(ref index, out var member, TokenType.Identifier))
			throw Expected(index, "'.' and a member");
		
		var (source, range) = typeOf.SourceLocation;
		if (!Match(ref index, TokenType.OpOpenBracket))
			return new(new(source, range.Join(member.SourceLocation.Range)), target, member);
		
		var position = ParseExpression(ref index);
		if (!Match(ref index, out var close, TokenType.OpCloseBracket))
			throw Expected(index, "']'");
		
		return new(new(source, range.Join(close.SourceLocation.Range)), target, member) { Index = position };
	}
	
	private ITypeNode ParseType(ref int index)
	{
		EnsureStack(index);
		if (Match(ref index, out var dynKeyword, TokenType.KeywordDyn))
			return ParseDynType(ref index, dynKeyword);
		
		if (TryParseFunctionType(ref index) is { } functionType)
			return functionType;
		
		if (Match(ref index, out var typeOf, TokenType.KeywordTypeOf))
			return ParseDescribedType(ref index, typeOf);
		
		if (Peek(index, TokenType.KeywordModOf))
			return ParseExpression(ref index) is IndexerExpressionNode item
				? new IndexedTypeNode(item)
				: throw Expected(index, "an item of a list");
		
		if (!Match(ref index, out var identifier, TokenType.Identifier) &&
		    !(Peek(index + 1, TokenType.OpDot) && Match(ref index, out identifier, TokenType.KeywordMod)))
			throw Expected(index, "a type");
		
		var qualified = Peek(index, TokenType.OpDot) ? ParseQualifiedType(ref index, identifier) : null;
		var name = qualified?.Parts[^1] ?? identifier;
		var startIndex = index;
		if (!Match(ref index, out var openBracket, TokenType.OpOpenBracket))
			return qualified ?? (ITypeNode)new IdentifierTypeNode(identifier);
		
		// Disallow the open bracket being on another line from the identifier; backtrack to unconsume open bracket
		if (openBracket.Line != name.Line)
		{
			index = startIndex;
			return qualified ?? (ITypeNode)new IdentifierTypeNode(identifier);
		}
		
		if (Match(ref index, out var emptyClose, TokenType.OpCloseBracket))
			return CreateEmptyGeneric(emptyClose);
		
		var args = new List<IGenericArgumentNode>();
		Token closeBracket;
		while (true)
		{
			if (EndsTypeLine(index))
			{
				ReportRecovered!(Expected(index, "']'", openBracket).Diagnostic);
				if (args.Count == 0)
					return CreateEmptyGeneric(openBracket);
				
				closeBracket = Tokens[index - 1];
				break;
			}
			
			if (StartsMemberDeclaration(index))
				throw Expected(index, "']'", openBracket);
			
			if (ParseRecoveredArgument(ref index) is { } argument)
				args.Add(argument);
			
			if (MatchSeparator(ref index, TokenType.OpCloseBracket))
				continue;
			
			if (Match(ref index, out closeBracket, TokenType.OpCloseBracket))
				break;
			
			if (EndsTypeLine(index))
				continue;
			
			SkipToClose(ref index, openBracket);
			if (Match(ref index, TokenType.OpComma))
				continue;
			
			if (!Match(ref index, out closeBracket, TokenType.OpCloseBracket))
				closeBracket = Tokens[index - 1];
			
			break;
		}
		
		if (args.Count == 0)
			return CreateEmptyGeneric(closeBracket);
		
		var (source, range) = identifier.SourceLocation;
		range = range.Join(closeBracket.SourceLocation.Range);
		
		return new GenericTypeNode(new(source, range), name, args)
		{
			Qualifiers = qualified is null ? [] : qualified.Parts[..^1]
		};
		
		GenericTypeNode CreateEmptyGeneric(Token last)
		{
			var (nameSource, nameRange) = identifier.SourceLocation;
			var (bracketSource, bracketRange) = openBracket.SourceLocation;
			return new(new(nameSource, nameRange.Join(last.SourceLocation.Range)), name, [])
			{
				Qualifiers = qualified is null ? [] : qualified.Parts[..^1],
				EmptyBrackets = new(bracketSource, bracketRange.Join(last.SourceLocation.Range))
			};
		}
	}
	
	private void SkipToClose(ref int index, Token openBracket)
	{
		var error = Expected(index, "']'", openBracket);
		if (ReportRecovered is not { } report)
			throw error;
		
		report(error.Diagnostic);
		index = FindListEnd(index, TokenType.OpCloseBracket);
	}
	
	private IGenericArgumentNode? ParseRecoveredArgument(ref int index)
	{
		var start = index;
		try
		{
			return ParseGenericArgument(ref index);
		}
		catch (ParseException e) when (ReportRecovered is not null && !e.IsNesting)
		{
			ReportRecovered(e.Diagnostic);
			index = Math.Max(index, FindListEnd(start, TokenType.OpCloseBracket));
			return null;
		}
	}
	
	private DynTypeNode ParseDynType(ref int index, Token keyword)
	{
		var openBracket = MatchOpenBracket(ref index);
		Token? mutKeyword = Match(ref index, out var mut, TokenType.KeywordMut) ? mut : null;
		if (!Peek(index, TokenType.Identifier) && !Peek(index, TokenType.KeywordFun))
			throw Expected(index, "a trait");
		
		var trait = ParseType(ref index);
		if (!Match(ref index, out var closeBracket, TokenType.OpCloseBracket))
			throw Expected(index, "']'", openBracket);
		
		return new DynTypeNode(keyword, mutKeyword, trait, closeBracket);
	}
	
	private Token MatchOpenBracket(ref int index)
	{
		if (!AtEnd(index) && Tokens[index].Line != Tokens[index - 1].Line)
			throw Expected(index, "'['");
		
		return Match(ref index, out var openBracket, TokenType.OpOpenBracket)
			? openBracket
			: throw Expected(index, "'['");
	}
	
	private bool EndsTypeLine(int index) =>
		ReportRecovered is not null && StartsLine(index) &&
		(AtEnd(index) || Tokens[index].Type is TokenType.OpOpenBrace or TokenType.OpCloseBrace or
			TokenType.OpFatArrow or TokenType.OpArrow or TokenType.OpEqual || StartsMemberDeclaration(index));
	
	private QualifiedTypeNode ParseQualifiedType(ref int index, Token first)
	{
		var parts = new List<Token> { first };
		while (Match(ref index, TokenType.OpDot))
		{
			if (!Match(ref index, out var part, TokenType.Identifier))
				throw Expected(index, "a name");
			
			parts.Add(part);
		}
		
		var (source, range) = first.SourceLocation;
		range = range.Join(parts[^1].SourceLocation.Range);
		return new QualifiedTypeNode(new(source, range), parts);
	}
	
	private FunctionTypeNode? TryParseFunctionType(ref int index)
	{
		var start = index;
		var mark = KeywordMark;
		var first = Tokens[index];
		var isExternal = Match(ref index, _externalKeywords, TokenType.KeywordExt);
		if (!Match(ref index, out var keyword, TokenType.KeywordFun))
		{
			index = start;
			RewindKeywords(mark);
			return null;
		}
		
		var openBracket = MatchOpenBracket(ref index);
		var parameterTypes = new List<ITypeNode>();
		var ellipses = new List<Token?>();
		Token? variadic = null;
		if (!Peek(index, TokenType.OpArrow) && !Peek(index, TokenType.OpCloseBracket))
		{
			do
			{
				if (isExternal && Peek(index, TokenType.OpDotDotDot) &&
				    (Peek(index + 1, TokenType.OpArrow) || Peek(index + 1, TokenType.OpCloseBracket)))
				{
					if (parameterTypes.Count == 0)
						throw new ParseException(new Diagnostic(DiagnosticSeverity.Error, Tokens[index].SourceLocation,
							"Expected a parameter before '...'"));
					
					variadic = Tokens[index++];
					break;
				}
				
				ellipses.Add(Match(ref index, out var ellipsis, TokenType.OpDotDotDot) ? ellipsis : null);
				parameterTypes.Add(ParseType(ref index));
			} while (MatchSeparator(ref index, TokenType.OpCloseBracket, TokenType.OpArrow));
		}
		
		var returnType = Match(ref index, TokenType.OpArrow) ? ParseType(ref index) : null;
		if (!Peek(index, TokenType.OpCloseBracket))
			SkipToClose(ref index, openBracket);
		
		if (!Match(ref index, out var closeBracket, TokenType.OpCloseBracket))
			closeBracket = Tokens[index - 1];
		
		var (source, range) = first.SourceLocation;
		range = range.Join(closeBracket.SourceLocation.Range);
		return new FunctionTypeNode(new(source, range), keyword, isExternal, parameterTypes, returnType)
		{
			Ellipses = [..ellipses],
			Variadic = variadic
		};
	}
	
	private IGenericArgumentNode ParseGenericArgument(ref int index)
	{
		if (Match(ref index, out var ellipsis, TokenType.OpDotDotDot))
		{
			var spread = ParseExpression(ref index);
			var (source, range) = ellipsis.SourceLocation;
			return new ExpressionArgumentNode(new SpreadExpressionNode(spread,
				new(source, range.Join(spread.SourceLocation.Range))));
		}
		
		if (ParseDeclaredParameter is { } parseDeclared && Declared is { } declared &&
		    Peek(index, TokenType.Identifier) && Peek(index + 1, TokenType.OpColon) &&
		    Tokens[index + 1].Line == Tokens[index].Line)
		{
			var parameter = parseDeclared(ref index);
			declared.Add(parameter);
			return new DeclaredArgumentNode(parameter.Identifier);
		}
		
		if (Peek(index, TokenType.KeywordDyn))
			return new TypeArgumentNode(ParseType(ref index));
		
		if (TryParseFunctionType(ref index) is { } functionType)
			return new TypeArgumentNode(functionType);
		
		if (!Peek(index, TokenType.KeywordDrop) && !new ExpressionParser(Tokens).CanStartExpression(index))
			throw Expected(index, "a type or a value");
		
		var expression = ParseExpression(ref index);
		if (expression is VarExpressionNode var)
			return new IdentifierArgumentNode(var.Identifier);
		
		return new ExpressionArgumentNode(expression);
	}
	
	private IExpressionNode ParseExpression(ref int index) =>
		new ExpressionParser(Tokens, ContextualKeywords) { ReportRecovered = ReportRecovered }.Parse(ref index);
}