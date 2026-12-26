using System.Collections.Immutable;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector
{
	private void Check(Symbol symbol)
	{
		switch (symbol)
		{
			case FunctionSymbol function:
				_typePool.GetSignature(function);
				break;
			
			case RecordSymbol record:
				CheckRecord(record);
				break;
			
			case EnumSymbol enumType:
				CheckEnum(enumType);
				break;
			
			case GlobalSymbol global:
				_typePool.GetGlobalType(global);
				_globalsToCheck.Add(global);
				break;
			
			case PropertySymbol property:
				CheckProperty(property);
				break;
			
			case TraitSymbol trait:
				CheckTrait(trait);
				break;
			
			case ImplSymbol impl:
				CheckImpl(impl);
				break;
		}
	}
	
	private void CheckTrait(TraitSymbol trait)
	{
		var node = trait.Node;
		ReportTypeParameters(node.TypeParameters, node.Members);
		CheckMembers(node.Members.Concat(node.Forms), "traits");
		foreach (var constructor in node.Members.OfType<ConstructorNode>().Where(static c => c.Body is not null))
			Diagnostics.Add(constructor.Default is { } defaultKeyword
				? new(DiagnosticSeverity.Error, defaultKeyword.SourceLocation, "Cannot use 'default' in traits")
				: new(DiagnosticSeverity.Error, constructor.Keyword.SourceLocation,
					"Cannot declare constructor bodies in traits"));
		
		foreach (var constructor in node.Members.OfType<ConstructorNode>())
			if (constructor.Visibility is { Type: TokenType.KeywordPvt } visibility)
				Diagnostics.Add(new(DiagnosticSeverity.Error, visibility.SourceLocation,
					"Cannot declare 'pvt' constructors in traits"));
		
		foreach (var function in node.Members.OfType<FunctionNode>().Concat(node.Members.OfType<PropertyNode>()
			         .SelectMany(static property => property.Accessors)))
		{
			var symbol = (FunctionSymbol)_symbolTable.DeclarationSymbols[function];
			if (function.Body is null && symbol.Visibility == Visibility.Private)
				Diagnostics.Add(new(DiagnosticSeverity.Error, function.Identifier.SourceLocation,
					"'pvt' members need a body"));
		}
		
		ReportMembers(trait.Name, trait.Self, node.Members);
		ReportConstructorConflicts(ParsedMembers(node.Members));
	}
	
	private void CheckImpl(ImplSymbol impl)
	{
		var node = impl.Node;
		CheckMembers(node.Members.Concat(node.Forms), "impl blocks");
		var target = GetImplTarget(impl);
		ReportMembers(target.Name, target, node.Members);
		ReportUnusedFreeParameters(impl, node);
	}
	
	private void ReportUnusedFreeParameters(ImplSymbol impl, ImplNode node)
	{
		if (impl.FreeParameters.IsEmpty || !node.Traits.IsEmpty)
			return;
		
		foreach (var member in node.Members)
		{
			(Token Name, IEnumerable<FunctionNode> Functions)? named = member switch
			{
				FunctionNode function => (function.Identifier, [function]),
				PropertyNode property => (property.Identifier, property.Accessors),
				_ => null
			};
			
			if (named is var (name, functions) && functions
				    .Select(function => FindUnusedFreeParameter(impl,
					    (FunctionSymbol)_symbolTable.DeclarationSymbols[function]))
				    .FirstOrDefault(static unused => unused is not null) is { } missing)
				Diagnostics.Add(new(DiagnosticSeverity.Error, name.SourceLocation,
					$"'{name.Text}' has no parameter using '{missing.Name}'"));
		}
	}
	
	private TypeParameterSymbol? FindUnusedFreeParameter(ImplSymbol impl, FunctionSymbol function)
	{
		var used = _typePool.GetSignature(function).Signature.ParameterTypes
			.Skip(function.Kind == FunctionKind.Method ? 1 : 0)
			.SelectMany(TypePool.FindTypeParameters)
			.SelectMany(parameter => _typePool.GetFunctionBounds(parameter)
				.SelectMany(TypePool.FindTypeParameters)
				.Append(parameter))
			.ToHashSet();
		
		return impl.FreeParameters.FirstOrDefault(parameter => !used.Contains(parameter));
	}
	
	private void CheckMembers(IEnumerable<IDeclarationNode> members, string kind)
	{
		foreach (var member in members)
		{
			using var frame = Own(member);
			var symbol = _symbolTable.DeclarationSymbols[member];
			switch (member)
			{
				case FieldNode field:
					Diagnostics.Add(new(DiagnosticSeverity.Error, field.Identifier.SourceLocation,
						$"Cannot declare fields in {kind}"));
					
					break;
				
				case GlobalNode { IsConstant: true } when symbol is GlobalSymbol { Trait: not null } or
					GlobalSymbol { Impl.Node.Traits.IsEmpty: false } or GlobalSymbol { Impl.IsExtension: true }:
					Check(symbol);
					break;
				
				case GlobalNode global:
					Diagnostics.Add(new(DiagnosticSeverity.Error, global.Identifier.SourceLocation,
						$"Cannot declare static fields in {kind}"));
					
					break;
				
				case DestructorNode destructor:
					Diagnostics.Add(new(DiagnosticSeverity.Error, destructor.Keyword.SourceLocation,
						$"Cannot declare destructors in {kind}"));
					
					break;
				
				case ConstructorNode constructor when symbol is FunctionSymbol { Impl: { } block } &&
				                                      DescribeConstructorPlace(block) is { } place:
					Diagnostics.Add(new(DiagnosticSeverity.Error, constructor.Keyword.SourceLocation,
						$"Cannot declare constructors in {place}"));
					
					break;
				
				default:
					Check(symbol);
					break;
			}
		}
	}
	
	private string? DescribeConstructorPlace(ImplSymbol impl) =>
		!impl.Node.Traits.IsEmpty ? "trait impls"
		: impl.IsExtension ? "extension blocks"
		: impl.FreeParameters is [var free, ..] ? $"blocks that declare '{free.Name}'"
		: GetImplTarget(impl).OriginalDefinition is EnumSymbol ? "enums"
		: null;
	
	private bool CanDeclareConstructors(ImplSymbol impl) =>
		GetImplTarget(impl).OriginalDefinition is RecordSymbol && DescribeConstructorPlace(impl) is null;
	
	private ImmutableArray<IDeclarationNode> ParsedMembers(ImmutableArray<IDeclarationNode> members) =>
		[..members.Where(member => Containment?.HasBrokenSyntax(member) != true)];
	
	private void ReportMembers(string owner, TypeSymbol type, ImmutableArray<IDeclarationNode> members)
	{
		var parsed = ParsedMembers(members);
		var functions = parsed.OfType<FunctionNode>().ToLookup(IsModeOperator);
		ReportMemberConflicts(owner, [
			..parsed.OfType<PropertyNode>()
				.Select(static p => (p.Identifier, (IDeclarationNode?)p, MemberKind.Property)),
			..functions[false].Select(static f => (f.Identifier, (IDeclarationNode?)f, MemberKind.Function))
		]);
		
		ReportModeOperators(type, [..functions[true]]);
		ReportOperators(type, functions[false]);
	}
	
	private (Token Name, FunctionSymbol? Function)? GetNamedMember(IDeclarationNode member) => member switch
	{
		FieldNode field => (field.Identifier, null),
		GlobalNode global => (global.Identifier, null),
		PropertyNode property => (property.Identifier, null),
		FunctionNode function when !IsModeOperator(function) =>
			(function.Identifier, (FunctionSymbol)_symbolTable.DeclarationSymbols[function]),
		_ => null
	};
	
	private FunctionSignature GetDeclaredSignature(FunctionSymbol function, ImplSymbol? block,
		ImmutableArray<TypeParameterSymbol> declared)
	{
		var signature = _typePool.GetSignature(function).Signature;
		return block is null
			? signature
			: _typePool.SubstituteSignature(signature, TypePool.CreateMap(block.TypeParameters, [..declared]));
	}
	
	public TypeSymbol GetFormType(FieldSymbol form)
	{
		if (_typePool.FindTypeOfMember(form) is { } type)
			return type;
		
		var declaration = _declarations[form];
		type = declaration.Context.ResolveType(((FieldNode)declaration.Node).Type);
		_typePool.RegisterFieldType(form, type);
		return type;
	}
	
	void IDeclarations.ResolveFields(NamedTypeSymbol type, bool isGenerated)
	{
		if (!_declarations.ContainsKey(type))
			return;
		
		using var frame = Own(type);
		if (type is EnumSymbol enumType)
			ResolvePayloads(enumType, isGenerated);
		else
			ResolveFields((RecordSymbol)type, isGenerated);
	}
	
	private void ResolveFields(RecordSymbol record, bool isGenerated)
	{
		foreach (var field in record.Node.Members.OfType<FieldNode>())
		{
			if (bodies!.Templates.Hides(field, record.Node) != isGenerated)
				continue;
			
			using var frame = Own(field);
			var symbol = (FieldSymbol)_symbolTable.DeclarationSymbols[field];
			_typePool.RegisterFieldType(symbol,
				RejectValueDyn(field.Type, _declarations[symbol].Context.ResolveType(field.Type)));
		}
	}
	
	private void ResolvePayloads(EnumSymbol enumType, bool isGenerated)
	{
		foreach (var enumCase in isGenerated ? enumType.Cases : enumType.Written.Cases)
			if (bodies!.Templates.Hides(enumCase.Node, enumType.Node) == isGenerated)
				ResolvePayload(enumType, enumCase);
		
		if (!isGenerated)
			return;
		
		foreach (var form in enumType.CaseForms)
			GetFormTypes(enumType, form);
	}
	
	public IEnumerable<TypeSymbol> GetFormTypes(EnumSymbol enumType, EnumCaseSymbol form)
	{
		if (form.Fields.Any(field => _typePool.FindTypeOfMember(field) is null))
		{
			using var frame = Own(enumType);
			ResolvePayload(enumType, form);
		}
		
		return form.Fields.Select(_typePool.GetTypeOfMember);
	}
	
	private void ResolvePayload(EnumSymbol enumType, EnumCaseSymbol enumCase)
	{
		using var part = OwnPart(enumCase.Node);
		var context = WithTemplate(_memberContexts[enumType.Node], enumCase.Node);
		foreach (var field in enumCase.Fields)
			_typePool.RegisterFieldType(field, enumType.IsMatch
				? _typePool.GetMatchedType(enumType)
				: RejectValueDyn(field.Node!.Type, context.ResolveType(field.Node!.Type)));
	}
	
	private void CheckRecord(RecordSymbol record)
	{
		var node = record.Node;
		CheckDestructors(record, node.Members);
		ReportTypeParameters(node.TypeParameters, node.Members);
		_typePool.GetMembers(record);
		foreach (var member in node.Members)
		{
			using var frame = Own(member);
			var symbol = _symbolTable.DeclarationSymbols[member];
			if (member is FieldNode field)
				CheckField(record, field, (FieldSymbol)symbol);
			else
				Check(symbol);
		}
		
		CheckForms(node.Forms);
		var parsed = ParsedMembers(node.Members);
		var functions = parsed.OfType<FunctionNode>().ToLookup(IsModeOperator);
		ReportMemberConflicts(record.Name, [
			..parsed.OfType<FieldNode>()
				.Select(static f => (f.Identifier, (IDeclarationNode?)f, MemberKind.Field)),
			..parsed.OfType<GlobalNode>()
				.Select(static g => (g.Identifier, (IDeclarationNode?)g, MemberKind.Field)),
			..parsed.OfType<PropertyNode>()
				.Select(static p => (p.Identifier, (IDeclarationNode?)p, MemberKind.Property)),
			..functions[false].Select(static f => (f.Identifier, (IDeclarationNode?)f, MemberKind.Function))
		]);
		
		ReportConstructorConflicts(parsed);
		ReportModeOperators(record, [..functions[true]]);
		ReportOperators(record, functions[false]);
		ReportDefaultConstructor(record, node.Members);
		
		if (record.IsUnion)
			ReportUnionMembers(node, _declarations[record].Context);
	}
	
	private void CheckForms(IEnumerable<IDeclarationNode> forms)
	{
		foreach (var form in forms)
		{
			using var frame = Own(form);
			var symbol = _symbolTable.DeclarationSymbols[form];
			if (symbol is FieldSymbol field)
				GetFormType(field);
			else
				Check(symbol);
		}
	}
	
	private void CheckDestructors(RecordSymbol record, IEnumerable<IDeclarationNode> members)
	{
		List<DestructorNode> destructors = [..members.OfType<DestructorNode>()];
		Diagnostics.AddRange(DiagnosticReporter.ReportDuplicates(destructors.Select(static d => d.Keyword),
			name => $"'{name}' is declared more than once in '{record.Name}'"));
		
		if (!record.IsUnion && record.Node.IsOwn)
			return;
		
		foreach (var destructor in destructors)
			ReportOn(destructor, new(DiagnosticSeverity.Error, destructor.Keyword.SourceLocation, record.IsUnion
				? "Cannot declare destructors in unions"
				: "Cannot declare 'drop' in records that aren't 'own'"));
	}
	
	private void CheckField(RecordSymbol record, FieldNode node, FieldSymbol field)
	{
		if (node is { Visibility: null, WriteVisibility: { } scope } && record.Node.Visibility is { } typeVisibility &&
		    Visibility.FromKeyword(scope) >= record.Visibility)
			Diagnostics.Add(new(DiagnosticSeverity.Error, scope.SourceLocation,
				$"Cannot use '{scope.Text} set' in '{typeVisibility.Text}' types"));
		
		var type = _typePool.GetTypeOfMember(field);
		if (field.IsRequired)
			_requiredFields.Add((node, type));
		
		ReportHiddenType(node.Type, type, GetEffectiveVisibility(field.Visibility, record), node.Identifier.Text);
		if (record is { IsUnion: false, Node.IsOwn: false } && _typePool.OwnsConcretely(type))
			Diagnostics.Add(new(DiagnosticSeverity.Error, node.Type.SourceLocation,
				"Cannot store owning values in records that aren't 'own'"));
	}
	
	private void ReportUnionMembers(RecordNode node, ResolutionContext context)
	{
		var fields = node.Members.OfType<FieldNode>().ToList();
		var widest = fields.Select(field => ((FieldSymbol)_symbolTable.DeclarationSymbols[field]).Visibility)
			.DefaultIfEmpty().Max();
		
		foreach (var field in fields)
		{
			using var frame = Own(field);
			var symbol = (FieldSymbol)_symbolTable.DeclarationSymbols[field];
			if (field.WriteVisibility is { } write)
				Diagnostics.Add(new(DiagnosticSeverity.Error, write.SourceLocation,
					"Cannot restrict writes to union members"));
			
			if (symbol.Visibility < widest)
				Diagnostics.Add(new(DiagnosticSeverity.Error,
					(field.Visibility ?? field.Identifier).SourceLocation,
					"Cannot make union members less visible than other members"));
			
			var type = _typePool.GetTypeOfMember(symbol);
			var message = type is InvalidType ? null
				: symbol.IsRequired ? "Cannot declare required fields in unions"
				: _typePool.NeedsDrop(type) ? "Cannot store values with destructors in unions"
				: !_typePool.HasDefault(type) ? "Cannot store values without defaults in unions"
				: !IsPlainBits(type, context, []) ? $"Cannot store '{type.Name}' values in unions"
				: null;
			
			if (message is not null)
				Diagnostics.Add(new(DiagnosticSeverity.Error,
					symbol.IsRequired ? field.Identifier.SourceLocation : field.Type.SourceLocation, message));
		}
	}
	
	private bool IsPlainBits(TypeSymbol type, ResolutionContext context, HashSet<RecordSymbol> visited) => type switch
	{
		PrimitiveType or PointerType or FunctionType { IsExternal: true } => true,
		TypeParameterSymbol parameter => parameter.IsExt,
		EnumSymbol enumType => enumType.IsExternal,
		ArrayType array => IsPlainBits(array.ElementType, context, visited),
		RecordSymbol record => !visited.Add(record) || _typePool.GetMembers(record).OfType<FieldSymbol>().All(field =>
			context.CanAccess(record, field.Visibility) && context.CanAccess(record, field.WriteVisibility) &&
			IsPlainBits(_typePool.GetTypeOfMember(field), context, visited)),
		_ => false
	};
	
	private static IEnumerable<Diagnostic>
		ReportDuplicateTypeParameters(ImmutableArray<TypeParameterNode> parameters) =>
		parameters
			.Concat(TypeParameterNode.CollectDeclared(parameters))
			.GroupBy(static parameter => parameter.Identifier.Text)
			.Where(static sameName => sameName.Count() > 1)
			.SelectMany(static sameName => sameName.Select(ReportDuplicateTypeParameter));
	
	private void ReportTypeParameters(ImmutableArray<TypeParameterNode> typeParameters,
		IEnumerable<IDeclarationNode> members)
	{
		Diagnostics.AddRange(ReportDuplicateTypeParameters(typeParameters));
		
		var duplicates = typeParameters
			.GroupBy(static p => p.Identifier.Text)
			.Where(static sameName => sameName.Count() > 1)
			.Select(static sameName => sameName.Key)
			.ToHashSet();
		
		var reported = new HashSet<string>();
		foreach (var parameter in members.OfType<FunctionNode>().SelectMany(static f => f.TypeParameters))
		{
			var name = parameter.Identifier.Text;
			if (typeParameters.Where(p => p.Identifier.Text == name).ToList() is not [_, ..] outer)
				continue;
			
			Diagnostics.Add(ReportDuplicateTypeParameter(parameter));
			if (!duplicates.Contains(name) && reported.Add(name))
				Diagnostics.AddRange(outer.Select(ReportDuplicateTypeParameter));
		}
	}
	
	private static Diagnostic ReportDuplicateTypeParameter(TypeParameterNode parameter) => new(DiagnosticSeverity.Error,
		parameter.Identifier.SourceLocation,
		$"{DescribeTypeParameter(parameter, true)} '{parameter.Identifier.Text}' is declared more than once");
	
	private static string DescribeTypeParameter(TypeParameterNode parameter, bool startsSentence) =>
		(parameter.ValueType is null, startsSentence) switch
		{
			(true, true) => "Type parameter",
			(true, false) => "type parameter",
			(false, true) => "Value parameter",
			(false, false) => "value parameter"
		};
	
	private void ReportLayoutCycles()
	{
		foreach (var type in _symbolTable.DeclarationSymbols.Values.OfType<TypeSymbol>())
		{
			using var frame = Own(type);
			var isReported = _cyclic.Contains(type);
			foreach (var (field, fieldType) in GetStoredFields(type))
			{
				if (isReported || !ContainsType(fieldType, type))
					continue;
				
				_cyclic.Add(type);
				var kind = type is EnumSymbol ? "Payload" : "Field";
				Diagnostics.Add(new(DiagnosticSeverity.Error, field.Node!.Type.SourceLocation,
					$"{kind} '{field.Name}' of type '{DiagnosticReporter.DescribeType(fieldType)}' causes a cycle in the memory layout"));
			}
		}
	}
	
	private bool ContainsType(TypeSymbol type, TypeSymbol target)
	{
		var visited = new HashSet<TypeSymbol>();
		var pending = new Stack<TypeSymbol>([type]);
		
		while (pending.TryPop(out var current))
		{
			if (GetStoredType(current) is not { } stored || !visited.Add(stored))
				continue;
			
			if (stored.OriginalDefinition == target)
				return true;
			
			foreach (var (_, fieldType) in GetStoredFields(stored))
				pending.Push(fieldType);
		}
		
		return false;
	}
	
	private IEnumerable<(FieldSymbol Field, TypeSymbol Type)> GetStoredFields(TypeSymbol type)
	{
		IEnumerable<FieldSymbol> fields = type switch
		{
			RecordSymbol record => _typePool.GetMembers(record).OfType<FieldSymbol>(),
			EnumSymbol enumType => _typePool.GetPayloadFields(enumType),
			_ => []
		};
		
		foreach (var field in fields)
			if (_typePool.TryGetTypeOfMember(field, out var fieldType))
				yield return (field, fieldType);
	}
	
	private static TypeSymbol? GetStoredType(TypeSymbol type) => type switch
	{
		RecordSymbol or EnumSymbol => type,
		ArrayType array => GetStoredType(array.ElementType),
		_ => null
	};
}