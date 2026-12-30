using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed class SymbolDescriber
(
	Func<FunctionSymbol, FunctionInfo?>? findFunction,
	Func<GlobalSymbol, GlobalInfo?>? findGlobal,
	Func<TypeConstantUse, (GlobalSymbol Declared, Constant? Value)?>? findTypeConstant,
	Func<EnumSymbol, EnumCaseSymbol, BigInteger>? findCaseValue,
	Func<FunctionSymbol, Constant?>? foldFunction,
	Func<PropertySymbol, TypeSymbol?>? findPropertyType
)
{
	private readonly Func<FunctionSymbol, FunctionInfo?>? _findFunction = findFunction;
	private readonly Func<GlobalSymbol, GlobalInfo?>? _findGlobal = findGlobal;
	private readonly Func<TypeConstantUse, (GlobalSymbol, Constant?)?>? _findTypeConstant = findTypeConstant;
	private readonly Func<EnumSymbol, EnumCaseSymbol, BigInteger>? _findCaseValue = findCaseValue;
	private readonly Func<FunctionSymbol, Constant?>? _foldFunction = foldFunction;
	private readonly Func<PropertySymbol, TypeSymbol?>? _findPropertyType = findPropertyType;
	
	public Description Describe(Symbol symbol) => symbol switch
	{
		TraitSymbol trait => WriteTrait(trait).ToDescription(),
		TypeSymbol type => DescribeType(type),
		ModulePathSymbol module => DescribeModule(module),
		FunctionSymbol function => DescribeFunction(function),
		MethodSymbol method => DescribeFunction(method.Function),
		GlobalSymbol global => DescribeGlobal(global, _findGlobal?.Invoke(global)?.Type),
		PropertySymbol property => DescribeProperty(property),
		FieldSymbol field => WriteField(new(), field).ToDescription(),
		EnumCaseSymbol { Type: { } type } enumCase => DescribeCase(type, enumCase),
		LabelSymbol label => new DescriptionWriter().Write(label.Name, label).Write(": label").ToDescription(),
		_ => new DescriptionWriter().Write(symbol.Name, symbol).ToDescription()
	};
	
	public static Description DescribeVariable(VariableSymbol symbol, TypeSymbol type) => symbol switch
	{
		LocalVariableSymbol { IsAlias: true, Type: PointerType { BaseType: var target } } when type != target =>
			DescribeVariable(symbol, target),
		LocalVariableSymbol { Captured: { } captured } => DescribeVariable(captured, type),
		LocalVariableSymbol local => WriteTyped(new DescriptionWriter().Write($"{GetKeyword(local)} "), local, type)
			.ToDescription(),
		_ => WriteTyped(new(), symbol, type).ToDescription()
	};
	
	public static Description DescribeConstant(LocalVariableSymbol local, IExpressionNode? initializer) =>
		WriteValue(WriteTyped(new DescriptionWriter().Write("const "), local, local.Type), initializer,
			local.ConstantValue).ToDescription();
	
	public Description DescribeGlobal(GlobalSymbol global, TypeSymbol? type)
	{
		var writer = new DescriptionWriter().Write(global.Name, global).Write($": {global.Syntax.Keyword.Text}");
		if (type is null)
			return writer.ToDescription();
		
		writer.Write(" ").WriteType(type);
		return (global.IsConstant
			? WriteValue(writer, global.Syntax.Initializer, _findGlobal?.Invoke(global)?.Value)
			: writer).ToDescription();
	}
	
	public Description DescribeTypeConstant(ResolvedTypeConstantExpressionNode node)
	{
		var writer = new DescriptionWriter().Write(node.Constant.Name, node.Constant).Write(": const ")
			.WriteType(node.Type);
		
		return (_findTypeConstant?.Invoke(node.Use) is var (declared, value)
			? WriteValue(writer, declared.Syntax.Initializer, value)
			: writer).ToDescription();
	}
	
	public Description DescribeMember(MemberSymbol member, TypeSymbol type) => member is MethodSymbol method
		? DescribeFunction(method.Function)
		: WriteTyped(new(), member, type).ToDescription();
	
	public static Description DescribeParameter(ParameterSymbol parameter, FunctionSignature signature, int index) =>
		WriteParameter(new(), parameter, signature, index).ToDescription();
	
	private Description DescribeFunction(FunctionSymbol function) => _findFunction?.Invoke(function) is { } info
		? DescribeFunction(info)
		: new DescriptionWriter().Write(function.DeclaredName, function).Write(": fun").ToDescription();
	
	public Description DescribeFunction(FunctionInfo info)
	{
		var function = info.Symbol;
		var writer = function is { Copy: null, Property: null, Syntax: FunctionNode or ExternalFunctionNode } &&
		             SemanticModel.FindDeclaration(function) is { } name
			? new DescriptionWriter().WriteHeader(name, SourceExcerpt.FindVisibility(function))
			: WriteSignature(new DescriptionWriter().Write(function.DeclaredName, function), info, false).Writer;
		
		WriteFolded(writer, function);
		if (info.IsCopy)
			writer.WriteInstance(function.TypeParameters, info.TypeArguments);
		
		return writer.ToDescription();
	}
	
	public Description DescribeProperty(PropertySymbol property)
	{
		var type = (property.Getter, property.Setter) switch
		{
			(FunctionAccessor { Function: var getter }, _) when _findFunction?.Invoke(getter) is { } info =>
				info.Signature.ReturnType,
			(_, FunctionAccessor { Function: var setter }) when _findFunction?.Invoke(setter) is { } info =>
				info.Signature.GetDeclaredType(info.Signature.ParameterTypes.Length - 1),
			_ => _findPropertyType?.Invoke(property)
		};
		
		var accessors = new[] { property.Getter, property.Setter }.OfType<FunctionAccessor>()
			.Select(static accessor => accessor.Function)
			.ToList();
		
		var isConstant = accessors.Count > 0 && accessors.All(static accessor => accessor.IsConstant);
		var writer = new DescriptionWriter().Write(property.Name, property)
			.Write(isConstant ? ": const prop" : ": prop");
		
		if (type is not null)
			writer.Write(" ").WriteType(type);
		
		if (property.Getter is FunctionAccessor { Function: var read })
			WriteFolded(writer, read);
		
		return writer.ToDescription();
	}
	
	private void WriteFolded(DescriptionWriter writer, FunctionSymbol function)
	{
		if (!TypePool.FoldsAsConstant(function))
			return;
		
		if (_foldFunction?.Invoke(function) is { } value and not InvalidConstant &&
		    ConstantText.Describe(value, true) is { } shown)
			writer.Write("\n= ").Write(shown);
	}
	
	public Description DescribeCase(TypeSymbol type, EnumCaseSymbol enumCase)
	{
		var writer = new DescriptionWriter().WriteType(type.OriginalDefinition).Write(".")
			.Write(enumCase.Name, enumCase);
		
		for (var i = 0; i < enumCase.Fields.Length; i++)
			WriteField(writer.Write(i == 0 ? "(" : ", "), enumCase.Fields[i]);
		
		if (!enumCase.Fields.IsEmpty)
			writer.Write(")");
		
		if (type.OriginalDefinition is not EnumSymbol definition)
			return writer.ToDescription();
		
		if (definition.IsMatch)
			WriteMatchedValues(writer, enumCase.Node);
		else
			WriteCaseValue(writer, type as EnumSymbol ?? definition, enumCase);
		
		return writer.WriteInstance(definition.TypeParameters, type.TypeArguments).ToDescription();
	}
	
	private static void WriteMatchedValues(DescriptionWriter writer, EnumCaseNode node)
	{
		if (node.Else is not null)
			writer.Write(" = else");
		
		for (var i = 0; i < node.Values.Length; i++)
			writer.Write(i == 0 ? " = " : ", ").WriteSource(node.Values[i].SourceLocation);
	}
	
	private void WriteCaseValue(DescriptionWriter writer, EnumSymbol enumType, EnumCaseSymbol enumCase)
	{
		if (_findCaseValue?.Invoke(enumType, enumCase) is not { } value)
			return;
		
		var shown = value.ToString();
		if (enumCase.Node.Value is { } expression && JoinLines(expression.SourceLocation) != shown)
			writer.Write(" = ").WriteSource(expression.SourceLocation).Write($"\n= {shown}");
		else
			writer.Write($" = {shown}");
	}
	
	public static Description DescribeType(TypeSymbol type)
	{
		switch (type)
		{
			case TypeParameterSymbol parameter:
				return DescribeTypeParameter(parameter);
			
			case TraitType trait:
				return WriteTrait(trait.Trait).WriteInstance(trait.Trait.TypeParameters, trait.Arguments)
					.ToDescription();
			
			case NamedTypeSymbol { Definition: var definition } named:
				var writer = new DescriptionWriter();
				return (SemanticModel.FindDeclaration(definition) is { } name &&
				        name.GetText().SequenceEqual(definition.Name)
						? writer.WriteHeader(name, SourceExcerpt.FindVisibility(definition))
						: writer.WriteType(definition).Write(DescribeTypeTail(definition)))
					.WriteInstance(definition.TypeParameters, named.TypeArguments).ToDescription();
			
			default:
				return new DescriptionWriter().WriteType(type).ToDescription();
		}
	}
	
	private static Description DescribeTypeParameter(TypeParameterSymbol parameter)
	{
		var writer = new DescriptionWriter();
		if (parameter.ValueType is { } valueType)
			return WriteTyped(writer.Write("const "), parameter, valueType).ToDescription();
		
		return parameter.Definition is { SourceLocation: { Source.FilePath.Length: > 0 } definition }
			? writer.WriteHeader(definition).ToDescription()
			: writer.Write(parameter.Name, parameter).ToDescription();
	}
	
	private static Description DescribeModule(ModulePathSymbol module)
	{
		var writer = new DescriptionWriter().Write("mod ");
		var path = new Stack<ModulePathSymbol>();
		for (var part = module; part is { Path.Length: > 0 }; part = part.Parent)
			path.Push(part);
		
		foreach (var part in path)
			writer.Write(part.Parent is { Path.Length: > 0 } ? "." : string.Empty).Write(part.Name, part);
		
		return writer.ToDescription();
	}
	
	private static DescriptionWriter WriteTrait(TraitSymbol trait) => new DescriptionWriter()
		.WriteHeader(trait.Node.Identifier.SourceLocation, SourceExcerpt.FindVisibility(trait));
	
	private static DescriptionWriter WriteTyped(DescriptionWriter writer, Symbol symbol, TypeSymbol type) =>
		writer.Write(symbol.Name, symbol).Write(": ").WriteType(type);
	
	private static DescriptionWriter WriteField(DescriptionWriter writer, FieldSymbol field)
	{
		writer.Write(field.Name, field);
		return field.Node is { Type.SourceLocation: { Range.Length: > 0 } type }
			? writer.Write(": ").WriteSource(type)
			: writer;
	}
	
	private static DescriptionWriter WriteValue(DescriptionWriter writer, IExpressionNode? initializer, Constant? value)
	{
		if (initializer is not null)
			writer.Write(" = ").WriteSource(initializer.SourceLocation);
		
		if (value is null || ConstantText.Describe(value, true) is not { } shown)
			return writer;
		
		return initializer is not null && IsWrittenAs(initializer, value, shown)
			? writer
			: writer.Write("\n= ").Write(shown);
	}
	
	private static bool IsWrittenAs(IExpressionNode initializer, Constant value, Description shown)
	{
		var written = JoinLines(initializer.SourceLocation);
		return written == shown.Text || written == ConstantText.Describe(value);
	}
	
	private static string JoinLines(SourceLocation location) => SourceExcerpt.Copy(location, joinsLines: true).Text;
	
	public static string Describe(CompletionCandidate candidate) => candidate switch
	{
		{ Construction: not null } => DescribeCall(candidate).Label,
		{ Function: { } function } => DescribeSignature(function, false).Label,
		{ Symbol: LocalVariableSymbol local } => DescribeVariable(local, local.Type).Text,
		{ Symbol: EnumCaseSymbol enumCase, Type: { } owner } =>
			$"{TypeName(owner.OriginalDefinition)}.{enumCase.Name}",
		{ Symbol: TypeParameterSymbol { ValueType: not null } parameter } =>
			$"const {parameter.Name}{DescribeTypeTail(parameter)}",
		{ Symbol: TypeSymbol type } =>
			(type is TraitType or TypeParameterSymbol ? type.Name : TypeName(type)) + DescribeTypeTail(type),
		{ Symbol: ModulePathSymbol module } => $"mod {module.Path}",
		{ Symbol: FunctionSymbol function } => function.DeclaredName + DescribeTail(candidate),
		_ => candidate.Symbol.Name + DescribeTail(candidate)
	};
	
	public static string DescribeTail(CompletionCandidate candidate) => candidate switch
	{
		{ Construction: { } construction } => WriteConstruction(new(), construction).Writer.ToDescription().Text,
		{ Function: { } function } => WriteSignature(new(), function, false).Writer.ToDescription().Text,
		{ Symbol: ParameterSymbol, Type: { } type } => $": {TypeName(type)}",
		{ Symbol: LocalVariableSymbol local } => $": {GetKeyword(local)} {TypeName(local.Type)}",
		{ Symbol: GlobalSymbol global } =>
			$": {global.Syntax.Keyword.Text} {global.Syntax.Type.SourceLocation.GetText()}",
		{ Symbol: FieldSymbol { Node: { } node } } => $": {node.Type.SourceLocation.GetText()}",
		{ Symbol: PropertySymbol, Type: { } type } => $": prop {TypeName(type)}",
		{ Symbol: PropertySymbol } => ": prop",
		{ Symbol: MethodSymbol or FunctionSymbol } => ": fun",
		{ Symbol: TraitSymbol } => ": trait",
		{ Symbol: EnumCaseSymbol, Type: { } owner } => $": {TypeName(owner.OriginalDefinition)}",
		{ Symbol: TypeSymbol type } => DescribeTypeTail(type),
		_ => string.Empty
	};
	
	private static string TypeName(TypeSymbol type) => DiagnosticReporter.DescribeType(type);
	
	private static string DescribeTypeTail(TypeSymbol type) => type switch
	{
		RecordSymbol { IsUnion: true } => ": union",
		RecordSymbol => ": rec",
		EnumSymbol => ": enum",
		TraitType => ": trait",
		TypeParameterSymbol { ValueType: { } valueType } => $": {TypeName(valueType)}",
		_ => string.Empty
	};
	
	private static string GetKeyword(LocalVariableSymbol local) => local switch
	{
		{ IsMutable: true } => "var",
		{ IsConstant: true } => "const",
		_ => "val"
	};
	
	public static IEnumerable<int> GetCallParameters(FunctionInfo info) =>
		Enumerable.Range(0, info.Signature.ParameterTypes.Length).Where(i =>
			i >= info.Symbol.Parameters.Length || !info.Symbol.Parameters[i].IsReceiver);
	
	public static (string Label, ImmutableArray<TextRange> Parameters) DescribeCall(CompletionCandidate candidate)
	{
		if (candidate.Construction is not { } construction)
			return DescribeSignature(candidate.Function!.Value, true);
		
		var name = new DescriptionWriter().Write(TypeName(candidate.Type!));
		var (writer, parameters) = WriteConstruction(name, construction);
		return (writer.ToDescription().Text, parameters);
	}
	
	private static (DescriptionWriter Writer, ImmutableArray<TextRange> Parameters) WriteConstruction(
		DescriptionWriter writer, Construction construction)
	{
		var ranges = ImmutableArray.CreateBuilder<TextRange>();
		writer.Write("(");
		foreach (var parameter in construction.Parameters)
		{
			if (ranges.Count > 0)
				writer.Write(", ");
			
			var start = writer.WrittenLength;
			writer.Write($"{parameter.Name}: ").WriteType(parameter.Type);
			ranges.Add(new(start, writer.WrittenLength));
		}
		
		return (writer.Write(")"), ranges.ToImmutable());
	}
	
	public static (string Label, ImmutableArray<TextRange> Parameters) DescribeSignature(FunctionInfo info,
		bool isCall)
	{
		var name = new DescriptionWriter().Write(info.Symbol.DeclaredName);
		var (writer, parameters) = WriteSignature(name, info, isCall);
		return (writer.ToDescription().Text, parameters);
	}
	
	private static (DescriptionWriter Writer, ImmutableArray<TextRange> Parameters) WriteSignature(
		DescriptionWriter writer, FunctionInfo info, bool isCall)
	{
		var signature = info.Signature;
		var ranges = ImmutableArray.CreateBuilder<TextRange>();
		var indices = isCall
			? GetCallParameters(info).ToArray()
			: [..Enumerable.Range(0, signature.ParameterTypes.Length)];
		
		writer.Write(info.Symbol.IsConstant ? $": const {GetKeyword(info.Symbol)}" : $": {GetKeyword(info.Symbol)}");
		if (isCall || indices.Length > 0)
		{
			writer.Write("(");
			foreach (var i in indices)
			{
				if (ranges.Count > 0)
					writer.Write(", ");
				
				var start = writer.WrittenLength;
				WriteParameter(writer, info.Symbol.Parameters.ElementAtOrDefault(i), signature, i);
				ranges.Add(new(start, writer.WrittenLength));
			}
			
			writer.Write(")");
		}
		
		if (signature.ReturnType != NativeSymbols.Void)
			writer.Write(" -> ").WriteType(signature.ReturnType);
		
		return (writer, ranges.ToImmutable());
	}
	
	private static string GetKeyword(FunctionSymbol function) => function.Operator switch
	{
		null => "fun",
		TokenType.KeywordGet => "get",
		TokenType.KeywordSet => "set",
		_ => "op"
	};
	
	private static DescriptionWriter WriteParameter(DescriptionWriter writer, ParameterSymbol? parameter,
		FunctionSignature signature, int index) => parameter is { IsReceiver: true }
		? writer.Write(DiagnosticReporter.DescribeReceiver(signature.GetMode(index)))
		: writer.Write(parameter?.WrittenName ?? "_", parameter).Write(": ")
			.WriteType(signature.GetDeclaredType(index));
}