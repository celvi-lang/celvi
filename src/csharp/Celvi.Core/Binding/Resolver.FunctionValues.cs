using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private IResolvedExpressionNode? ResolveExplicitFunctionValue(IndexerExpressionNode node)
	{
		var context = CurrentResolutionContext;
		MethodSymbol[] methods;
		TypeSymbol? owner = null;
		switch (node.Target)
		{
			case VarExpressionNode variable:
				methods = AsMethods(GetFunctions(context.Resolve(variable.Identifier.Text)));
				break;
			
			case AccessExpressionNode access when context.ResolveModule(access.Target) is { } module:
				methods = AsMethods(GetFunctions(context.ResolveMember(module, access.Member.Text)));
				break;
			
			case AccessExpressionNode access when context.TryResolveExpressionAsType(access.Target) is { } type:
				owner = RequireTypeArguments(type, access.Target);
				if (owner is InvalidType)
					return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
				
				methods = FindAccessible(owner, FindStatics(owner, access.Member.Text));
				break;
			
			default:
				return null;
		}
		
		if (methods.Length == 0)
			return null;
		
		FunctionInfo[] declared =
		[
			..methods.Select(method =>
				owner is null ? GetFunctionInfo(method.Function) : GetFunctionInfo(method, owner))
		];
		
		if (ResolveTypeArguments(node, declared) is not { } typeArguments)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var name = GetName(node.Target);
		var infos = new List<FunctionInfo>();
		foreach (var info in declared)
		{
			var open = GetOpenTypeParameters(info);
			if (_typePool.CompleteArguments(open, typeArguments.Types) is not { } completed)
				continue;
			
			var arguments = SubstituteOwnerArguments(info, completed);
			
			if (ReportConstraintViolation(open, arguments, typeArguments.Locate, info) is { } violation)
				return Error(node, violation);
			
			infos.Add(InstantiateDeclared(info, arguments));
		}
		
		if (infos.Count > 0)
			return CreateFunctionGroup(node, name, [..infos]);
		
		var location = node.SourceLocation;
		return Error(node, methods is [var single]
			? ResolutionContext.ReportGenericArgumentCount(location, name, single.Function.DeclaredTypeParameters)
			: ReportOverloadArgumentCount(location, name, typeArguments.Types.Length));
	}
	
	private static Diagnostic ReportOverloadArgumentCount(SourceLocation location, string name, int count) =>
		new(DiagnosticSeverity.Error, location,
			$"No overload of '{name}' takes {ResolutionContext.DescribeGenericArguments(count)}");
	
	private FunctionSymbol[] GetFunctions(Symbol? symbol)
	{
		FunctionSymbol[] functions = symbol switch
		{
			FunctionSymbol f => [f],
			AmbiguousSymbol a when a.Candidates.All(static c => c is FunctionSymbol) =>
				RemoveShadowedImports([..a.Candidates.Cast<FunctionSymbol>()]),
			_ => []
		};
		
		foreach (var function in functions)
			MarkUsed(function);
		
		return functions;
	}
	
	private FunctionSymbol[] RemoveShadowedImports(FunctionSymbol[] functions)
	{
		var context = CurrentResolutionContext;
		var own = functions.Where(context.IsInModuleOf).Select(GetFunctionInfo).ToList();
		return own.Count == 0 || own.Count == functions.Length
			? functions
			:
			[
				..functions.Where(function => context.IsInModuleOf(function) ||
				                              !own.Any(info => HasSameParameters(info, GetFunctionInfo(function))))
			];
	}
	
	private static bool HasSameParameters(FunctionInfo a, FunctionInfo b) =>
		a.Signature.ParameterTypes.SequenceEqual(b.Signature.ParameterTypes) &&
		Enumerable.Range(0, a.Signature.ParameterTypes.Length)
			.All(i => a.Signature.GetMode(i) == b.Signature.GetMode(i));
	
	private static MethodSymbol[] AsMethods(FunctionSymbol[] functions) =>
		[..functions.Select(static function => new MethodSymbol(function.Name, function))];
	
	private IResolvedExpressionNode ResolveFunctionValue(IExpressionNode node, Symbol symbol)
	{
		var functions = GetFunctions(symbol);
		if (functions.Length == 0)
			return Error(node, $"Reference to '{GetName(node)}' is ambiguous");
		
		if (!functions.Any(IsUnfinished))
			return CreateFunctionGroup(node, GetName(node), [..functions.Select(GetFunctionInfo)]);
		
		RecordCallees(node, functions);
		return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
	}
	
	private ResolvedFunctionGroupExpressionNode ResolveFunctionValue(IExpressionNode node, MethodSymbol[] methods,
		TypeSymbol owner) =>
		CreateFunctionGroup(node, GetName(node), [..methods.Select(method => GetFunctionInfo(method, owner))]);
	
	private ResolvedFunctionGroupExpressionNode CreateFunctionGroup(IExpressionNode node, string name,
		FunctionInfo[] infos) => new(
		new FunctionGroupType(name, infos, infos is [var single] ? GetNaturalType(single).Name : name), node);
	
	private FunctionType GetArgumentFunctionType(FunctionInfo function) =>
		!function.Symbol.IsExternal && GetFunctionInfo(function.Symbol).MangledName is { } name
			? _typePool.GetLambdaType(GetNaturalType(function), function, name)
			: GetNaturalType(function);
	
	private FunctionType GetNaturalType(FunctionInfo function)
	{
		var signature = function.Signature;
		return _typePool.GetFunctionType(function.Symbol.IsExternal, signature.ParameterTypes,
			signature.ReturnType, signature.IsVariadic, signature.HasVariadicParameter);
	}
	
	private IResolvedExpressionNode MaterializeFunction(ResolvedFunctionGroupExpressionNode node, TypeSymbol target)
	{
		if (target is not FunctionType type || FindFunction(node.Group, type) is not { } function)
			return node;
		
		return ReferToFunction(node, function, type);
	}
	
	private IResolvedExpressionNode ReferToFunction(ResolvedFunctionGroupExpressionNode node, FunctionInfo function,
		FunctionType type)
	{
		if (function.Symbol.Syntax is FunctionNode { When: not null })
			return Retain(node, Error(node.Syntax, "Cannot use 'when' functions as values", NativeSymbols.Invalid));
		
		TrackFunctionUse(function, node.Syntax);
		return new ResolvedFunctionReferenceExpressionNode(function, type, node.Syntax);
	}
	
	private IResolvedExpressionNode MaterializeFunctionAsDefault(ResolvedFunctionGroupExpressionNode node)
	{
		var group = node.Group;
		if (group.Functions is not [var function])
			return Retain(node, Error(node.Syntax, $"Reference to '{group.FunctionName}' is ambiguous",
				NativeSymbols.Invalid));
		
		if (GetOpenTypeParameters(function) is { IsEmpty: false } open)
			return Retain(node, Error(node.Syntax, ReportInferenceFailure(new() { Missing = open }, group.FunctionName,
				node.Syntax.SourceLocation), NativeSymbols.Invalid));
		
		return ReferToFunction(node, function, GetArgumentFunctionType(function));
	}
	
	private FunctionInfo? FindFunction(FunctionGroupType group, FunctionType type)
	{
		if (group.Find(type) is { } exact)
			return exact;
		
		foreach (var function in group.Functions)
		{
			if (InferFunctionValue(function, type) is not { } result ||
			    ReportConstraintViolation(GetOpenTypeParameters(function), result.Arguments, _ => default, function)
				    is not null)
				continue;
			
			var instantiated = InstantiateDeclared(function, result.Arguments);
			if (FunctionGroupType.Matches(instantiated, type, true))
				return instantiated;
		}
		
		return null;
	}
	
	private InferenceResult? InferFunctionValue(FunctionInfo function, FunctionType type)
	{
		var signature = function.Signature;
		var open = GetOpenTypeParameters(function);
		if (open.IsEmpty || signature.ParameterTypes.Length != type.ParameterTypes.Length)
			return null;
		
		var inputs = signature.ParameterTypes
			.Select((parameter, i) => new InferenceInput(parameter, type.ParameterTypes[i]) { IsExact = true })
			.Append(new(signature.ReturnType, type.ReturnType) { IsExact = true });
		
		var result = _inference.Infer(open, inputs, null, null, GetOuterArguments(function));
		return result.Succeeded ? result : null;
	}
	
	private ResolvedInvalidExpressionNode ReportFunctionMismatch(ResolvedFunctionGroupExpressionNode node,
		TypeSymbol target)
	{
		var group = node.Group;
		if (group.Functions.Any(static function => function.Signature.ParameterTypes
			    .Append(function.Signature.ReturnType).Any(TypePool.ContainsInvalid)))
			return new ResolvedInvalidExpressionNode(node.Syntax, target);
		
		if (group.Functions is [var only] && target is FunctionType type &&
		    InferFunctionValue(only, type) is { } result &&
		    ReportConstraintViolation(GetOpenTypeParameters(only), result.Arguments,
			    _ => node.Syntax.SourceLocation, only) is { } violation)
			return Retain(node, Error(node.Syntax, violation, target));
		
		var message = group.Functions switch
		{
			[_] => $"Cannot convert type '{group.Name}' to '{target.Name}'",
			_ => $"No overload of '{group.FunctionName}' matches '{target.Name}'"
		};
		
		return Retain(node, Error(node.Syntax, message, target));
	}
}