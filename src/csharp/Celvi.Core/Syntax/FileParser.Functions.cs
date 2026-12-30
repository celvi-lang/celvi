using System.Collections.Immutable;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Syntax;

public sealed partial class FileParser
{
	private FunctionNode? ParseFunction(ref int index, Token identifier, DeclarationModifiers modifiers,
		bool isExternal, List<TypeParameterNode> typeParameters, Token? externalName = null, Token? weak = null)
	{
		// When this is called, the identifier and fun keyword are already consumed
		// Caller is expected to resync in case of errors
		
		var errorsBefore = Diagnostics.ErrorCount;
		var (receiver, parameters, returnType, _) = ParseFunctionSignature(ref index, false, true);
		ImmutableArray<SpliceGroup> spliceGroups = [.._spliceGroups];
		WhenClause? when = null;
		if (IsOnSameLine(index) && Match(ref index, out var whenKeyword, TokenType.KeywordWhen) &&
		    ParseCondition(ref index) is { } condition)
			when = new(whenKeyword, condition);
		
		var headerErrors = Diagnostics.ErrorCount - errorsBefore;
		
		if (MatchOnLine(ref index, TokenType.OpFatArrow))
		{
			var arrow = Tokens[index - 1];
			if (ParseExpressionBody(ref index, returnType is null) is not { } statement)
				return null;
			
			return new(identifier, modifiers.Tokens, receiver, parameters, returnType, statement, isExternal)
			{
				Extent = Span(identifier, Tokens[index - 1]),
				BodyArrow = arrow,
				SpliceGroups = spliceGroups,
				Visibility = modifiers.Visibility,
				TypeParameters = [..typeParameters],
				When = when,
				ExternalName = externalName,
				Weak = weak
			};
		}
		
		if (!Match(ref index, out var openBraceToken, TokenType.OpOpenBrace) &&
		    !SkipToBody(ref index, out openBraceToken, "'=>' or '{'"))
		{
			SkipMissingBody(ref index, headerErrors);
			var bodiless = new FunctionNode(identifier, modifiers.Tokens, receiver, parameters, returnType, null,
				isExternal)
			{
				Extent = Span(identifier, Tokens[index - 1]),
				Visibility = modifiers.Visibility,
				TypeParameters = [..typeParameters],
				When = when,
				ExternalName = externalName,
				Weak = weak
			};
			
			if (!allowsMissingBodies && headerErrors == 0)
				_missingBodies.Add(bodiless);
			
			return bodiless;
		}
		
		if (ParseBlockStatement(ref index, openBraceToken) is not { } body)
			return null;
		
		return new(identifier, modifiers.Tokens, receiver, parameters, returnType, body, isExternal)
		{
			Extent = Span(identifier, Tokens[index - 1]),
			SpliceGroups = spliceGroups,
			Visibility = modifiers.Visibility,
			ExternalName = externalName,
			Weak = weak,
			TypeParameters = [..typeParameters],
			When = when
		};
	}
	
	private bool SkipToBody(ref int index, out Token openBrace, string expected)
	{
		openBrace = default;
		var skipped = index;
		SkipToLineEnd(ref skipped);
		if (skipped == index || !Match(ref skipped, out openBrace, TokenType.OpOpenBrace))
			return false;
		
		ReportExpected(index, expected);
		index = skipped;
		return true;
	}
	
	private void SkipMissingBody(ref int index, int headerErrors)
	{
		if (allowsMissingBodies && EndsMember(index))
			return;
		
		if (headerErrors == 0)
			ReportExpected(index, "'=>' or '{'");
		
		SkipMember(ref index);
	}
	
	private void SkipMember(ref int index)
	{
		while (!EndsMember(index))
			index++;
	}
	
	private bool EndsMember(int index) => EndsDeclaration(index) || Peek(index, TokenType.OpComma);
	
	private bool EndsDeclaration(int index) => !IsOnSameLine(index) || Peek(index, TokenType.OpCloseBrace);
	
	private int SkipExpressionBody(int start)
	{
		var braces = 0;
		var i = start;
		for (; !AtEnd(i); i++)
		{
			if (braces == 0 && (Peek(i, TokenType.OpCloseBrace) || i > start && StartsDeclarationOnLine(i)))
				break;
			
			if (Peek(i, TokenType.OpOpenBrace))
				braces++;
			else if (Peek(i, TokenType.OpCloseBrace))
				braces--;
		}
		
		return i;
	}
	
	private IStatementNode? ParseExpressionBody(ref int index, bool discardsValue)
	{
		if (discardsValue && Match(ref index, out var matchToken, TokenType.KeywordMatch))
			return ParseMatchStatement(ref index, matchToken);
		
		var start = index;
		var errorsBefore = Diagnostics.ErrorCount;
		IStatementNode body;
		try
		{
			var expression = ParseExpression(ref index);
			body = discardsValue
				? new ExpressionStatementNode(expression) { DiscardsValue = true }
				: new ExpressionStatementNode(new ReturnExpressionNode(expression.SourceLocation, expression)
				{
					IsExpressionBody = true
				});
		}
		catch (ParseException e)
		{
			AddParseError(e);
			index = SkipExpressionBody(start);
			body = new BrokenStatementNode(Span(Tokens[start], Tokens[Math.Max(index - 1, start)]), null, false);
		}
		
		ReportLexicalErrors(start, index);
		if (Diagnostics.ErrorCount == errorsBefore)
			return body;
		
		_brokenStatements.Add(body);
		attributedErrors += Diagnostics.ErrorCount - errorsBefore;
		return body;
	}
	
	private bool StartsGlobalType(int index) => StartsType(index) && IsOnSameLine(index + 1) &&
	                                            Tokens[index + 1].Type is TokenType.OpOpenBracket or TokenType.OpDot
		                                            or TokenType.OpEqual;
	
	private GlobalNode? ParseGlobal(ref int index, Token identifier, DeclarationModifiers modifiers,
		Token? writtenKeyword, bool isExternal = false, Token? externalName = null)
	{
		var errors = Diagnostics.ErrorCount;
		if (writtenKeyword is null)
			ReportExpected(index, "'const', 'val' or 'var'");
		
		var keyword = writtenKeyword ?? CreateMissingKeyword(index);
		var type = ParseValueType(ref index);
		IExpressionNode? initializer = null;
		if (MatchOnLine(ref index, TokenType.OpEqual))
		{
			if (StartsValue(index))
				initializer = ParseInitializer(ref index);
			else
				ReportExpected(index, "an expression");
		}
		else if (Diagnostics.ErrorCount == errors &&
		         (!allowsMissingBodies || keyword.Type != TokenType.KeywordConst))
		{
			ReportExpected(index, "'=' and an initial value");
		}
		
		if (initializer is null && Diagnostics.ErrorCount > errors)
		{
			while (!EndsDeclaration(index) && !Peek(index, TokenType.OpOpenBrace))
				index++;
			
			if (!EndsDeclaration(index) || writtenKeyword is null && Peek(index, TokenType.OpOpenBrace))
				return null;
		}
		
		return new(identifier, keyword, type, initializer)
		{
			Extent = Span(identifier, Tokens[index - 1]),
			Visibility = modifiers.Visibility,
			WriteVisibility = modifiers.WriteVisibility,
			IsExternal = isExternal,
			ExternalName = externalName
		};
	}
	
	private Token CreateMissingKeyword(int index)
	{
		var (source, range) = Tokens[index].SourceLocation;
		return new(TokenType.KeywordVal, source, new(range.Start, range.Start), "val");
	}
	
	private IExpressionNode? ParseInitializer(ref int index)
	{
		var start = index;
		try
		{
			return ParseExpression(ref index);
		}
		catch (ParseException e)
		{
			AddParseError(e);
			index = SkipExpressionBody(start);
			return null;
		}
	}
	
	private ITypeNode ParseValueType(ref int index)
	{
		if (!IsOnSameLine(index))
		{
			ReportExpected(index, "a type");
			return MissingType(index);
		}
		
		var errors = Diagnostics.ErrorCount;
		var type = ParseRecoveredType(ref index);
		if (Diagnostics.ErrorCount > errors)
			SkipBrokenType(ref index);
		
		return type;
	}
	
	private void SkipBrokenType(ref int index)
	{
		var depth = 0;
		for (; IsOnSameLine(index); index++)
		{
			switch (Tokens[index].Type)
			{
				case TokenType.OpEqual or TokenType.OpComma or TokenType.OpCloseBrace when depth == 0:
					return;
				
				case TokenType.OpOpenParen or TokenType.OpOpenBracket:
					depth++;
					break;
				
				case TokenType.OpCloseParen or TokenType.OpCloseBracket:
					depth = Math.Max(depth - 1, 0);
					break;
			}
		}
	}
	
	private bool StartsValue(int index) => !Peek(index, TokenType.OpCloseBrace) &&
	                                       (IsOnSameLine(index) || !AtEnd(index) && !StartsDeclarationOnLine(index));
	
	private bool EndsListItem(int index, TokenType close) =>
		AtEnd(index) || Peek(index, close) || Peek(index, TokenType.OpComma);
	
	private static bool IsExternalIdentifier(string name) =>
		!char.IsAsciiDigit(name[0]) && name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_');
	
	private Token? ParseExternalName(ref int index)
	{
		if (!Match(ref index, TokenType.OpOpenParen))
		{
			ReportExpected(index, "'('");
			return null;
		}
		
		if (!Match(ref index, out var name, TokenType.StringLiteral) || name.Suffix is not null)
		{
			ReportExpected(index, "a name");
			return null;
		}
		
		if (!Match(ref index, TokenType.OpCloseParen))
		{
			ReportExpected(index, "')'");
			return null;
		}
		
		if (name.Text.Length == 0)
			Report(name, "Cannot use empty 'ext' names");
		else if (!IsExternalIdentifier(name.Text))
			Report(name, $"Cannot use '{name.Text}' as an 'ext' name");
		
		return name;
	}
	
	private GlobalNode? ParseStaticField(ref int index, Token identifier, DeclarationModifiers modifiers, Token keyword)
	{
		if (keyword.Type is TokenType.KeywordVal or TokenType.KeywordConst)
			RejectWriteRestriction(modifiers, $"'{keyword.Text}' fields");
		
		return ParseDeclaration(ref index, identifier, "field",
			(ref i) => ParseGlobal(ref i, identifier, modifiers, keyword));
	}
	
	private IDeclarationNode? ParseExternalDeclaration(ref int index, Token? origin, Token? block)
	{
		Token identifier;
		if (StartsContextualName(index))
			identifier = Tokens[index++];
		else if (!Match(ref index, out identifier, _topLevelContextualKeywords, TokenType.Identifier))
		{
			if (IsReservedWord(index))
				Report(Tokens[index], DescribeReservedWord(Tokens[index]));
			else
				ReportExpectedHere(index, "a name");
			
			return null;
		}
		
		RejectReservedName(identifier);
		if (!RejectTypeParameters(ref index, "ext functions"))
			return null;
		
		if (!Match(ref index, TokenType.OpColon))
		{
			ReportExpected(index, "':'");
			return null;
		}
		
		var modifiers = ParseDeclarationModifiers(ref index, block);
		Token? externalName = null;
		if (Match(ref index, _topLevelContextualKeywords, TokenType.KeywordExt))
		{
			externalName = ParseExternalName(ref index);
			if (externalName is null)
				return null;
		}
		
		if (Match(ref index, out var keyword, _externalBindingKeywords))
		{
			var type = ParseValueType(ref index);
			if (Match(ref index, out var equals, TokenType.OpEqual))
			{
				Report(equals, "Cannot initialize values in 'ext' blocks");
				if (StartsValue(index))
					ParseExpression(ref index);
			}
			
			return new GlobalNode(identifier, keyword, type, null)
			{
				Visibility = modifiers.Visibility,
				WriteVisibility = modifiers.WriteVisibility,
				IsExternal = true,
				ExternalName = externalName,
				Origin = origin?.Text,
				OriginLocation = origin?.SourceLocation
			};
		}
		
		if (!Match(ref index, TokenType.KeywordFun))
		{
			ReportExpected(index, "'fun', 'val' or 'var'");
			return null;
		}
		
		var (_, parameters, returnType, isVariadic) = ParseFunctionSignature(ref index, true, false);
		RejectWhen(ref index, "'ext' functions");
		RejectExternalBody(ref index);
		if (!EndsMember(index) && IsStray(Tokens[index]))
		{
			ReportUnexpected(Tokens[index]);
			SkipMember(ref index);
		}
		
		return new ExternalFunctionNode(identifier, modifiers.Tokens, parameters, returnType, isVariadic, origin)
		{
			Visibility = modifiers.Visibility,
			ExternalName = externalName
		};
	}
	
	private List<ParameterNode> ParseParameters(ref int index) =>
		ParseParameters(ref index, false, false, out _, out _);
	
	private List<ParameterNode> ParseParameters(ref int index, bool allowVariadic, bool allowReceiver,
		out bool isVariadic, out ReceiverNode? receiver)
	{
		isVariadic = false;
		receiver = null;
		var parameters = new List<ParameterNode>();
		
		// Parentheses are optional for function declarations
		if (Match(ref index, out var openParen, TokenType.OpOpenParen))
		{
			receiver = allowReceiver ? ParseReceiver(ref index) : null;
			if (Match(ref index, TokenType.OpCloseParen))
				return parameters;
			
			if (receiver is not null && !Match(ref index, TokenType.OpComma))
			{
				if (!IsOnSameLine(index))
				{
					ReportExpected(index, "',' or ')'", openParen);
					return parameters;
				}
				
				if (Peek(index, TokenType.OpColon))
					Report(Tokens[index], "Cannot declare a type for 'self'");
				else
					ReportExpected(index, "',' or ')'", openParen);
				
				SkipParameters(ref index);
				return parameters;
			}
			
			if (receiver is not null && RejectTrailingComma(index, Tokens[index - 1], TokenType.OpCloseParen) &&
			    Match(ref index, TokenType.OpCloseParen))
				return parameters;
			
			var errors = Diagnostics.ErrorCount;
			parameters.AddRange(ParseParameterList(ref index, allowVariadic, out isVariadic));
			if (!Match(ref index, TokenType.OpCloseParen))
			{
				if (Diagnostics.ErrorCount == errors)
					ReportExpected(index, parameters.Count > 0 ? "',' or ')'" : "')'", openParen);
				
				SkipParameters(ref index);
			}
		}
		
		return parameters;
	}
	
	private void ReportEmptyParentheses(int start, int end)
	{
		if (end != start + 2 || Tokens[start].Type != TokenType.OpOpenParen ||
		    Tokens[start + 1].Type != TokenType.OpCloseParen)
			return;
		
		var (source, range) = Tokens[start].SourceLocation;
		var parentheses = new SourceLocation(source, range.Join(Tokens[start + 1].SourceLocation.Range));
		Diagnostics.Add(new(DiagnosticSeverity.Hint, parentheses, "Redundant '()'")
		{
			Lint = Lints.Redundant,
			Fixes = [DiagnosticFix.RemoveExactly("Remove redundant '()'", parentheses)]
		});
	}
	
	private (ReceiverNode? Receiver, List<ParameterNode> Parameters, ITypeNode? ReturnType, bool IsVariadic)
		ParseFunctionSignature(ref int index, bool allowVariadic, bool allowReceiver)
	{
		if (!Peek(index, TokenType.OpArrow) && !Peek(index, TokenType.OpFatArrow))
			SkipStray(ref index, TokenType.OpOpenParen);
		
		_spliceGroups.Clear();
		var start = index;
		var parameters = ParseParameters(ref index, allowVariadic, allowReceiver, out var isVariadic, out var receiver);
		ReportEmptyParentheses(start, index);
		
		SkipJunkBefore(ref index, TokenType.OpArrow);
		var returnType = Match(ref index, TokenType.OpArrow) ? ParseRecoveredType(ref index) : null;
		return (receiver, parameters, returnType, isVariadic);
	}
	
	private ReceiverNode? ParseReceiver(ref int index)
	{
		var start = index;
		Token? mode = Match(ref index, out var keyword, TokenSets.ReceiverModes) ? keyword : null;
		if (Match(ref index, out var self, TokenType.KeywordSelf))
			return new(mode, self);
		
		index = start;
		return null;
	}
	
	private List<ParameterNode> ParseParameterList(ref int index, bool allowVariadic, out bool isVariadic)
	{
		isVariadic = false;
		var result = new List<ParameterNode>();
		do
		{
			if (allowVariadic && EndsWithEllipsis(index))
			{
				if (result.Count == 0)
					Report(Tokens[index], "Expected a parameter before '...'");
				
				index++;
				isVariadic = true;
				break;
			}
			
			if (StartsMemberDeclaration(index) || EndsParameterLine(index))
				break;
			
			var start = index;
			var errors = Diagnostics.ErrorCount;
			if (StartsSplice(index))
				ParseSplice(ref index, result);
			else if (ParseParameter(ref index) is { } parameter)
				result.Add(parameter);
			
			SkipBrokenEntry(ref index, start, errors, TokenType.OpCloseParen);
		} while (MatchSeparator(ref index, TokenType.OpCloseParen));
		
		return result;
	}
	
	private bool StartsSplice(int index) =>
		Peek(index, TokenType.OpDotDotDot) && Peek(index + 1, TokenType.Identifier) && Peek(index + 2, TokenType.OpDot);
	
	private void ParseSplice(ref int index, List<ParameterNode> result)
	{
		var dots = Tokens[index++];
		var source = ParseExpression(ref index);
		Token? name = IsOnSameLine(index) && Match(ref index, out var written, TokenType.Identifier) ? written : null;
		var group = new SpliceGroup(name, source, Span(dots, Tokens[index - 1]));
		var expansion = Expand(source, ExpandSplice);
		if (expansion.Error is { } error)
		{
			Report(Tokens[index - 1] with { SourceLocation = group.SourceLocation }, error);
			_spliceGroups.Add(group);
			return;
		}
		
		ImmutableArray<ParameterNode> parameters =
		[
			..expansion.Parameters.Select((parameter, k) =>
				new ParameterNode(new(TokenType.Identifier, group.SourceLocation, parameter.Name),
					new SplicedTypeNode(group, k), null) { Splice = group })
		];
		
		group.Parameters = parameters;
		group.IsPack = expansion.IsPack;
		_spliceGroups.Add(group);
		result.AddRange(parameters);
	}
	
	private bool EndsWithEllipsis(int index) => Peek(index, TokenType.OpDotDotDot) &&
	                                            !(IsOnSameLine(index + 1) && Peek(index + 1, TokenType.Identifier));
	
	private bool EndsParameterLine(int index) =>
		!IsOnSameLine(index) && (AtEnd(index) || Tokens[index].Type is TokenType.OpOpenBrace or
			TokenType.OpCloseBrace or TokenType.OpFatArrow or TokenType.OpArrow || StartsMemberDeclaration(index));
	
	private ParameterNode? ParseParameter(ref int index)
	{
		var attributes = ParseAttributes(ref index);
		var parameter = ParseParameterBody(ref index);
		if (parameter is not null && attributes.Count > 0)
			parameter.Attributes = [..attributes];
		
		return parameter;
	}
	
	private ParameterNode? ParseParameterBody(ref int index)
	{
		Token? ellipsis = Match(ref index, out var dots, TokenType.OpDotDotDot) ? dots : null;
		
		if (!Match(ref index, out var identifier, TokenType.Identifier))
		{
			if (IsOnSameLine(index) && IsReservedWord(index))
				Report(Tokens[index], DescribeReservedWord(Tokens[index]));
			else
				ReportExpected(index, "a parameter name");
			
			return null;
		}
		
		if (!Match(ref index, TokenType.OpColon))
		{
			ReportExpected(index, "':' and a type");
			return new(identifier, MissingType(index), null) { Ellipsis = ellipsis };
		}
		
		RejectBuiltInName(identifier);
		
		var type = ParseRecoveredType(ref index);
		
		if (!Match(ref index, TokenType.OpEqual))
			return new(identifier, type, null) { Ellipsis = ellipsis };
		
		if (EndsListItem(index, TokenType.OpCloseParen))
		{
			ReportExpected(index, "an expression");
			return new(identifier, type, null) { Ellipsis = ellipsis };
		}
		
		var defaultValue = ParseParameterDefault(ref index);
		return new(identifier, type, defaultValue) { Ellipsis = ellipsis };
	}
	
	private void SkipParameters(ref int index)
	{
		while (IsOnSameLine(index) && Tokens[index].Type is not (TokenType.OpOpenBrace or TokenType.OpCloseBrace or
			       TokenType.OpFatArrow or TokenType.OpArrow))
		{
			if (Match(ref index, TokenType.OpCloseParen))
				return;
			
			index++;
		}
	}
	
	private void SkipBrokenEntry(ref int index, int start, int errors, TokenType close)
	{
		if (Diagnostics.ErrorCount == errors)
			return;
		
		var depth = 0;
		for (var i = start; i < index; i++)
		{
			if (Peek(i, TokenType.OpOpenParen) || Peek(i, TokenType.OpOpenBracket))
				depth++;
			else if (Peek(i, TokenType.OpCloseParen) || Peek(i, TokenType.OpCloseBracket))
				depth--;
		}
		
		index = FindEntryEnd(index, depth, close) ?? FindEntryEnd(index, 0, close) ?? index;
	}
	
	private int? FindEntryEnd(int index, int depth, TokenType close)
	{
		for (var i = index; !AtEnd(i) && (i == index || !StartsDeclarationOnLine(i)); i++)
		{
			switch (Tokens[i].Type)
			{
				case var type when depth == 0 && (type == TokenType.OpComma || type == close):
					return i;
				
				case TokenType.OpOpenParen or TokenType.OpOpenBracket:
					depth++;
					break;
				
				case TokenType.OpCloseParen or TokenType.OpCloseBracket:
					depth = Math.Max(depth - 1, 0);
					break;
				
				case TokenType.OpOpenBrace or TokenType.OpCloseBrace or TokenType.OpFatArrow when depth == 0:
					return null;
			}
		}
		
		return null;
	}
	
	private ITypeNode ParseRecoveredType(ref int index)
	{
		if (!IsOnSameLine(index))
		{
			ReportExpected(index, "a type");
			return MissingType(index);
		}
		
		try
		{
			return ParseType(ref index);
		}
		catch (ParseException e)
		{
			AddParseError(e);
			return MissingType(index);
		}
	}
	
	private MissingTypeNode MissingType(int index)
	{
		var (source, range) = Tokens[index - 1].SourceLocation;
		return new(new(source, new TextRange(range.End, range.End)));
	}
}