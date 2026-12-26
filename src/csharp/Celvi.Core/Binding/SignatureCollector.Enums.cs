using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector
{
	private void CheckEnum(EnumSymbol enumType)
	{
		var node = enumType.Node;
		if (node.Cases.IsEmpty && node.CaseForms.IsEmpty)
			Diagnostics.Add(new(DiagnosticSeverity.Error, node.Identifier.SourceLocation,
				$"'{enumType.Name}' needs at least one case"));
		
		foreach (var sameName in node.Cases.Where(static c => !c.Identifier.IsDiscard)
			         .GroupBy(static c => c.Identifier.Text).Where(static sameName => sameName.Count() > 1))
		{
			foreach (var enumCase in sameName)
			{
				using var part = OwnPart(enumCase);
				Diagnostics.Add(new(DiagnosticSeverity.Error, enumCase.Identifier.SourceLocation,
					$"Case '{sameName.Key}' is declared more than once in '{enumType.Name}'"));
			}
		}
		
		ReportTypeParameters(node.TypeParameters, node.Members);
		
		_typePool.GetMembers(enumType);
		_typePool.CheckCaseValues(enumType);
		foreach (var enumCase in enumType.Cases)
		{
			using var part = OwnPart(enumCase.Node);
			CheckCase(enumType, enumCase);
		}
		
		foreach (var form in enumType.CaseForms.Where(form => enumType.IsMatch && form.Node.Values.IsEmpty))
		{
			using var part = OwnPart(form.Node);
			Diagnostics.Add(new(DiagnosticSeverity.Error, form.Node.Identifier.SourceLocation,
				$"Case '{form.Name}' needs a value"));
		}
		
		if (!enumType.IsMatch)
			ReportSharedValues(enumType);
		
		foreach (var member in node.Members)
		{
			using var frame = Own(member);
			Check(_symbolTable.DeclarationSymbols[member]);
		}
		
		var parsed = ParsedMembers(node.Members);
		var functions = parsed.OfType<FunctionNode>().ToLookup(IsModeOperator);
		ReportMemberConflicts(enumType.Name, [
			..node.Cases.Select(static c => (c.Identifier, (IDeclarationNode?)null, MemberKind.Case)),
			..parsed.OfType<GlobalNode>()
				.Select(static g => (g.Identifier, (IDeclarationNode?)g, MemberKind.Field)),
			..parsed.OfType<PropertyNode>()
				.Select(static p => (p.Identifier, (IDeclarationNode?)p, MemberKind.Property)),
			..functions[false].Select(static f => (f.Identifier, (IDeclarationNode?)f, MemberKind.Function))
		]);
		
		ReportModeOperators(enumType, [..functions[true]]);
		ReportOperators(enumType, functions[false]);
	}
	
	private void CheckCase(EnumSymbol enumType, EnumCaseSymbol enumCase)
	{
		var node = enumCase.Node;
		Diagnostics.AddRange(DiagnosticReporter.ReportDuplicates(node.Payload.Select(static f => f.Identifier),
			name => $"Payload '{name}' is declared more than once in '{enumCase.Name}'"));
		
		if (enumType.IsMatch)
			return;
		
		foreach (var field in enumCase.Fields)
		{
			var type = _typePool.GetTypeOfMember(field);
			ReportHiddenType(field.Node!.Type, type, enumType.Visibility, enumType.Name);
			if (enumType.Node is { IsOwn: false, IsExternal: false } && _typePool.OwnsConcretely(type))
				Diagnostics.Add(new(DiagnosticSeverity.Error, field.Node!.Type.SourceLocation,
					"Cannot store owning values in enums that aren't 'own'"));
		}
		
		if (node.Values is [_, var second, ..])
			Diagnostics.Add(new(DiagnosticSeverity.Error, second.SourceLocation,
				"Cannot list several values outside 'enum match'"));
		
		if (node.Else is { } elseKeyword)
			Diagnostics.Add(new(DiagnosticSeverity.Error, elseKeyword.SourceLocation,
				"Cannot use 'else' outside 'enum match'"));
	}
	
	private void ReportDefaultConstructor(RecordSymbol type, IEnumerable<IDeclarationNode> members)
	{
		if (members.OfType<ConstructorNode>().FirstOrDefault(static c => c.Default is not null) is not
		    { Default: { } keyword } constructor)
			return;
		
		var missing = _typePool.GetMembers(type)
			.OfType<FieldSymbol>()
			.Where(field => !_typePool.HasDefault(field))
			.Select(static field => field.IsRequired ? $"'{field.Name}' is required" : $"'{field.Name}' has no default")
			.ToList();
		
		if (missing.Count > 0)
			ReportOn(constructor, new(DiagnosticSeverity.Error, keyword.SourceLocation,
				"Cannot use 'default' when fields have no default") { Hints = [..missing] });
	}
	
	IntegerType IDeclarations.ResolveCaseValues(EnumSymbol enumType)
	{
		if (!_declarations.TryGetValue(enumType, out var declaration))
			return NativeSymbols.UInt8;
		
		using var frame = Own(enumType);
		return enumType.IsMatch
			? ResolveMatchValues(enumType, declaration.Context)
			: ResolvePlainValues(enumType, declaration.Context);
	}
	
	private IntegerType ResolvePlainValues(EnumSymbol enumType, ResolutionContext context)
	{
		var node = enumType.Node;
		var declaredTag = node.TagType is { } tagNode ? ResolveTagType(tagNode, context) : null;
		var valueType = declaredTag ?? (enumType.IsExternal ? NativeSymbols.Int32 : null);
		var values = CollectCaseValues(enumType.Cases, enumType, context, valueType);
		if (!enumType.IsExternal && !node.Cases.IsEmpty && !values.Contains(BigInteger.Zero))
			Diagnostics.Add(new(DiagnosticSeverity.Error, node.Identifier.SourceLocation,
				$"'{enumType.Name}' needs a case with the value 0"));
		
		return GetTagType(enumType, valueType, values);
	}
	
	TypeSymbol IDeclarations.ResolveMatchedType(EnumSymbol enumType)
	{
		if (enumType.Node.MatchedType is not { } node || !_declarations.TryGetValue(enumType, out var declaration))
			return NativeSymbols.Invalid;
		
		using var frame = Own(enumType);
		var type = (declaration.Context with { ContainingType = enumType }).ResolveType(node);
		if (!IsMatchable(type))
		{
			Diagnostics.Add(new(DiagnosticSeverity.Error, node.SourceLocation,
				$"Cannot declare 'enum match {type.Name}'"));
			
			return NativeSymbols.Invalid;
		}
		
		ReportHiddenType(node, type, enumType.Visibility, enumType.Name);
		return type;
	}
	
	private static bool IsMatchable(TypeSymbol type) =>
		type is InvalidType or IntegerStorageType or TypeParameterSymbol || type == NativeSymbols.Bool ||
		TypePool.HasNull(type);
	
	private IntegerType ResolveMatchValues(EnumSymbol enumType, ResolutionContext context)
	{
		var matchedType = _typePool.GetMatchedType(enumType);
		var listings = CollectMatchValues(enumType.Cases, matchedType, context);
		foreach (var form in enumType.CaseForms)
		{
			using var part = OwnPart(form.Node);
			var formContext = WithTemplate(context with { ContainingType = enumType }, form.Node);
			_matchFormValues[form] =
			[
				..form.Node.Values.Select(expression =>
					InCopy(formContext, () => bodies!.ResolveInitializer(expression, matchedType, formContext)))
			];
		}
		
		ReportMatchListings(enumType, matchedType, listings);
		return _typePool.GetTagType(enumType);
	}
	
	private List<(BigInteger Value, IExpressionNode Node)> CollectMatchValues(IEnumerable<EnumCaseSymbol> cases,
		TypeSymbol matchedType, ResolutionContext context)
	{
		var listings = new List<(BigInteger Value, IExpressionNode Node)>();
		foreach (var enumCase in cases)
		{
			var node = enumCase.Node;
			using var part = OwnPart(node);
			if (node.Else is { } elseKeyword && enumCase.Fields.IsEmpty)
				Diagnostics.Add(new(DiagnosticSeverity.Error, elseKeyword.SourceLocation,
					"'else' cases need a payload"));
			else if (node.Else is null && node.Values.IsEmpty)
				Diagnostics.Add(new(DiagnosticSeverity.Error, node.Identifier.SourceLocation,
					$"Case '{enumCase.Name}' needs a value"));
			
			var caseValues = new List<BigInteger>();
			foreach (var expression in node.Values)
			{
				if (EvaluateMatchValue(enumCase, expression, matchedType, WithTemplate(context, node)) is not
				    { } value)
					continue;
				
				caseValues.Add(value);
				listings.Add((value, expression));
			}
			
			_typePool.RegisterMatchValues(enumCase, [..caseValues]);
		}
		
		return listings;
	}
	
	private readonly Dictionary<EnumCaseSymbol, ImmutableArray<IResolvedExpressionNode>> _matchFormValues = [];
	
	private BigInteger? EvaluateMatchValue(EnumCaseSymbol enumCase, IExpressionNode expression,
		TypeSymbol matchedType, ResolutionContext context)
	{
		var isNull = expression is LiteralExpressionNode { Token.Type: TokenType.KeywordNull };
		if (matchedType is not (IntegerStorageType or InvalidType) && matchedType != NativeSymbols.Bool)
		{
			if (isNull && TypePool.HasNull(matchedType))
				return BigInteger.Zero;
			
			Diagnostics.Add(new(DiagnosticSeverity.Error, expression.SourceLocation, isNull
				? $"'{matchedType.Name}' has no null"
				: $"Only 'null' can be listed for '{matchedType.Name}'"));
			
			return null;
		}
		
		if (isNull)
		{
			if (matchedType is not InvalidType)
				Diagnostics.Add(new(DiagnosticSeverity.Error, expression.SourceLocation,
					$"'{matchedType.Name}' has no null"));
			
			return null;
		}
		
		var resolved = InCopy(context, () => bodies!.ResolveInitializer(expression, matchedType, context));
		switch (InCopy(context, () => EvaluateChecked(resolved)))
		{
			case IntegerConstant constant:
				return constant.Value;
			
			case BoolConstant flag:
				return flag.Value ? BigInteger.One : BigInteger.Zero;
			
			case null when IsParametric(resolved):
				return null;
			
			case null:
				Diagnostics.Add(new(DiagnosticSeverity.Error, expression.SourceLocation,
					$"The value of '{enumCase.Name}' must be a constant"));
				
				return null;
			
			default:
				return null;
		}
	}
	
	private void ReportMatchListings(EnumSymbol enumType, TypeSymbol matchedType,
		IReadOnlyList<(BigInteger Value, IExpressionNode Node)> listings)
	{
		foreach (var sameValue in listings.GroupBy(static listing => listing.Value).Where(static g => g.Count() > 1))
		{
			var message = $"{DescribeMatchValue(sameValue.Key, matchedType)} is listed more than once";
			Diagnostics.AddRange(sameValue.Select(listing =>
				new Diagnostic(DiagnosticSeverity.Error, listing.Node.SourceLocation, message)));
		}
		
		var elseKeywords = enumType.Node.Cases.Select(static c => c.Else).OfType<Token>().ToList();
		if (elseKeywords.Count > 1)
			Diagnostics.AddRange(elseKeywords.Select(keyword => new Diagnostic(DiagnosticSeverity.Error,
				keyword.SourceLocation, $"'{enumType.Name}' can have only one 'else' case")));
		else if (elseKeywords.Count == 0 && matchedType is not InvalidType && enumType.CaseForms.IsEmpty &&
		         !CoversEveryValue(matchedType, listings.Select(static listing => listing.Value).ToHashSet()))
			Diagnostics.Add(new(DiagnosticSeverity.Error, enumType.Node.Identifier.SourceLocation,
				$"'{enumType.Name}' needs an 'else' case"));
	}
	
	public ImmutableArray<BigInteger> EvaluateMatchCopy(EnumCaseSymbol form, string name, TypeSymbol matchedType,
		TemplateBinding binding, List<string> errors)
	{
		var values = ImmutableArray.CreateBuilder<BigInteger>();
		foreach (var node in _matchFormValues.GetValueOrDefault(form, []))
		{
			switch (Evaluator.InCopy(binding, () => Evaluator.EvaluateInstance(node, binding.Substitution)))
			{
				case IntegerConstant constant when matchedType is not IntegerStorageType storage ||
				                                   Evaluator.Arithmetic.Fits(constant.Value, storage):
					values.Add(constant.Value);
					break;
				
				case IntegerConstant constant:
					errors.Add($"'{name}' is {constant.Value}, which doesn't fit in '{matchedType.Name}'");
					break;
				
				case BoolConstant flag:
					values.Add(flag.Value ? BigInteger.One : BigInteger.Zero);
					break;
				
				case InvalidConstant:
					break;
				
				case var _ when node.Type is InvalidType:
					break;
				
				case var _ when Evaluator.InCopy(binding,
					() => Evaluator.FindInstanceFault(node, binding.Substitution)) is not null:
					errors.Add($"The value of '{name}' overflows");
					break;
				
				default:
					errors.Add($"The value of '{name}' must be a constant");
					break;
			}
		}
		
		return values.ToImmutable();
	}
	
	public IEnumerable<string> CheckMatchInstance(EnumSymbol instance, TypeSymbol matchedType,
		IReadOnlyList<ImmutableArray<BigInteger>> values)
	{
		var listed = values.SelectMany(static caseValues => caseValues).ToList();
		foreach (var repeated in listed.GroupBy(static value => value).Where(static g => g.Count() > 1))
			yield return
				$"{DescribeMatchValue(repeated.Key, matchedType)} is listed more than once in '{instance.Name}'";
		
		if (TypePool.GetElseCase(instance) is null && matchedType is not InvalidType &&
		    !CoversEveryValue(matchedType, listed.ToHashSet()))
			yield return $"'{instance.Name}' needs an 'else' case";
	}
	
	private static string DescribeMatchValue(BigInteger value, TypeSymbol matchedType) => matchedType switch
	{
		IntegerStorageType => value.ToString(),
		_ when matchedType == NativeSymbols.Bool => value.IsZero ? "false" : "true",
		_ => "null"
	};
	
	private bool CoversEveryValue(TypeSymbol matchedType, IReadOnlySet<BigInteger> values) => matchedType switch
	{
		IntegerStorageType => values.Count == BigInteger.One << (int)Evaluator.Arithmetic.CountBits(matchedType),
		_ when matchedType == NativeSymbols.Bool => values.Count == 2,
		_ => false
	};
	
	private List<BigInteger> CollectCaseValues(IEnumerable<EnumCaseSymbol> cases, EnumSymbol enumType,
		ResolutionContext context, IntegerType? valueType)
	{
		var scope = Scope.Empty;
		var values = new List<BigInteger>();
		var next = BigInteger.Zero;
		foreach (var enumCase in cases)
		{
			var value = enumCase.Node.Value is { } expression
				? EvaluateCaseValue(enumCase, expression,
					WithTemplate(context, enumCase.Node) with
					{
						LocalScope = scope,
						ExcludedParameters = enumType.TypeParameters,
						ExclusionPlace = "case values"
					}, valueType) ?? next
				: next;
			
			values.Add(value);
			_typePool.RegisterCaseValue(enumCase, value);
			var caseType = valueType ?? NativeSymbols.Int128;
			scope = scope.With(new LocalVariableSymbol(enumCase.Node.Identifier, caseType, false)
			{
				ConstantValue = new IntegerConstant(caseType, value)
			});
			
			next = value + 1;
		}
		
		return values;
	}
	
	private BigInteger? EvaluateCaseValue(EnumCaseSymbol enumCase, IExpressionNode expression,
		ResolutionContext context, IntegerType? valueType)
	{
		switch (InCopy(context, () => EvaluateChecked(bodies!.ResolveInitializer(expression, valueType, context))))
		{
			case IntegerConstant constant when valueType is null || constant.Type is UntypedType ||
			                                   constant.Type == valueType ||
			                                   _typePool.ConversionTable.FindImplicit(constant.Type, valueType) is not
				                                   null:
				return constant.Value;
			
			case null:
				Diagnostics.Add(new(DiagnosticSeverity.Error, expression.SourceLocation,
					$"The value of '{enumCase.Name}' must be a constant"));
				
				return null;
			
			case InvalidConstant:
				return null;
			
			case { } constant when valueType is not null:
				Diagnostics.Add(new(DiagnosticSeverity.Error, expression.SourceLocation,
					$"Cannot convert type '{constant.Type.Name}' to '{valueType.Name}'"));
				
				return null;
			
			default:
				Diagnostics.Add(new(DiagnosticSeverity.Error, expression.SourceLocation,
					$"The value of '{enumCase.Name}' must be an integer"));
				
				return null;
		}
	}
	
	private IntegerType GetTagType(EnumSymbol enumType, IntegerType? tagType, IReadOnlyList<BigInteger> values)
	{
		if (tagType is null)
			return _typePool.FindSmallestTag(values);
		
		for (var i = 0; i < values.Count; i++)
		{
			if (Evaluator.Arithmetic.Fits(values[i], tagType))
				continue;
			
			var enumCase = enumType.Cases[i];
			var location = enumCase.Node.Value?.SourceLocation ?? enumCase.Node.Identifier.SourceLocation;
			Diagnostics.Add(new(DiagnosticSeverity.Error, location,
				$"'{enumCase.Name}' is {values[i]}, which doesn't fit in '{tagType.Name}'"));
		}
		
		return tagType;
	}
	
	private IntegerType? ResolveTagType(ITypeNode typeNode, ResolutionContext context)
	{
		var type = context.ResolveType(typeNode);
		if (type is IntegerType tagType && NativeSymbols.PureIntegerTypes.Contains(tagType))
			return tagType;
		
		if (type is not InvalidType)
			Diagnostics.Add(new(DiagnosticSeverity.Error, typeNode.SourceLocation,
				$"'{type.Name}' isn't an integer type"));
		
		return null;
	}
	
	private void ReportSharedValues(EnumSymbol enumType)
	{
		var groups = enumType.Cases.GroupBy(enumCase => _typePool.GetCaseValue(enumType, enumCase));
		foreach (var group in groups)
		{
			var shape = _typePool.GetPayloadTypes(enumType, group.First());
			if (group.All(enumCase => _typePool.GetPayloadTypes(enumType, enumCase).SequenceEqual(shape)))
				continue;
			
			var names = DiagnosticReporter.JoinNames([..group.Select(static enumCase => enumCase.Name)]);
			foreach (var enumCase in group)
				Diagnostics.Add(new(DiagnosticSeverity.Error, enumCase.Node.Identifier.SourceLocation,
					$"{names} share the value {group.Key} but have different payloads"));
		}
	}
}