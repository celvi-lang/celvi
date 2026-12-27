using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(LambdaExpressionNode node) =>
		ResolveLambda(node, CurrentExpectation.Type, open: CurrentExpectation.Open);
	
	private IResolvedExpressionNode ResolveLambda(LambdaExpressionNode node, TypeSymbol? expected,
		bool resolveBody = true, bool infersResult = false,
		IReadOnlyCollection<TypeParameterSymbol>? open = null)
	{
		var outer = CurrentResolutionContext;
		var target = expected as FunctionType;
		var hasInvalidTarget = expected is InvalidType;
		if (target is not null && target.ParameterTypes.Length != node.Parameters.Length)
			return Error(node, $"'{target.Name}' takes " +
			                   DescribeParameterCount(target.ParameterTypes.Length), expected);
		
		Diagnostics.AddRange(DiagnosticReporter.ReportDuplicates(node.Parameters.Select(static p => p.Identifier),
			static name => $"Parameter '{name}' is declared more than once"));
		
		if (node.EmptyParentheses is { } parentheses)
			Diagnostics.Add(new(DiagnosticSeverity.Hint, parentheses, "Redundant '()'")
			{
				Lint = Lints.Redundant,
				Fixes = [DiagnosticFix.RemoveExactly("Remove redundant '()'", parentheses)]
			});
		
		var types = new TypeSymbol[node.Parameters.Length];
		for (var i = 0; i < node.Parameters.Length; i++)
		{
			var parameter = node.Parameters[i];
			if (parameter.Type is { } typeNode)
				types[i] = outer.ResolveType(typeNode);
			else if (target is not null && IsKnown(target.ParameterTypes[i], open))
				types[i] = target.ParameterTypes[i];
			else if (hasInvalidTarget)
				types[i] = NativeSymbols.Invalid;
			else
			{
				Diagnostics.Add(new(DiagnosticSeverity.Error, parameter.Identifier.SourceLocation,
					$"Cannot infer the type of '{parameter.Identifier.Text}'"));
				
				types[i] = NativeSymbols.Invalid;
			}
		}
		
		var agrees = target is not null && types.Select((type, i) => type == target.ParameterTypes[i] ||
		                                                             !IsKnown(target.ParameterTypes[i], open))
			.All(static agrees => agrees);
		
		var takesVariadic = target is { HasVariadicParameter: true } && types[^1] == target.ParameterTypes[^1];
		var returnType = node.ReturnType is { } returnNode
			? outer.ResolveReturnType(returnNode)
			: hasInvalidTarget
				? NativeSymbols.Invalid
				: !agrees
					? NativeSymbols.Void
					: !infersResult && IsKnown(target!.ReturnType, open)
						? target.ReturnType
						: null;
		
		if (returnType is null)
		{
			if (node.ExpressionBody is not { } probe)
				return Error(node, "Cannot infer the return type", null);
			
			var probed = FindFrame(node, outer, types,
				IsKnown(target!.ReturnType, open) ? target.ReturnType : NativeSymbols.Void, takesVariadic);
			
			returnType = Ask(() => ResolveInLambda(probed,
				() => AsPlace(MaterializeAsDefault(VisitNode(probe, null))))).Value.Type;
		}
		
		foreach (var parameter in node.Parameters)
			RejectBuiltInName(parameter.Identifier);
		
		var frame = FindFrame(node, outer, types, returnType, takesVariadic);
		var info = frame.Info;
		var isInvalid = returnType is InvalidType || types.Any(static type => type is InvalidType);
		if (!resolveBody)
			return isInvalid ? new ResolvedInvalidExpressionNode(node, expected) : CreateLambdaGroup(info, node);
		
		var body = Gather(() => ResolveInLambda(frame, () => VisitNode(node.ExpressionBody is { } expression
			? returnType == NativeSymbols.Void
				? new ExpressionStatementNode(expression) { DiscardsValue = true }
				: new ExpressionStatementNode(new ReturnExpressionNode(expression.SourceLocation, expression))
			: node.BlockBody!)));
		
		Note(new ResolvedFunctionNode(info, Use(body), info.Symbol.Syntax));
		if (isInvalid)
			return new ResolvedInvalidExpressionNode(node, expected);
		
		var captures = body.Findings.Find<CaptureUse>()
			.Where(capture => capture.Frame == frame)
			.FirstOfEach(static capture => capture.Binding)
			.OrderBy(static capture => GetDeclarationStart(capture.Binding))
			.ToList();
		
		if (captures.Count == 0)
			return CreateLambdaGroup(info, node);
		
		info.Symbol.Captures = [..captures.Select(static capture => capture.Binding)];
		var type = _typePool.GetClosureType(info,
			[..captures.Select(static capture => ((PointerType)capture.Binding.Type).BaseType)],
			_typePool.GetFunctionType(false, types, returnType, false, takesVariadic), info.MangledName!);
		
		return new ResolvedClosureExpressionNode(info,
			[..captures.Select(capture => ResolveSymbolValue(capture.Use, capture.Binding.Captured!))], type, node);
	}
	
	private static int GetDeclarationStart(VariableSymbol variable) => variable switch
	{
		LocalVariableSymbol { Captured: { } captured } => GetDeclarationStart(captured),
		LocalVariableSymbol local => local.Identifier.SourceLocation.Range.Start,
		ParameterSymbol parameter => parameter.Definition.Range.Start,
		_ => 0
	};
	
	private ResolvedFunctionGroupExpressionNode CreateLambdaGroup(FunctionInfo info, LambdaExpressionNode node) =>
		new(new FunctionGroupType("fun", [info], GetNaturalType(info).Name), node);
	
	private bool ReportSingleMismatch(CallExpressionNode node, string name, ICallable original, ICallable? callable,
		IResolvedExpressionNode[] args, SourceLocation location)
	{
		if (FindSpread(node.Arguments) >= 0)
			return false;
		
		var hasRest = original.IsVariadic || original.HasVariadicParameter;
		var fixedCount = original.ParameterTypes.Length - (original.HasVariadicParameter ? 1 : 0);
		var minimum = fixedCount - (GetInfo(original)?.Signature.Defaults.Length ?? 0);
		if (args.Length < minimum || !hasRest && args.Length > fixedCount)
		{
			Diagnostics.Add(new(DiagnosticSeverity.Error, location,
				$"'{name}' takes {DescribeArgumentCount(minimum, hasRest ? null : fixedCount)}"));
			
			return true;
		}
		
		if (callable is null)
			return false;
		
		if (CurrentTargetType is { } target &&
		    ResolveCallable([callable], args, MaterializationMode.Overload).HasResult)
		{
			Diagnostics.Add(new(DiagnosticSeverity.Error, node.SourceLocation,
				HoldsDistinctClosures([callable.ReturnType, target])
					? "Cannot convert between different lambdas"
					: $"Cannot convert type '{callable.ReturnType.Name}' to '{target.Name}'"));
			
			return true;
		}
		
		for (var i = 0; i < Math.Min(args.Length, callable.ParameterTypes.Length); i++)
		{
			var parameterType = callable.ParameterTypes[i];
			if (MatchArg(args[i], parameterType, callable.GetMode(i), MaterializationMode.Overload).Cost !=
			    int.MaxValue)
				continue;
			
			return CoerceToType(args[i], parameterType) is ResolvedInvalidExpressionNode;
		}
		
		return false;
	}
	
	private static string DescribeArgumentCount(int minimum, int? maximum) => maximum switch
	{
		null => minimum == 1 ? "at least one argument" : $"at least {minimum} arguments",
		_ when maximum != minimum => $"{minimum} to {maximum} arguments",
		_ => minimum switch
		{
			0 => "no arguments",
			1 => "one argument",
			_ => $"{minimum} arguments"
		}
	};
	
	private static string DescribeParameterCount(int count) => count switch
	{
		0 => "no parameters",
		1 => "one parameter",
		_ => $"{count} parameters"
	};
	
	private static bool IsKnown(TypeSymbol type, IReadOnlyCollection<TypeParameterSymbol>? open) =>
		open is null || !TypePool.FindTypeParameters(type).Any(open.Contains);
	
	private LambdaFrame FindFrame(LambdaExpressionNode node, ResolutionContext outer, TypeSymbol[] types,
		TypeSymbol returnType, bool takesVariadic)
	{
		var key = (node, _typePool.GetFunctionType(false, types, returnType, false, takesVariadic), outer);
		if (keptAnswers.Lambdas.TryGetValue(key, out var known))
			return known;
		
		var info = CreateLambdaInfo(node, outer, types, returnType, takesVariadic);
		var created = new LambdaFrame(info, outer);
		created.Context = outer with
		{
			ContainingFunction = info,
			LocalScope = info.Scope,
			InlineReturn = null,
			Capture = name => outer.ResolveNear(name) is LocalVariableSymbol or ParameterSymbol or CapturedSymbol
				? new CapturedSymbol(name, created)
				: null
		};
		
		return keptAnswers.Lambdas[key] = created;
	}
	
	private FunctionInfo CreateLambdaInfo(LambdaExpressionNode node, ResolutionContext outer,
		IReadOnlyList<TypeSymbol> types, TypeSymbol returnType, bool takesVariadic)
	{
		var parameters = node.Parameters
			.Select(static parameter => new ParameterSymbol(parameter.Identifier))
			.ToList();
		
		var symbol = new FunctionSymbol($"lambda{++lambdaCount}", new LambdaDeclarationNode(node), Visibility.Private,
			outer.ContainingFunction, parameters, FunctionKind.Free)
		{
			TypeParameters = outer.ContainingFunction?.Symbol.TypeParameters ?? GetEnclosingTypeParameters(outer)
		};
		
		var signature = new FunctionSignature(types, returnType, hasVariadicParameter: takesVariadic);
		symbol.QualifiedName = outer.Qualify(symbol);
		var (mangledName, mangledBase) = outer.Mangle(symbol, signature);
		var info = new FunctionInfo(mangledName, symbol, signature, Scope.Empty.With(parameters), null, outer.File)
			{ MangledBase = mangledBase };
		
		_signatures.AddLambda(info);
		return info;
	}
	
	private static ImmutableArray<TypeParameterSymbol> GetEnclosingTypeParameters(ResolutionContext context) =>
	[
		..context.ContainingType is NamedTypeSymbol { IsGenericDefinition: true } type ? type.TypeParameters : [],
		..context.TypeParameters.IsDefault ? [] : context.TypeParameters
	];
	
	private T ResolveInLambda<T>(LambdaFrame frame, Func<T> resolve)
	{
		var holder = Containment?.EnterLambda();
		var result = ResolveIn(frame.Context, resolve);
		Containment?.ExitLambda(holder);
		return result;
	}
	
	private IResolvedExpressionNode ResolveCapture(VarExpressionNode node, CapturedSymbol symbol)
	{
		if (FindCapturedLocal(symbol) is { } local && survey?.Find(local) is { } open)
			return node == storeTarget || node == placeTarget
				? new ResolvedVarExpressionNode(local, local.Type, node)
				: Substitute(open);
		
		return Capture(symbol, node) is { } binding
			? ResolveSymbolValue(node, binding)
			: new ResolvedInvalidExpressionNode(node, CurrentTargetType);
	}
	
	private static LocalVariableSymbol? FindCapturedLocal(CapturedSymbol symbol) => symbol.Outer is CapturedSymbol outer
		? FindCapturedLocal(outer)
		: symbol.Outer as LocalVariableSymbol;
	
	private LocalVariableSymbol? Capture(CapturedSymbol symbol, VarExpressionNode node)
	{
		var frame = symbol.Frame;
		var name = symbol.Name;
		var captured = symbol.Outer is CapturedSymbol outer ? Capture(outer, node) : symbol.Outer as VariableSymbol;
		if (captured is null)
			return null;
		
		if (GetValueType(captured) is { } capturedType && DependsOnField(capturedType))
		{
			Diagnostics.Add(new(DiagnosticSeverity.Error, node.SourceLocation, $"Cannot use '{name}' in lambdas"));
			return null;
		}
		
		if (!frame.Bindings.TryGetValue(name, out var binding))
			frame.Bindings[name] = binding = new(node.Identifier,
				_typePool.GetPointerType(GetValueType(captured)!), false)
			{
				IsAlias = true,
				IsMutBinding = IsWritable(captured),
				Captured = captured
			};
		
		Note(new CaptureUse(frame, binding, node));
		return binding;
	}
	
	private static bool IsWritable(VariableSymbol variable) => variable switch
	{
		LocalVariableSymbol { Captured: not null } binding => binding.IsMutBinding,
		LocalVariableSymbol local => local is { IsAlias: false, IsMutable: true },
		ParameterSymbol parameter => parameter.Mode == ParameterMode.Value,
		_ => false
	};
}