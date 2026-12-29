using System.Collections.Immutable;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly List<IResolvedExpressionNode[]?> _callArguments = [];
	
	public IResolvedExpressionNode Visit(CallExpressionNode node)
	{
		if ((ResolveFit(node) ?? ResolvePackCall(node)) is { } packed)
			return packed;
		
		if (ExpandSplicedArguments(node) is { } expanded)
			return Visit(expanded);
		
		ProbeCall(node);
		_callArguments.Add(null);
		var result = VisitCall(node);
		var arguments = _callArguments[^1];
		_callArguments.RemoveAt(_callArguments.Count - 1);
		if (result is not ResolvedInvalidExpressionNode { Parts.IsEmpty: true } invalid)
			return result;
		
		var parts = ResolveAbandonedParts(node, arguments);
		return parts.Length > 0 ? invalid.With(parts) : result;
	}
	
	private ImmutableArray<IResolvedExpressionNode> ResolveAbandonedParts(CallExpressionNode node,
		IResolvedExpressionNode[]? arguments)
	{
		var parts = Ask(ImmutableArray<IResolvedExpressionNode> () =>
		[
			..node.Target is AccessExpressionNode { Target: var receiver }
				? [VisitNode(receiver, null)]
				: (IResolvedExpressionNode[])[],
			..arguments ?? node.Arguments.Select(argument => VisitNode(argument, NativeSymbols.Invalid))
		]);
		
		UseNames(parts);
		return [..parts.Value.Where(static part => part is not ResolvedInvalidExpressionNode { Parts.IsEmpty: true })];
	}
	
	private IResolvedExpressionNode VisitCall(CallExpressionNode node)
	{
		if (RejectOverloadedType(node) is { } overloaded)
			return overloaded;
		
		if (TryVisitFieldOf(node) is { } fieldOf)
			return fieldOf;
		
		if (TryVisitMethodCall(node) is { } methodCall)
			return methodCall;
		
		if (TryVisitPropertyRead(node) is { } propertyRead)
			return propertyRead;
		
		if (node.Target is IndexerExpressionNode indexer && ResolveInstantiation(indexer) is { } instantiated)
			return IsInvalid(instantiated) ? instantiated : VisitIndirectCall(node, instantiated);
		
		if (node.Target is VarExpressionNode callee && ResolveTargetCase(callee.Identifier, node) is { } targetCase)
			return targetCase;
		
		if (node.Target is AccessExpressionNode access && ResolveEnumType(access.Target) is { } enumType)
			return DeclaresNonCaseMember(enumType, access.Member.Text)
				? VisitStaticCall(node, access, ResolveStaticOwner(node, access, enumType))
				: VisitEnumCase(access, enumType, node);
		
		if (CurrentResolutionContext.TryResolveExpressionAsType(node.Target) is not { } targetType)
			return VisitFunctionCall(node);
		
		ProbeConstruction(node, targetType);
		if (node.Target is not IndexerExpressionNode &&
		    targetType is RecordSymbol { IsGenericDefinition: true } generic)
			return VisitInferredConstruction(node, generic);
		
		return RequireTypeArguments(targetType, node.Target) is InvalidType
			? new ResolvedInvalidExpressionNode(node, CurrentTargetType)
			: VisitTypeCall(node, targetType);
	}
	
	private IResolvedExpressionNode VisitFunctionCall(CallExpressionNode node)
	{
		var context = CurrentResolutionContext;
		Symbol? symbol;
		switch (node.Target)
		{
			case VarExpressionNode varExpr:
				ProbeName(varExpr.Identifier);
				symbol = context.Resolve(varExpr.Identifier.Text);
				if (symbol is not null)
					break;
				
				return Error(node, ReportUndefinedSymbol(node, varExpr.Identifier, varExpr.Identifier.SourceLocation));
			
			case AccessExpressionNode access when context.ResolveModule(access.Target) is { } module:
				ProbeMember(access, () => GetModuleCandidates(module));
				symbol = context.ResolveMember(module, access.Member.Text);
				break;
			
			case AccessExpressionNode access:
				return VisitMemberCall(node, access);
			
			case IndexerExpressionNode indexer:
				return VisitExplicitCall(node, indexer);
			
			default:
				return VisitIndirectCall(node, VisitNode(node.Target, null));
		}
		
		var functionSymbols = GetFunctions(symbol);
		if (functionSymbols.Length == 0)
			return VisitIndirectCall(node, VisitNode(node.Target, null));
		
		var candidates = functionSymbols.Select(GetFunctionInfo).Select(static info => new FunctionCallable(info));
		var hidden = node.Target switch
		{
			VarExpressionNode name => FindHiddenCallables(context.FindHiddenFunctions(name.Identifier.Text)),
			AccessExpressionNode access when context.ResolveModule(access.Target) is { } module =>
				FindHiddenCallables(context.FindHiddenMembers(module, access.Member.Text)),
			_ => []
		};
		
		return ResolveCall(node, GetName(node.Target), [..candidates], null, hidden: hidden);
	}
	
	private ICallable[] FindHiddenCallables(IEnumerable<FunctionSymbol> functions) =>
		[..functions.Select(GetFunctionInfo).Select(static info => new FunctionCallable(info))];
	
	private IResolvedExpressionNode VisitExplicitCall(CallExpressionNode node, IndexerExpressionNode indexer)
	{
		var context = CurrentResolutionContext;
		switch (indexer.Target)
		{
			case VarExpressionNode name when GetFunctions(context.Resolve(name.Identifier.Text)) is [_, ..] functions:
				return ResolveExplicitCall(node, indexer, name.Identifier.Text, [..functions.Select(GetFunctionInfo)],
					FindHiddenCallables(context.FindHiddenFunctions(name.Identifier.Text)));
			
			case AccessExpressionNode access when context.ResolveModule(access.Target) is { } module:
				return GetFunctions(context.ResolveMember(module, access.Member.Text)) is [_, ..] members
					? ResolveExplicitCall(node, indexer, GetName(access), [..members.Select(GetFunctionInfo)],
						FindHiddenCallables(context.FindHiddenMembers(module, access.Member.Text)))
					: VisitIndirectCall(node, VisitNode(indexer, null));
			
			case AccessExpressionNode access:
				return VisitMemberCall(node, access, indexer);
			
			default:
				return VisitIndirectCall(node, VisitNode(indexer, null));
		}
	}
	
	private IResolvedExpressionNode ResolveExplicitCall(CallExpressionNode node, IndexerExpressionNode indexer,
		string name, FunctionInfo[] functions, ICallable[]? hidden = null)
	{
		ICallable[] candidates = [..functions.Select(static info => new FunctionCallable(info))];
		return ResolveTypeArguments(indexer, functions) is { } typeArguments
			? ResolveCall(node, name, candidates, null, typeArguments, hidden)
			: RejectCall(node, candidates);
	}
	
	private static bool AgreesBeforeNever(ResolutionSet resolutionSet, IResolvedExpressionNode[] args)
	{
		var diverging = Array.FindIndex(args, static arg => arg.Type is NeverType);
		for (var i = 1; i < resolutionSet.Count; i++)
		{
			for (var j = 0; j < diverging; j++)
			{
				if (!IsSameConversion(resolutionSet[0].Arguments[j].Conversion,
					    resolutionSet[i].Arguments[j].Conversion))
					return false;
			}
		}
		
		return true;
	}
	
	private static bool IsSameConversion(Conversion? first, Conversion? second) => (first, second) switch
	{
		(null, null) => true,
		(FunctionConversion a, FunctionConversion b) => a.Function == b.Function,
		({ } a, { } b) => a.GetType() == b.GetType() && a.From == b.From && a.To == b.To,
		_ => false
	};
	
	private IResolvedExpressionNode ResolveCall(CallExpressionNode node, string functionName, ICallable[] candidates,
		IResolvedExpressionNode? receiver, TypeArgumentList? typeArguments = null, ICallable[]? hidden = null)
	{
		if (receiver is not null)
			candidates = ChooseReceivers(candidates, receiver);
		
		var result = ResolveCandidates(node, functionName, candidates, receiver, typeArguments, hidden);
		if (result is ResolvedInvalidExpressionNode)
			RecordCallees(node.Target, candidates);
		
		return result;
	}
	
	private IResolvedExpressionNode ResolveMethodCall(CallExpressionNode node, string name,
		IEnumerable<MethodSymbol> methods, TypeSymbol owner, IResolvedExpressionNode? receiver,
		IndexerExpressionNode? indexer)
	{
		ICallable[] candidates =
			[..methods.Select(method => new FunctionCallable(GetFunctionInfo(method, owner), receiver is not null))];
		
		if (indexer is null)
			return ResolveCall(node, name, candidates, receiver);
		
		return ResolveTypeArguments(indexer, candidates) is { } typeArguments
			? ResolveCall(node, name, candidates, receiver, typeArguments)
			: RejectCall(node, candidates);
	}
	
	private ICallable[] ChooseReceivers(ICallable[] candidates, IResolvedExpressionNode receiver)
	{
		var rejected = IsAddressable(receiver) && IsWritablePlace(receiver) ? ParameterMode.Imm : ParameterMode.Mut;
		var chosen = rejected == ParameterMode.Imm ? ParameterMode.Mut : ParameterMode.Imm;
		return
		[
			..candidates.Where(candidate => GetInfo(candidate) is not { } info ||
			                                info.Signature.GetMode(0) != rejected ||
			                                !candidates.Any(other => GetInfo(other) is { } pair &&
			                                                         pair.Signature.GetMode(0) == chosen &&
			                                                         TakeSameArguments(info, pair)))
		];
	}
	
	private bool TakeSameArguments(FunctionInfo first, FunctionInfo second)
	{
		var (mine, theirs) = (first.Symbol.DeclaredTypeParameters, second.Symbol.DeclaredTypeParameters);
		return mine.Length == theirs.Length &&
		       _typePool.SubstituteSignature(second.Signature, TypePool.CreateMap(theirs, mine)) is var signature &&
		       first.Signature.HasVariadicParameter == signature.HasVariadicParameter &&
		       first.Signature.ParameterTypes.Skip(1).SequenceEqual(signature.ParameterTypes.Skip(1));
	}
	
	private ResolvedInvalidExpressionNode RejectCall(CallExpressionNode node, ICallable[] candidates)
	{
		RecordCallees(node.Target, candidates);
		return new(node, CurrentTargetType);
	}
	
	private void RecordCallees(IExpressionNode target, IEnumerable<ICallable> candidates) => RecordCallees(target,
		candidates.Select(GetInfo).OfType<FunctionInfo>().Select(static info => info.Symbol));
	
	private void RecordCallees(IExpressionNode target, IEnumerable<FunctionSymbol> functions)
	{
		if (_recordName is null || FindCallName(target) is not { } name)
			return;
		
		foreach (var function in functions.ToOrderedSet())
			Record(name, function);
	}
	
	private static Token? FindCallName(IExpressionNode target) => target switch
	{
		VarExpressionNode variable => variable.Identifier,
		AccessExpressionNode access => access.Member,
		IndexerExpressionNode indexer => FindCallName(indexer.Target),
		_ => null
	};
	
	private IResolvedExpressionNode ResolveCandidates(CallExpressionNode node, string functionName,
		ICallable[] candidates, IResolvedExpressionNode? receiver, TypeArgumentList? typeArguments,
		ICallable[]? hidden)
	{
		var location = (node.Target is IndexerExpressionNode indexer ? indexer.Target : node.Target).SourceLocation;
		if (RejectSpread(node, candidates) is { } rejected)
			return rejected;
		
		var shaped = Shape(candidates, node.Arguments);
		var (args, resolutionSet) = Choose(Unspread(node.Arguments),
			[..shaped.Select(candidate => GetCallShape(candidate, typeArguments))],
			(index, values) => RateCall(shaped[index], functionName, values, typeArguments, location));
		
		if (AnyInvalid(args))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var isEndless = args.Any(static arg => arg.Type is NeverType);
		if (resolutionSet.IsAmbiguous && (!isEndless || !AgreesBeforeNever(resolutionSet, args)))
			return ReportAmbiguousCall(node, functionName, shaped, receiver, typeArguments, resolutionSet);
		
		if (!resolutionSet.HasResult)
			return RejectArguments(node, functionName, candidates, shaped, args, typeArguments, hidden ?? [], location);
		
		var resolution = resolutionSet[0];
		if (resolution.Callable is not FunctionCallable { Info: var info } callable)
			return ResolveOperationCall(node, args, resolution);
		
		if (info.Symbol.Syntax is NativeFStrPartNode fstrPart && receiver is not null)
			return new ResolvedFStrPartExpressionNode(info.Signature.ReturnType, receiver, info, fstrPart.Part,
				ApplyArgumentResolution(args, resolution)[0], node);
		
		var isErased = info.Symbol.Syntax is FunctionNode { When.IsActive: false };
		if (!isErased)
			TrackFunctionUse(info, node.Target);
		
		var resolvedArgs = ApplyArgumentResolution(args, resolution);
		if (callable.Form is { } form)
			CompleteArguments(resolvedArgs, info, form, node);
		
		if (receiver is not null)
			resolvedArgs.Insert(0, CreateReceiver(receiver, info));
		
		var result = new ResolvedFunctionCallExpressionNode(info, resolvedArgs, node);
		return isErased ? new ResolvedErasedCallExpressionNode(result) : result;
	}
	
	private CallableResolution? RateCall(ICallable candidate, string name, IResolvedExpressionNode[] args,
		TypeArgumentList? typeArguments, SourceLocation location) =>
		Specialize(candidate, name, args, typeArguments, location, []) is { } callable
			? Rate(callable, args, CurrentTargetType)
			: null;
	
	private IResolvedExpressionNode RejectArguments(CallExpressionNode node, string name, ICallable[] candidates,
		ICallable[] shaped, IResolvedExpressionNode[] args, TypeArgumentList? typeArguments, ICallable[] hidden,
		SourceLocation location)
	{
		if (candidates.Any(IsUnknown))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var failures = new List<Diagnostic>();
		var specialized = shaped
			.Select(candidate => Specialize(candidate, name, args, typeArguments, location, failures))
			.OfType<ICallable>()
			.ToArray();
		
		var needsTarget = specialized.Length == 0 && failures.Count > 0 && failures.All(_inferenceFailures.Contains);
		if (specialized.Length == 0 && shaped.Length == 1 && failures is [var failure])
		{
			Diagnostics.Add(AddAddresses(args, shaped, Accepts) is { } added
				? failure with { Fixes = [added] }
				: failure);
			
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType) { NeedsTargetType = needsTarget };
		}
		
		if (Shape(hidden, node.Arguments).Any(candidate =>
			    RateCall(candidate, name, args, typeArguments, location) is not null))
			return Error(node, CurrentResolutionContext.ReportHidden(name, location) ??
			                   DiagnosticReporter.ReportHidden(location, name,
				                   hidden.OfType<FunctionCallable>()
					                   .Max(static h => ModuleIndex.GetVisibility(h.Info.Symbol)),
				                   false));
		
		if (candidates is [var only])
			return ReportSingleMismatch(node, name, only, specialized is [var single] ? single : null, args, location)
				? new ResolvedInvalidExpressionNode(node, CurrentTargetType)
				: Error(node, $"'{name}' doesn't accept these arguments", node.Target);
		
		var error = Error(node, new Diagnostic(DiagnosticSeverity.Error, node.Target.SourceLocation,
			$"No overload of '{name}' accepts these arguments")
		{
			Fixes = AddAddresses(args, shaped, Accepts) is { } fix ? [fix] : []
		});
		
		return needsTarget ? new ResolvedInvalidExpressionNode(node, error.Type) { NeedsTargetType = true } : error;
		
		bool Accepts(IResolvedExpressionNode[] values) =>
			shaped.Any(candidate => RateCall(candidate, name, values, typeArguments, location) is not null);
	}
	
	private static IEnumerable<string> DescribeCandidates(SourceLocation location,
		IEnumerable<ICallable> candidates) => candidates
		.Select(static callable => GetInfo(callable)?.Symbol.Definition)
		.OfType<SourceLocation>()
		.Select(definition => (Other: definition.Source != location.Source,
			File: DescribeFile(location, definition), definition.GetLineColumn().Line))
		.OrderBy(static candidate => candidate.Other)
		.ThenBy(static candidate => candidate.File, StringComparer.Ordinal)
		.ThenBy(static candidate => candidate.Line)
		.Select(static candidate => candidate.Other
			? $"Candidate in '{candidate.File}' on line {candidate.Line}"
			: $"Candidate on line {candidate.Line}");
	
	private static string DescribeFile(SourceLocation from, SourceLocation definition) =>
		Path.GetDirectoryName(from.Source.FilePath) is { Length: > 0 } directory
			? Path.GetRelativePath(directory, definition.Source.FilePath).Replace('\\', '/')
			: Path.GetFileName(definition.Source.FilePath);
	
	private ResolvedInvalidExpressionNode ReportAmbiguousCall(CallExpressionNode node, string functionName,
		ICallable[] shaped, IResolvedExpressionNode? receiver, TypeArgumentList? typeArguments,
		ResolutionSet tied)
	{
		if (!node.Arguments.Any(IsDeferred))
			return ReportAmbiguity(node, functionName, tied.All.Select(static option => option.Callable));
		
		var succeeded = new List<ICallable>();
		var failures = new List<List<Diagnostic>>();
		foreach (var candidate in shaped)
		{
			var answer = Ask(() => ResolveCall(node, functionName, [candidate], receiver, typeArguments));
			if (!answer.HasErrors && !IsInvalid(answer.Value))
				succeeded.Add(candidate);
			else
				failures.Add([..answer.Findings.Errors]);
		}
		
		if (succeeded.Count > 0)
			return ReportAmbiguity(node, functionName,
				succeeded.Count > 1 ? succeeded : tied.All.Select(static option => option.Callable));
		
		var shared = failures[0]
			.FirstOfEach(static diagnostic => (diagnostic.SourceLocation, diagnostic.Message))
			.Where(diagnostic => failures.All(errors => errors.Any(other =>
				other.SourceLocation == diagnostic.SourceLocation && other.Message == diagnostic.Message)))
			.OrderBy(static diagnostic => diagnostic.SourceLocation.Range.Start)
			.ToList();
		
		if (shared.Count > 0)
		{
			Diagnostics.AddRange(shared);
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		}
		
		return Error(node, $"No overload of '{functionName}' accepts these arguments", node.Target);
	}
	
	private ResolvedInvalidExpressionNode ReportAmbiguity(CallExpressionNode node, string functionName,
		IEnumerable<ICallable> candidates)
	{
		ICallable[] tied = [..candidates];
		if (tied.Any(IsUnknown))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		return Error(node, new Diagnostic(DiagnosticSeverity.Error, node.Target.SourceLocation,
			$"Call to '{functionName}' is ambiguous")
		{
			Hints = [..DescribeCandidates(node.SourceLocation, tied)]
		});
	}
	
	private IResolvedExpressionNode VisitIndirectCall(CallExpressionNode node, IResolvedExpressionNode target)
	{
		if (survey is { } activeSurvey && target.Type is FunctionGroupType group &&
		    !activeSurvey.GetTracked(target).IsEmpty)
			return CallOpenFunction(node, target, group);
		
		if (target.Type is UntypedType)
			target = MaterializeAsDefault(target);
		
		var callee = AsPlace(target);
		target = ResolveCallTarget(callee);
		ICallable[] candidates = target.Type is FunctionType type ? [new FunctionTypeCallable(type)] : [];
		if (RejectSpread(node, candidates) is { } rejected)
			return rejected;
		
		candidates = Shape(candidates, node.Arguments);
		var (args, resolutionSet) = Choose(Unspread(node.Arguments),
			[..candidates.Select(static candidate => CreateShape(candidate, []))],
			(index, values) => Rate(candidates[index], values));
		
		if (IsInvalid(target) || AnyInvalid(args) || TypePool.ContainsInvalid(callee.Type))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (target.Type is not FunctionType functionType)
			return Error(node, $"Cannot call a value of type '{DescribeWrittenType(callee)}'", node.Target);
		
		if (!resolutionSet.HasResult && candidates is [var only] &&
		    ReportSingleMismatch(node, node.Target is VarExpressionNode or AccessExpressionNode
			    ? GetName(node.Target)
			    : callee.Type.Name, only, only, args, node.Target.SourceLocation))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (!resolutionSet.HasResult)
			return Error(node, $"'{callee.Type.Name}' doesn't accept these arguments", node.Target);
		
		var resolvedArgs = ApplyArgumentResolution(args, resolutionSet[0]);
		if (GetForm(resolutionSet[0].Callable) is { } form)
			CompleteArguments(resolvedArgs, functionType.ParameterTypes, [], form, node);
		
		return new ResolvedIndirectCallExpressionNode(target, resolvedArgs, functionType, node);
	}
	
	private IResolvedExpressionNode CallOpenFunction(CallExpressionNode node, IResolvedExpressionNode callee,
		FunctionGroupType group)
	{
		var call = ResolveCall(node, group.FunctionName,
			[..group.Functions.Select(static function => new FunctionCallable(function))], null);
		
		if (call is ResolvedFunctionCallExpressionNode { Function: var function })
			RecordMaterialization(callee, GetNaturalType(function));
		
		return call;
	}
	
	private IResolvedExpressionNode ResolveCallTarget(IResolvedExpressionNode callee, bool dereferences = true)
	{
		if (callee.Type is FunctionType)
			return callee;
		
		if (_typePool.GetCallableSignatures(callee.Type) is [var signature])
			return new ResolvedConversionExpressionNode(callee, new CallableConversion(callee.Type, signature),
				callee.Syntax);
		
		return dereferences && DereferencesForCall(callee.Type)
			? ResolveCallTarget(ResolveDereference(TokenType.OpStar, callee, callee.Syntax), false)
			: callee;
	}
	
	private bool DereferencesForCall(TypeSymbol type) =>
		TypePool.IsFatPointer(type) || FindDereference(type, ParameterMode.Value) is not null;
}