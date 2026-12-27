using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly PatternCoverage _coverage;
	
	public IResolvedStatementNode Visit(MatchStatementNode node)
	{
		var (value, matchedType, isMetadata, isMut, ownsValue) =
			ResolveSubject(node.Value, [..node.Arms.SelectMany(static arm => arm.Patterns)]);
		
		var arms = new List<ResolvedMatchArm>(node.Arms.Length);
		var summaries = new List<MatchArmSummary>(node.Arms.Length);
		foreach (var arm in node.Arms)
		{
			var (patterns, bindings, guard) = ResolveArm(node.Value, value.Type, arm.Patterns, arm.Guard, isMetadata,
				isMut, ownsValue);
			
			ReportWholeBody(arm.Body);
			arms.Add(new ResolvedMatchArm(patterns, guard,
				WithNarrowings(guard, true, () => VisitInScope(arm.Body, GetArmScope(bindings, guard)))));
			
			summaries.AddRange(SummarizeArm(arm.Patterns, patterns, guard, matchedType, arm.SourceLocation));
		}
		
		ReportArmConflicts(summaries);
		ReportUnreachableElse(value.Type, summaries,
			arms.Where(static arm => arm.Guard is null).SelectMany(static arm => arm.Patterns));
		
		var bindsMut = isMut || arms.Any(static arm => arm.Patterns.Any(static pattern => pattern.HasMutBindings));
		return new ResolvedMatchStatementNode(value, arms, bindsMut, ownsValue, node);
	}
	
	public IResolvedExpressionNode Visit(MatchExpressionNode node)
	{
		var expectation = CurrentExpectation;
		var target = CurrentTargetType;
		var hint = target is null ? ExpectedType : null;
		var (value, subjectType, isMetadata, isMut, ownsValue) =
			ResolveSubject(node.Value, [..node.Arms.SelectMany(static arm => arm.Patterns)]);
		
		var patterns = new List<List<ResolvedPattern>>(node.Arms.Length);
		var guards = new List<IResolvedExpressionNode?>(node.Arms.Length);
		var values = new IResolvedExpressionNode?[node.Arms.Length];
		var summaries = new List<MatchArmSummary>(node.Arms.Length);
		var bare = new List<(int Index, IExpressionNode Value, IEnumerable<LocalVariableSymbol?> Bindings)>();
		for (var i = 0; i < node.Arms.Length; i++)
		{
			var arm = node.Arms[i];
			var (armPatterns, bindings, guard) = ResolveArm(node.Value, value.Type, arm.Patterns, arm.Guard, isMetadata,
				isMut, ownsValue);
			
			var scope = GetArmScope(bindings, guard);
			patterns.Add(armPatterns);
			guards.Add(guard);
			if (arm.Value is not { } armValue)
				values[i] = new ResolvedInvalidExpressionNode(node);
			else if (target is null && IsBareArm(arm))
				bare.Add((i, armValue, scope));
			else
				values[i] = WithNarrowings(guard, true, () => VisitInScope(armValue, scope, expectation));
			
			summaries.AddRange(SummarizeArm(arm.Patterns, armPatterns, guard, subjectType, arm.SourceLocation));
		}
		
		List<TypeSymbol> peers =
		[
			..values.OfType<IResolvedExpressionNode>().Select(static value => value.Type),
			..hint is null ? [] : new[] { hint }
		];
		
		foreach (var (i, armValue, bindings) in bare)
			values[i] = VisitCaseName(armValue, peers) ??
			            WithNarrowings(guards[i], true,
				            () => VisitInScope(armValue, bindings, new(FindPeer(armValue, peers), false)));
		
		ReportArmConflicts(summaries);
		var unguarded = patterns.Where((_, i) => guards[i] is null).SelectMany(static armPatterns => armPatterns)
			.ToList();
		
		ReportUnreachableElse(value.Type, summaries, unguarded);
		if (!summaries.Any(static arm => arm.IsElse || arm.IsFailed) && !IsInvalid(value))
			ReportUncovered(node, subjectType, unguarded);
		
		var arms = values
			.Select(value => hint is not null && TakesHint(value!, hint) ? MaterializeExpression(value!, hint) : value!)
			.ToList();
		
		var valued = arms.Where(static arm => arm.Type is not NeverType).ToList();
		var type = target ??
		           (valued is [{ Type: UntypedType and not UntypedUndefType } first, ..] &&
		            valued.All(arm => arm.Type == first.Type)
			           ? first.Type
			           : UnifyTypes(arms));
		
		if (type is null)
		{
			Diagnostics.Error(node.Keyword.SourceLocation,
				HoldsDistinctClosures(arms.Select(static v => v.Type))
					? "The arms of this match are different lambdas"
					: $"The arms of this match have incompatible types: {JoinTypeNames(arms)}");
			
			type = NativeSymbols.Invalid;
		}
		
		var resolved = arms.Select((v, i) => new ResolvedMatchExpressionArm(patterns[i], guards[i],
			type is UntypedType ? SettleOpenArm(v, type) : CoerceToType(v, type)));
		
		var bindsMut = isMut || patterns.Any(static armPatterns => armPatterns.Any(static p => p.HasMutBindings));
		return new ResolvedMatchExpressionNode(value, resolved, bindsMut, ownsValue, type, node);
	}
	
	private IResolvedExpressionNode HoldForBindings(IResolvedExpressionNode value, IEnumerable<PatternNode> patterns)
	{
		if (IsInvalid(value) || !patterns.Any(BindsPointers) || IsAddressable(value))
			return value;
		
		if (IsTemporary(value))
			return HoldValue(value);
		
		Diagnostics.Error(value.Syntax.SourceLocation, $"Cannot take the address of {Rules.DescribeUnstored(value)}");
		return value;
	}
	
	private (List<ResolvedPattern> Patterns, List<LocalVariableSymbol?> Bindings) ResolveArmPatterns(
		ImmutableArray<PatternNode> syntax, TypeSymbol subjectType, bool isMut, bool ownsValue)
	{
		var patterns = new List<ResolvedPattern>();
		var bindings = new List<LocalVariableSymbol?>();
		foreach (var pattern in syntax)
		{
			if (ResolveTopPattern(pattern, subjectType, isMut, ownsValue) is { } resolved)
			{
				patterns.Add(resolved);
				bindings.AddRange(resolved.AllBindings);
			}
			else
			{
				bindings.AddRange(CreateBindings(pattern, isMut, ownsValue));
			}
		}
		
		if (syntax.Length > 1)
		{
			foreach (var binding in bindings.OfType<LocalVariableSymbol>())
				Diagnostics.Error(binding.Identifier.SourceLocation, "Cannot bind names in arms with several patterns");
		}
		
		return (patterns, bindings);
	}
	
	private (List<ResolvedPattern> Patterns, List<LocalVariableSymbol?> Bindings, IResolvedExpressionNode? Guard)
		ResolveArm(IExpressionNode subject, TypeSymbol subjectType, ImmutableArray<PatternNode> syntax,
			IExpressionNode? guardSyntax, bool isMetadata, bool isMut, bool ownsValue)
	{
		if (isMetadata)
		{
			var (metadataPatterns, metadataGuard) = ResolveMetadataArm(subject, syntax, guardSyntax);
			return (metadataPatterns, [], metadataGuard);
		}
		
		foreach (var hash in syntax.Select(static pattern => pattern.Hash).OfType<Token>())
			Diagnostics.Error(hash.SourceLocation, $"'{subject.SourceLocation.GetText()}' has no attributes");
		
		var (patterns, bindings) = ResolveArmPatterns([..syntax.Where(static pattern => pattern.Hash is null)],
			subjectType, isMut, ownsValue);
		
		return (patterns, bindings, ResolveGuard(guardSyntax, bindings));
	}
	
	private static bool IsDescription(TypeSymbol type) => type is LoopItemType or TypeInfoType or InvalidType;
	
	private IResolvedExpressionNode? ResolveGuard(IExpressionNode? guard, List<LocalVariableSymbol?> bindings)
	{
		if (guard is null)
			return null;
		
		foreach (var binding in bindings.OfType<LocalVariableSymbol>())
		{
			if (!binding.IsAlias && !_typePool.IsCopy(binding.Type))
				Diagnostics.Error(binding.Identifier.SourceLocation, "Cannot move values in arms with 'if'");
		}
		
		return VisitInScope(guard, bindings, new(NativeSymbols.Bool, false));
	}
	
	private List<LocalVariableSymbol?> GetArmScope(List<LocalVariableSymbol?> bindings, IResolvedExpressionNode? guard)
	{
		if (guard is null)
			return bindings;
		
		List<LocalVariableSymbol?> scope = [..bindings, ..GetTrueBindings(guard)];
		ReportRepeatedBindings(scope.OfType<LocalVariableSymbol>());
		return scope;
	}
	
	private readonly record struct MatchSubject
	(
		IResolvedExpressionNode Value,
		TypeSymbol Type,
		bool IsMetadata,
		bool IsMut,
		bool OwnsValue
	);
	
	private MatchSubject ResolveSubject(IExpressionNode node, ImmutableArray<PatternNode> patterns)
	{
		var value = ResolveMatchedValue(node);
		var type = value.Type;
		if (IsMetadataSubject(value))
		{
			value = new ResolvedLiteralExpressionNode(NativeSymbols.Bool, true, node);
			return new(value, type, true, false, OwnsValue(value));
		}
		
		value = HoldForBindings(value, patterns);
		var isMut = patterns.Any(BindsPointers) && IsWritableSource(value);
		value = TakeOwnership(value, node, isMut, patterns);
		return new(value, type, false, isMut, OwnsValue(value));
	}
	
	private IResolvedExpressionNode SettleOpenArm(IResolvedExpressionNode arm, TypeSymbol type) =>
		arm.Type is NeverType ? arm : MaterializeExpression(arm, type);
	
	private bool TakesHint(IResolvedExpressionNode arm, TypeSymbol hint) => arm switch
	{
		ResolvedCaseNameExpressionNode caseName => HasCase(hint, caseName.Name.Text),
		{ Type: FunctionGroupType } => CouldBecome(arm, hint),
		_ => false
	};
	
	private readonly record struct MatchArmSummary
	(
		bool IsElse,
		EnumCaseSymbol? Case,
		BigInteger? Value,
		SourceLocation Location
	)
	{
		public TypeSymbol? Type { get; init; }
		public object? Constant { get; init; }
		public bool IsFailed { get; init; }
	}
	
	private IEnumerable<MatchArmSummary> SummarizeArm(ImmutableArray<PatternNode> syntax,
		List<ResolvedPattern> patterns, IResolvedExpressionNode? guard, TypeSymbol subjectType, SourceLocation location)
	{
		if (syntax.IsEmpty)
			return [new MatchArmSummary(true, null, null, location)];
		
		if (guard is not null || patterns.Count != syntax.Length)
			return [new MatchArmSummary(false, null, null, location) { IsFailed = patterns.Count != syntax.Length }];
		
		return patterns.Select((pattern, i) =>
		{
			var enumCase = pattern.IsConditional ? null : pattern.Case;
			return new MatchArmSummary(false, enumCase,
				enumCase is not null ? _typePool.GetCaseValue((EnumSymbol)subjectType, enumCase) : null,
				syntax[i].SourceLocation)
			{
				Type = pattern.IsConditional ? null : pattern.TestedType,
				Constant = pattern.Constant switch
				{
					IntegerConstant integer => integer.Value,
					BoolConstant flag => flag.Value,
					StringConstant text => text.Value,
					_ => null
				}
			};
		});
	}
	
	private void ReportArmConflicts(IReadOnlyList<MatchArmSummary> arms)
	{
		var elseArms = arms.Where(static arm => arm.IsElse).ToList();
		if (elseArms.Count > 1)
		{
			foreach (var arm in elseArms)
				Diagnostics.Error(arm.Location, "A match can have only one 'else' arm");
		}
		else if (elseArms.Count == 1 && !arms[^1].IsElse)
		{
			Diagnostics.Error(elseArms[0].Location, "'else' must be the last arm");
		}
		
		ReportRepeatedArms(arms, static arm => arm.Type, static arm => arm.Type!.Name, "are the same type");
		ReportRepeatedArms(arms, static arm => arm.Constant, static arm => arm.Location.GetText().ToString(),
			"are the same value");
		
		ReportRepeatedArms(arms, static arm => arm.Value, static arm => arm.Case!.Name, "are the same case");
	}
	
	private void ReportRepeatedArms(IEnumerable<MatchArmSummary> arms, Func<MatchArmSummary, object?> getKey,
		Func<MatchArmSummary, string> getName, string problem)
	{
		foreach (var same in arms.Where(arm => getKey(arm) is not null).GroupBy(getKey)
			         .Where(static same => same.Count() > 1))
		{
			List<string> names = [..same.Select(getName).ToOrderedSet()];
			var message = names is [var name]
				? $"'{name}' is matched more than once"
				: $"{DiagnosticReporter.JoinNames(names)} {problem}";
			
			foreach (var arm in same)
				Diagnostics.Error(arm.Location, message);
		}
	}
	
	private void ReportUnreachableElse(TypeSymbol type, List<MatchArmSummary> arms,
		IEnumerable<ResolvedPattern> patterns)
	{
		if (arms is [.., { IsElse: true } last] && arms.Count(static arm => arm.IsElse) == 1 &&
		    !arms.Any(static arm => arm.IsFailed) && !IsInvalid(type) && _coverage.Covers(type, patterns))
			Diagnostics.Add(DiagnosticReporter.ReportUnreachableCode(last.Location) with
			{
				UnnecessaryLocation = last.Location,
				Fixes = [DiagnosticFix.RemoveListItem(DiagnosticReporter.RemoveUnreachableTitle, last.Location, ',')]
			});
	}
	
	private void ReportUncovered(MatchExpressionNode node, TypeSymbol type, List<ResolvedPattern> patterns)
	{
		var keyword = node.Keyword;
		if (type is not EnumSymbol { IsExternal: false } enumType)
		{
			if (!_coverage.Covers(type, patterns))
				Diagnostics.Error(keyword.SourceLocation, $"This match doesn't handle every value of '{type.Name}'");
			
			return;
		}
		
		var missing = _coverage.FindMissingCases(enumType, patterns).ToList();
		if (missing.Count == 0)
			return;
		
		var names = DiagnosticReporter.JoinNames([..missing.Select(static enumCase => enumCase.Name)]);
		Diagnostics.Add(new(DiagnosticSeverity.Error, keyword.SourceLocation,
			$"This match doesn't handle every case of '{enumType.Name}': {names}")
		{
			Fixes = AddMissingArms(node, missing) is { } fix ? [fix] : []
		});
	}
	
	private static DiagnosticFix? AddMissingArms(MatchExpressionNode node, IEnumerable<EnumCaseSymbol> missing)
	{
		if (node.Arms is not [.., var last])
			return null;
		
		var source = node.SourceLocation.Source;
		var end = Math.Max(last.SourceLocation.Range.End, last.Value?.SourceLocation.Range.End ?? 0);
		var arms = missing.Select(static enumCase => enumCase.Fields.IsEmpty
			? $"{enumCase.Name} => panic"
			: $"{enumCase.Name}({string.Join(", ", enumCase.Fields.Select(static _ => "_"))}) => panic");
		
		var isOneLine = source.GetLineColumn(end).Line == source.GetLineColumn(node.SourceLocation.Range.End - 1).Line;
		var indent = source.FindIndent(last.SourceLocation.Range.Start);
		var newline = source.FindNewline();
		var text = isOneLine
			? string.Concat(arms.Select(static arm => $", {arm}"))
			: string.Concat(arms.Select(arm => $"{newline}{indent}{arm}"));
		
		return DiagnosticFix.Replace("Add missing cases", new(source, new(end, end)), text);
	}
}