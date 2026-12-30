using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public CompletionProbe? Probe { get; init; }
	
	private void ProbeName(Token name) => ProbeName(name, CurrentTargetType);
	
	private void ProbeName(Token name, TypeSymbol? expectedType, IEnumerable<TypeSymbol>? caseTypes = null)
	{
		if (Probe is null)
			return;
		
		if (Probe.Covers(name))
		{
			var results = Probe.ResultTypes.ToOrderedSet();
			Probe.Capture(CompletionPlace.Name,
				GetTargetCaseCandidates(caseTypes ?? (expectedType is null ? results : [expectedType]))
					.Concat(GetNameCandidates()), expectedType ?? (results is [var only] ? only : null),
				CurrentResolutionContext.File.Syntax, GetImportableCandidates());
		}
		
		Probe.CaptureCall(name, GetNameCandidates());
	}
	
	private void ProbeResults(IExpressionNode node, IReadOnlyList<TypeSymbol> types)
	{
		if (Probe is null || node is not MatchExpressionNode match)
			return;
		
		foreach (var arm in match.Arms)
		{
			if (arm.Value is VarExpressionNode name)
				Probe.ExpectResult(name.Identifier, types);
			else if (arm.Value is not null)
				ProbeResults(arm.Value, types);
		}
	}
	
	private static IEnumerable<CompletionCandidate> GetTargetCaseCandidates(IEnumerable<TypeSymbol> types) => types
		.OfType<EnumSymbol>()
		.ToOrderedSet()
		.SelectMany(static enumType =>
			enumType.Cases.Select(enumCase => new CompletionCandidate(enumCase, Type: enumType)));
	
	private IEnumerable<CompletionCandidate> GetNameCandidates() =>
		CurrentResolutionContext.GetAllSymbols().ToOrderedSet().SelectMany(ToCandidates);
	
	private IEnumerable<CompletionCandidate> GetImportableCandidates() => CurrentResolutionContext
		.GetImportableSymbols()
		.Where(static entry => entry.Symbol is not TraitSymbol)
		.SelectMany(entry => ToCandidates(entry.Symbol), static (entry, candidate) =>
			candidate with { Import = entry.Import });
	
	private void ProbeMember(AccessExpressionNode node, Func<IEnumerable<CompletionCandidate>> candidates)
	{
		if (Probe is null)
			return;
		
		if (Probe.Covers(node.Member))
			Probe.Capture(CompletionPlace.Member, candidates(), CurrentTargetType);
		
		Probe.CaptureCall(node.Member, candidates());
	}
	
	private void ProbeCall(CallExpressionNode node)
	{
		if (Probe is null || FindCallee(node.Target) is not { } callee)
			return;
		
		var (source, range) = node.SourceLocation;
		var start = node.OpenParen.SourceLocation.Range.End;
		var end = node.CloseParen?.SourceLocation.Range.Start ?? source.FindLineEnd(range.End);
		Probe.EnterCall(callee, new(source, new TextRange(start, end)),
			node.Arguments.Select(static argument => argument.SourceLocation));
	}
	
	private void ProbeConstruction(CallExpressionNode node, TypeSymbol type)
	{
		if (Probe is not null && type is RecordSymbol record && FindCallee(node.Target) is { } callee)
			Probe.CaptureCall(callee, GetConstructions(record));
	}
	
	private static Token? FindCallee(IExpressionNode target) => target switch
	{
		VarExpressionNode name => name.Identifier,
		AccessExpressionNode access => access.Member,
		IndexerExpressionNode indexer => FindCallee(indexer.Target),
		_ => null
	};
	
	private void ProbePattern(PatternNode pattern, TypeSymbol subjectType)
	{
		if (pattern.Kind is PatternKind.Case or PatternKind.Type && Probe?.Covers(pattern.CaseName) == true)
			Probe.Capture(CompletionPlace.Member, subjectType.OriginalDefinition is EnumSymbol enumType
				? enumType.Cases.Select(enumCase => new CompletionCandidate(enumCase, Type: subjectType))
				: [], null);
	}
	
	private IEnumerable<CompletionCandidate> ToCandidates(Symbol symbol) =>
		symbol is RecordSymbol record ? [ToCandidate(record), ..GetConstructions(record)] : [ToCandidate(symbol)];
	
	private IEnumerable<CompletionCandidate> GetConstructions(RecordSymbol record) =>
		(_typePool.DeclaresConstructors(record)
			? GetDeclaredConstructions(record)
			: GetGeneratedConstructions(record))
		.Select(construction => new CompletionCandidate(record, Type: record, Construction: construction));
	
	private IEnumerable<Construction> GetDeclaredConstructions(RecordSymbol record)
	{
		var constructors = record.IsGenericDefinition
			? _typePool.GetDeclaredConstructors(record).Select(static constructor => constructor.Info)
			: _typePool.GetConstructors(record);
		
		foreach (var constructor in constructors.Where(constructor => CanAccess(record, constructor.Symbol)))
		{
			var parameters = SymbolDescriber.GetCallParameters(constructor).Select(i => new ConstructionParameter(
				constructor.Symbol.Parameters.ElementAtOrDefault(i)?.WrittenName ?? "_",
				constructor.Signature.GetDeclaredType(i)));
			
			yield return new([..parameters], constructor.Symbol);
		}
	}
	
	private IEnumerable<Construction> GetGeneratedConstructions(RecordSymbol record)
	{
		foreach (var fields in GetFilledFields(record))
		{
			var parameters = fields.Select(field =>
				new ConstructionParameter(field.Name, GetMemberType(field), field));
			
			yield return new([..parameters]);
		}
		
		if (_typePool.HasDefault(record))
			yield return new([]);
	}
	
	private IEnumerable<FieldSymbol[]> GetFilledFields(RecordSymbol record)
	{
		if (_typePool.HasUnknownFields(record))
			return [];
		
		var fields = _typePool.GetMembers(record).OfType<FieldSymbol>().ToArray();
		if (record.IsUnion)
			return fields.GroupBy(GetMemberType)
				.Select(static sameType => sameType.ToArray())
				.Where(sameType => sameType is [var only] && CanFill(record, only));
		
		return fields.Length > 0 && fields.All(field => CanFill(record, field)) ? [fields] : [];
	}
	
	private bool CanFill(RecordSymbol record, FieldSymbol field) =>
		CanAccess(record, field.Visibility) && CanAccess(record, field.WriteVisibility);
	
	private CompletionCandidate ToCandidate(Symbol symbol) => symbol switch
	{
		FunctionSymbol function => new(symbol, _signatures.FindFunctionInfo(function)),
		GlobalSymbol global => new(symbol, Global: _signatures.FindGlobalInfo(global)),
		ParameterSymbol parameter when CurrentResolutionContext.ContainingFunction is { } containing &&
		                               containing.Symbol.Parameters.IndexOf(parameter) is >= 0 and var index &&
		                               index < containing.Signature.ParameterTypes.Length =>
			new(symbol, Type: containing.Signature.GetDeclaredType(index)),
		_ => new(symbol)
	};
	
	private IEnumerable<CompletionCandidate> GetModuleCandidates(ModulePathSymbol module) =>
		CurrentResolutionContext.GetModuleMembers(module).SelectMany(ToCandidates);
	
	private IEnumerable<CompletionCandidate> GetValueMemberCandidates(TypeSymbol type)
	{
		TypeSymbol[] owners = type switch
		{
			PointerType { BaseType: var baseType } when baseType != NativeSymbols.Void => [baseType],
			_ when GetDereferenceTarget(type) is { } target => [type, target],
			_ => [type]
		};
		
		foreach (var owner in owners)
		{
			foreach (var name in GetMemberNames(owner))
			{
				if (_typePool.ResolveMember(owner, name) is FieldSymbol field && CanAccess(owner, field.Visibility))
					yield return new(field);
				
				if ((GetPropertyMember(owner, name) ?? _typePool.ResolveMember(owner, name) as PropertySymbol) is
				    { } property && CanAccess(owner, property))
					yield return new(property, Type: GetCandidatePropertyType(property, owner));
				
				foreach (var method in FindFunctions(owner, name)
					         .Where(method => method.HasReceiver && CanAccess(owner, method.Function)))
					yield return new(method, GetFunctionInfo(method, owner));
			}
		}
	}
	
	private TypeSymbol? GetCandidatePropertyType(PropertySymbol property, TypeSymbol owner) =>
		GetPropertyType(property, owner) is not InvalidType and var type ? type :
		_typePool.TryGetTypeOfMember(property, out var stored) ? stored : null;
	
	private IEnumerable<CompletionCandidate> GetStaticCandidates(TypeSymbol type)
	{
		if (type.OriginalDefinition is EnumSymbol enumType)
		{
			foreach (var enumCase in enumType.Cases)
				yield return new(enumCase, Type: type);
		}
		
		if (type.OriginalDefinition is NamedTypeSymbol named)
		{
			foreach (var field in named.StaticFields.Where(CurrentResolutionContext.IsVisible))
				yield return ToCandidate(field);
		}
		
		foreach (var use in GetTypeConstants(type).Where(use => type.GetStaticField(use.Constant.Name) is null)
			         .FirstOfEach(static use => use.Constant.Name))
			yield return ToCandidate(use.Constant);
		
		foreach (var name in GetMemberNames(type))
		{
			foreach (var method in FindStatics(type, name).Where(method => CanAccess(type, method.Function)))
				yield return new(method, GetFunctionInfo(method, type));
		}
	}
}