using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<FunctionSymbol, bool> _questionBodies = [];
	private readonly Dictionary<FunctionSymbol, IResolvedExpressionNode> _questionDeclarations = [];
	private readonly Dictionary<FunctionSymbol, IResolvedStatementNode> _questionStatements = [];
	private readonly HashSet<FunctionSymbol> _inlinedQuestions = [];
	
	public IResolvedExpressionNode Visit(QuestionExpressionNode node)
	{
		var operand = VisitNode(node.Value, null);
		if (IsInvalid(operand))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (operand.Type is NeverType)
			return operand;
		
		operand = AsPlace(operand);
		var declared = GetOperators(operand.Type, node.Op.Type).Where(static method => method.HasReceiver).ToList();
		if (declared.Count == 0)
			return Error(node, $"Cannot use '?' on '{operand.Type.Name}'");
		
		if (declared.FirstOrDefault(method => CanAccess(operand.Type, method.Function)) is not { } method)
			return Error(node, ReportHiddenMember(node.Op.SourceLocation, node.Op.Text,
				declared.Select(static method => method.Function)));
		
		var info = GetFunctionInfo(method, operand.Type);
		var function = info.Symbol;
		if (info.Signature.GetMode(0) != ParameterMode.Value || info.Signature.ReturnType is InvalidType ||
		    _signatures.FindInlineContext(function) is not { } declaration ||
		    FindQuestionSyntax(function) is not { } body || !IsSoundQuestionBody(function, declaration, body))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var context = CurrentResolutionContext;
		var caller = context.InlineReturn is { } outer ? outer.Caller : context.ContainingFunction;
		if (caller is null && context.InlineReturn is null)
			return Error(node, "Cannot use '?' outside functions");
		
		if (!_inlinedQuestions.Add(function))
			return Error(node, $"Cannot use '?' on '{operand.Type.Name}' in its own '?' operator");
		
		var self = new LocalVariableSymbol(new(TokenType.KeywordSelf, node.Op.SourceLocation, "self"), operand.Type,
			false) { IsSynthesized = true };
		
		var scope = Scope.Empty.With(self);
		if (!info.TypeArguments.IsDefaultOrEmpty)
		{
			foreach (var (parameter, argument) in function.TypeParameters.Zip(info.TypeArguments))
				scope = scope.With(parameter.Name, argument);
		}
		
		_resolutionContexts.Push(WithResolverState(declaration) with
		{
			ContainingFunction = info,
			LocalScope = scope,
			InlineReturn = context.InlineReturn ?? new(caller, node.Op.SourceLocation, operand.Type),
			RecordName = null
		});
		
		var answer = Gather(() => (
			Value: body is IExpressionNode expression ? VisitNode(expression, info.Signature.ReturnType) : null,
			Statement: body is IStatementNode statement ? VisitNode(statement) : null));
		
		UseOnly(answer, static finding => finding is not FoundDiagnostic { IsError: false });
		_resolutionContexts.Pop();
		_inlinedQuestions.Remove(function);
		
		return new ResolvedQuestionExpressionNode(info, self, CreateReceiver(operand, info), answer.Value.Value,
			answer.Value.Statement, node);
	}
	
	private ResolvedFunctionNode? ResolveQuestionDeclaration(FunctionSymbol function)
	{
		if (_signatures.FindInlineContext(function) is not { } declaration ||
		    FindQuestionSyntax(function) is not { } body)
			return null;
		
		IsSoundQuestionBody(function, declaration, body);
		if (_questionStatements.TryGetValue(function, out var resolvedStatement))
			return new ResolvedFunctionNode(_typePool.GetSignature(function), resolvedStatement,
				(FunctionNode)function.Syntax) { IsInline = true };
		
		if (!_questionDeclarations.TryGetValue(function, out var resolved))
			return null;
		
		var syntax = (FunctionNode)function.Syntax;
		var statement = (ExpressionStatementNode)syntax.Body!;
		var returned = new ResolvedReturnExpressionNode(resolved, statement.ExpressionNode);
		return new ResolvedFunctionNode(_typePool.GetSignature(function),
			new ResolvedExpressionStatementNode(returned, statement), syntax) { IsInline = true };
	}
	
	private static ISyntaxNode? FindQuestionSyntax(FunctionSymbol function) => function.Syntax switch
	{
		FunctionNode { Body: ExpressionStatementNode { ExpressionNode: ReturnExpressionNode { Value: { } value } } } =>
			value,
		FunctionNode { ReturnType: null, Body: { } body } => body,
		_ => null
	};
	
	private ResolutionContext WithResolverState(ResolutionContext declaration)
	{
		var current = CurrentResolutionContext;
		return declaration with
		{
			Diagnostics = Diagnostics,
			ExtSignatureTypes = current.ExtSignatureTypes,
			Containment = current.Containment,
			EvaluateConstant = current.EvaluateConstant,
			FindValueParameterUse = current.FindValueParameterUse,
			MarkUsed = current.MarkUsed,
			KeepType = current.KeepType,
			NoteSizeCheck = current.NoteSizeCheck,
			TrackInstance = current.TrackInstance,
			DeferConstraintCheck = current.DeferConstraintCheck,
			Capture = null
		};
	}
	
	private bool IsSoundQuestionBody(FunctionSymbol function, ResolutionContext declaration, ISyntaxNode body)
	{
		if (!_signatures.IsLocal(function))
			return true;
		
		if (_questionBodies.TryGetValue(function, out var isSound))
			return isSound;
		
		_questionBodies[function] = true;
		using var frame = Own(function);
		var info = _typePool.GetSignature(function);
		_resolutionContexts.Push(WithResolverState(declaration) with
		{
			ContainingFunction = info,
			LocalScope = info.Scope,
			TypeParameters = function.DeclaredTypeParameters,
			InlineReturn = new(null, body.SourceLocation)
		});
		
		isSound = Detach(() =>
		{
			var answer = Gather(() => InferLocals<object>(() => body is IExpressionNode expression
				? _questionDeclarations[function] = VisitNode(expression, info.Signature.ReturnType)
				: _questionStatements[function] = VisitNode((IStatementNode)body)));
			
			Use(answer);
			return !answer.HasErrors;
		});
		
		_resolutionContexts.Pop();
		_questionBodies[function] = isSound;
		return isSound;
	}
	
	private IResolvedExpressionNode ResolveInlineReturn(ReturnExpressionNode node, InlineReturn inline)
	{
		if (inline.Caller is not { } caller)
			return new ResolvedReturnExpressionNode(node.Value is { } open ? ResolveOpenReturn(open) : null, node)
				{ HasUnknownTarget = true };
		
		var returnType = caller.Signature.ReturnType;
		var returned = Ask(() => node.Value is not { } expression ? null
			: returnType is NeverType || returnType == NativeSymbols.Void ? VisitDiscarded(expression)
			: VisitNode(expression, returnType));
		
		var resolved = returned.Value;
		var isMismatched = returnType is NeverType ? resolved is not { Type: NeverType }
			: returnType == NativeSymbols.Void ? resolved is not (null or { Type: NeverType })
			: resolved is null;
		
		if (!returned.HasErrors && !isMismatched)
			return new ResolvedReturnExpressionNode(Use(returned), node) { IsInline = true };
		
		_visited.AddRange(returned.Findings.Parts);
		var function = DiagnosticReporter.DescribeFunction(caller.Symbol);
		var subject = DiagnosticReporter.DescribeFunction(caller.Symbol, true);
		Diagnostics.Add(new(DiagnosticSeverity.Error, inline.Site,
			$"Cannot use '?' on '{inline.Operand?.Name}' in {function}")
		{
			Hints =
			[
				returnType is NeverType ? $"{subject} never returns"
				: returnType == NativeSymbols.Void ? $"{subject} doesn't return a value"
				: $"{subject} returns '{returnType.Name}'"
			]
		});
		
		return new ResolvedInvalidExpressionNode(node);
	}
	
	private IResolvedExpressionNode ResolveOpenReturn(IExpressionNode value)
	{
		if (CurrentResolutionContext.ContainingType is EnumSymbol owner)
		{
			var guess = Ask(() => VisitNode(value, owner));
			if (!guess.HasErrors)
				return guess.Value;
			
			if (value is CallExpressionNode { Target: VarExpressionNode target } call &&
			    HasCase(owner, target.Identifier.Text))
				ReportUntypedErrors(guess.Findings, call.Arguments);
		}
		
		var untyped = Ask(() => VisitDiscarded(value));
		return untyped.HasErrors
			? new ResolvedInvalidExpressionNode(value) { Parts = [untyped.Value] }
			: untyped.Value;
	}
	
	// An error found with and without an expected type is real
	private void ReportUntypedErrors(Findings guessed, ImmutableArray<IExpressionNode> arguments)
	{
		foreach (var argument in arguments)
		{
			var untyped = Ask(() => VisitDiscarded(argument));
			foreach (var error in untyped.Findings.Errors)
			{
				var wasFoundBefore = guessed.Errors.Any(other =>
					other.SourceLocation == error.SourceLocation && other.Message == error.Message);
				
				if (wasFoundBefore)
					Diagnostics.Add(error);
			}
		}
	}
}