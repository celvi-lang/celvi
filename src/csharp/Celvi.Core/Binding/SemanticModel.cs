using System.Collections;
using System.Collections.Immutable;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed record SymbolReference(SourceLocation Location, Symbol Symbol, Description Description)
{
	public SourceLocation? Declaration { get; init; } = SemanticModel.FindDeclaration(Symbol);
	public ImmutableArray<SourceLocation> OverloadDeclarations { get; init; } = [];
}

public sealed class SemanticModel
{
	private const string NodeNamespace = "Celvi.Core.Binding.Nodes";
	
	private static readonly StringComparer _pathComparer =
		OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
	
	private readonly string _path;
	private readonly List<SymbolReference> _references = [];
	private readonly Dictionary<Type, PropertyInfo[]> _children = [];
	private readonly Func<FunctionSymbol, FunctionInfo?>? _functions;
	private readonly Func<GlobalSymbol, GlobalInfo?>? _globals;
	private readonly Func<FileSymbol, ImportEnvironment?>? _imports;
	private readonly SymbolDescriber _describer;
	private readonly List<SourceLocation> _inactiveCalls = [];
	private readonly Lazy<Dictionary<string, Dictionary<TextRange, List<SymbolReference>>>> _usages;
	private readonly Lazy<Dictionary<TextRange, Symbol>> _symbols;
	
	private readonly Dictionary<IExpressionNode, AccessExpressionNode> _accesses =
		new(ReferenceEqualityComparer.Instance);
	
	public SemanticModel(string path, ResolvedFileNode? file, IEnumerable<(Token Name, Symbol Symbol)> names,
		Func<FunctionSymbol, FunctionInfo?>? functions = null,
		Func<GlobalSymbol, GlobalInfo?>? globals = null,
		Func<TypeConstantUse, (GlobalSymbol Declared, Constant? Value)?>? typeConstants = null,
		Func<EnumSymbol, EnumCaseSymbol, BigInteger>? caseValues = null,
		Func<FileSymbol, ImportEnvironment?>? imports = null,
		Func<FunctionSymbol, Constant?>? foldedFunctions = null,
		IEnumerable<IResolvedExpressionNode>? signatureExpressions = null,
		IEnumerable<(Token Name, Symbol Symbol)>? triedNames = null,
		Func<PropertySymbol, TypeSymbol?>? propertyTypes = null)
	{
		_path = path;
		_imports = imports;
		_functions = functions;
		_globals = globals;
		_describer = new(functions, globals, typeConstants, caseValues, foldedFunctions, propertyTypes);
		_usages = new(IndexUsages);
		_symbols = new(IndexSymbols);
		if (file is not null)
			Walk(file);
		
		AddMissing(() =>
		{
			foreach (var expression in signatureExpressions ?? [])
				Walk(expression);
		});
		
		var named = new OrderedDictionary<SourceLocation, List<Symbol>>();
		foreach (var (name, symbol) in names)
		{
			if (symbol is FunctionSymbol && named.TryGetValue(name.SourceLocation, out var overloads) &&
			    overloads.All(static overload => overload is FunctionSymbol))
			{
				if (!overloads.Contains(symbol))
					overloads.Add(symbol);
			}
			else
				named[name.SourceLocation] = [symbol];
		}
		
		foreach (var (location, symbols) in named)
			Add(location, symbols[0], Description.Join(symbols.Select(_describer.Describe)), symbols.Skip(1));
		
		AddMissing(() =>
		{
			foreach (var (name, symbol) in triedNames ?? [])
				Add(name, symbol, _describer.Describe(symbol));
		});
		
		var declared = new Dictionary<Symbol, Description>(ReferenceEqualityComparer.Instance);
		foreach (var reference in _references)
		{
			if (reference.Symbol is LocalVariableSymbol or ParameterSymbol &&
			    reference.Declaration == reference.Location)
				declared.TryAdd(reference.Symbol, reference.Description);
		}
		
		for (var i = 0; i < _references.Count; i++)
		{
			if (_references[i].Symbol is TypeParameterSymbol { Definition: { } definition })
				_references[i] = _references[i] with { Declaration = definition.SourceLocation };
			else if (declared.TryGetValue(_references[i].Symbol, out var description))
				_references[i] = _references[i] with { Description = description };
		}
	}
	
	public SymbolReference? Find(int offset)
	{
		SymbolReference? best = null;
		var bestContains = false;
		foreach (var reference in _references)
		{
			var range = reference.Location.Range;
			if (offset < range.Start || offset > range.End)
				continue;
			
			var contains = offset < range.End;
			if (best is null || contains && !bestContains ||
			    contains == bestContains && range.Length < best.Location.Range.Length)
				(best, bestContains) = (reference, contains);
		}
		
		return best;
	}
	
	public IEnumerable<ImportUse> FindImportSources(FileSymbol file, Symbol symbol)
	{
		if (_imports?.Invoke(file) is not { } imports)
			return [];
		
		return symbol is TypeSymbol { OriginalDefinition: var original } && original != symbol
			? imports.SourcesOf(symbol).Concat(imports.SourcesOf(original))
			: imports.SourcesOf(symbol);
	}
	
	public IReadOnlyList<SymbolReference> References => _references;
	
	public IReadOnlyList<SourceLocation> InactiveCalls => _inactiveCalls;
	
	public IReadOnlyList<SymbolReference> GetUsages(SourceLocation declaration) =>
		_usages.Value.TryGetValue(declaration.Source.FilePath, out var byRange) &&
		byRange.TryGetValue(declaration.Range, out var usages)
			? usages
			: [];
	
	public Symbol? FindSymbol(SourceLocation location) =>
		_symbols.Value.TryGetValue(location.Range, out var symbol) ? symbol : null;
	
	private Dictionary<TextRange, Symbol> IndexSymbols()
	{
		var symbols = new Dictionary<TextRange, Symbol>();
		foreach (var reference in _references)
			symbols.TryAdd(reference.Location.Range, reference.Symbol);
		
		return symbols;
	}
	
	private Dictionary<string, Dictionary<TextRange, List<SymbolReference>>> IndexUsages()
	{
		var usages = new Dictionary<string, Dictionary<TextRange, List<SymbolReference>>>(_pathComparer);
		foreach (var reference in _references)
		{
			if (reference.Declaration is not { } declaration)
				continue;
			
			if (!usages.TryGetValue(declaration.Source.FilePath, out var byRange))
				usages[declaration.Source.FilePath] = byRange = [];
			
			byRange.GetOrAdd(declaration.Range).Add(reference);
		}
		
		return usages;
	}
	
	public static SourceLocation? FindDeclaration(Symbol symbol)
	{
		SourceLocation? location = symbol switch
		{
			FunctionSymbol { Syntax: IFunctionNode function } => function.Identifier.SourceLocation,
			FunctionSymbol function => function.Syntax.SourceLocation,
			MethodSymbol method => FindDeclaration(method.Function),
			GlobalSymbol global => global.Syntax.Identifier.SourceLocation,
			LocalVariableSymbol local => local.Identifier.SourceLocation,
			LabelSymbol label => label.Identifier.SourceLocation,
			ParameterSymbol { IsWritten: true } parameter => parameter.Definition,
			FieldSymbol { Node: { } field } => field.Identifier.SourceLocation,
			PropertySymbol { Node: { } property } => property.Identifier.SourceLocation,
			EnumCaseSymbol enumCase => enumCase.Node.Identifier.SourceLocation,
			TraitSymbol trait => trait.Node.Identifier.SourceLocation,
			TraitType trait => trait.Trait.Node.Identifier.SourceLocation,
			TypeSymbol type when type.OriginalDefinition is RecordSymbol record =>
				record.Node.Identifier.SourceLocation,
			TypeSymbol type when type.OriginalDefinition is EnumSymbol enumType => enumType.Node.Identifier
				.SourceLocation,
			_ => null
		};
		
		return location is { Source.FilePath.Length: > 0 } ? location : null;
	}
	
	private void Add(SourceLocation location, Symbol symbol, Description description,
		IEnumerable<Symbol>? overloads = null)
	{
		if (location.Source.FilePath != _path || !location.Range.IsValid ||
		    symbol is InvalidType or LocalVariableSymbol { IsSynthesized: true })
			return;
		
		_references.Add(new(location, symbol, description)
		{
			OverloadDeclarations =
			[
				..(overloads ?? []).Select(FindDeclaration).Where(static declaration => declaration is not null)
				.Select(static declaration => declaration!.Value)
			]
		});
	}
	
	private void Add(Token? token, Symbol symbol, Description description)
	{
		if (token is { } name)
			Add(name.SourceLocation, symbol, description);
	}
	
	private void AddMissing(Action add)
	{
		var known = _references.Select(static reference => reference.Location).ToHashSet();
		var start = _references.Count;
		add();
		var added = _references.Skip(start).Where(reference => known.Add(reference.Location)).ToList();
		_references.RemoveRange(start, _references.Count - start);
		_references.AddRange(added);
	}
	
	private void Walk(object root)
	{
		var pending = new Stack<object>([root]);
		var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
		while (pending.TryPop(out var node))
		{
			if (!seen.Add(node))
				continue;
			
			Visit(node);
			foreach (var property in GetChildProperties(node.GetType()))
			{
				switch (property.GetValue(node))
				{
					case null or string:
						break;
					
					case IEnumerable items when !IsDefaultArray(items):
						foreach (var item in items)
							PushNodes(pending, item);
						
						break;
					
					case var value:
						PushNodes(pending, value);
						break;
				}
			}
		}
	}
	
	private static void PushNodes(Stack<object> pending, object? value)
	{
		if (value is ITuple tuple)
		{
			for (var i = 0; i < tuple.Length; i++)
				PushNodes(pending, tuple[i]);
		}
		else if (value is not null && IsNode(value))
			pending.Push(value);
	}
	
	private PropertyInfo[] GetChildProperties(Type type)
	{
		if (!_children.TryGetValue(type, out var properties))
			_children[type] = properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
				.Where(static property => property.GetIndexParameters().Length == 0 &&
				                          property.Name != nameof(IResolvedExpressionNode.Syntax))
				.OrderBy(static property => property.Name, StringComparer.Ordinal)
				.ToArray();
		
		return properties;
	}
	
	private static bool IsNode(object value) => value.GetType().Namespace?.StartsWith(NodeNamespace) == true;
	
	private static bool IsDefaultArray(object items) =>
		items.GetType() is { IsGenericType: true } type &&
		type.GetGenericTypeDefinition() == typeof(ImmutableArray<>) &&
		type.GetProperty(nameof(ImmutableArray<object>.IsDefault))!.GetValue(items) is true;
	
	private void Visit(object node)
	{
		if (node is IResolvedExpressionNode { Syntax: var syntax } && FindAccess(syntax) is { } accessed)
			_accesses[accessed.Target] = accessed;
		
		AddLabel(node);
		switch (node)
		{
			case ResolvedVarExpressionNode n:
				Add(FindName(n.Syntax), FindCapturedVariable(n.Symbol),
					SymbolDescriber.DescribeVariable(n.Symbol, n.Type));
				
				break;
			
			case ResolvedGlobalExpressionNode n:
				Add(FindName(n.Syntax), n.Symbol, _describer.DescribeGlobal(n.Symbol, n.Type));
				break;
			
			case ResolvedTypeConstantExpressionNode n:
				Add(FindName(n.Syntax), n.Constant, _describer.DescribeTypeConstant(n));
				break;
			
			case ResolvedErasedCallExpressionNode n:
				if (n.Syntax.SourceLocation is { Source.FilePath.Length: > 0, Range.IsValid: true } call)
					_inactiveCalls.Add(call);
				
				break;
			
			case ResolvedFunctionCallExpressionNode { Function.Symbol.Property: { } property } n:
				Add(FindAccessorName(n.Syntax), property, _describer.DescribeProperty(property));
				break;
			
			case ResolvedFunctionCallExpressionNode { IsConversion: false } n:
				Add(FindCallName(n.Syntax, n.Function.Symbol) ?? FindDereferenceDot(n), n.Function.Symbol,
					_describer.DescribeFunction(n.Function));
				
				break;
			
			case ResolvedPropertyAssignmentExpressionNode { Setter.Symbol.Property: { } property } n:
				Add(FindAccessorName(n.Syntax), property, _describer.DescribeProperty(property));
				break;
			
			case ResolvedFunctionReferenceExpressionNode n:
				Add(FindName(n.Syntax), n.Function.Symbol, _describer.DescribeFunction(n.Function));
				break;
			
			case ResolvedFunctionGroupExpressionNode { Group.Functions: [var first, ..] functions } n when
				FindName(n.Syntax) is { } groupName:
				Add(groupName.SourceLocation, first.Symbol,
					Description.Join(functions.Select(_describer.DescribeFunction)),
					functions.Skip(1).Select(static function => function.Symbol));
				
				break;
			
			case ResolvedFStrPartExpressionNode n:
				Add(FindName(n.Syntax), n.Function.Symbol, _describer.DescribeFunction(n.Function));
				break;
			
			case ResolvedQuestionExpressionNode { Syntax: QuestionExpressionNode question } n:
				Add(question.Op, n.Operator, _describer.DescribeFunction(n.Info));
				break;
			
			case ResolvedRecordExpressionNode n:
				Add(FindName(n.Syntax), n.Type, SymbolDescriber.DescribeType(n.Type));
				break;
			
			case ResolvedConstructorCallExpressionNode n:
				Add(FindName(n.Syntax), n.Type, SymbolDescriber.DescribeType(n.Type));
				break;
			
			case ResolvedAccessExpressionNode { Syntax: AccessExpressionNode access } n:
				Add(access.Member, n.Member, _describer.DescribeMember(n.Member, n.Type));
				break;
			
			case ResolvedPropertyExpressionNode n:
				Add(FindName(n.Syntax), n.Property, _describer.DescribeProperty(n.Property));
				break;
			
			case ResolvedEnumCaseExpressionNode n:
				Add(FindName(n.Syntax), n.Case, _describer.DescribeCase(n.Type, n.Case));
				break;
			
			case ResolvedCaseNameExpressionNode { Symbol: { } symbol } n:
				Add(n.Name, symbol, _describer.Describe(symbol));
				break;
			
			case ResolvedValueParameterExpressionNode n:
				Add(FindName(n.Syntax), n.Parameter, SymbolDescriber.DescribeType(n.Parameter));
				break;
			
			case ResolvedVarStatementNode { Symbol.IsConstant: true, Syntax: VarStatementNode statement } n:
				Add(n.Symbol.Identifier, n.Symbol,
					SymbolDescriber.DescribeConstant(n.Symbol, statement.ExpressionNode));
				
				break;
			
			case ResolvedVarStatementNode n:
				AddLocal(n.Symbol);
				break;
			
			case ResolvedLoopVariable { Symbol: { IsLoopBinding: true } binding }:
				AddLocal(binding);
				break;
			
			case ResolvedRangeForStatementNode n:
				if (n.Counter.Identifier.Text is [not '.', ..])
					AddLocal(n.Counter);
				
				if (n.Index is { } rangeIndex)
					AddLocal(rangeIndex);
				
				break;
			
			case ResolvedMetadataLoopStatementNode n:
				AddLocal(n.Variable);
				if (n.Index is { } fieldIndex)
					AddLocal(fieldIndex);
				
				break;
			
			case ResolvedCursorForStatementNode { Syntax: ForStatementNode loop } n:
				if (n.Index is { } cursorIndex)
					AddLocal(cursorIndex);
				
				if (loop.In is { } inKeyword)
					AddLoopOperator(inKeyword, n.Cursor.Value, TokenType.KeywordIn);
				
				AddLoopOperator(loop.Keyword, n.Step, TokenType.KeywordFor);
				break;
			
			case ResolvedPattern pattern:
				foreach (var binding in pattern.Bindings.Append(pattern.TypeBinding).OfType<LocalVariableSymbol>())
					AddLocal(binding);
				
				AddPatternNames(pattern);
				break;
			
			case ResolvedFunctionNode { Syntax: FunctionNode } n:
				AddFunction(n.FunctionInfo);
				break;
			
			case ResolvedFunctionNode { Syntax: LambdaDeclarationNode or ConstructorNode } n:
				AddParameters(n.FunctionInfo);
				break;
			
			case ResolvedExternalFunctionNode n:
				AddFunction(n.FunctionInfo);
				break;
			
			case ResolvedGlobalNode n:
				AddGlobal(n.Info.Symbol, n.Info);
				break;
			
			case ResolvedRecordNode n:
				AddType(n.Symbol, n.Symbol.Node.Identifier);
				AddTypeParameters(n.Symbol.Node.TypeParameters, n.Symbol.TypeParameters);
				foreach (var field in n.Symbol.Members.OfType<FieldSymbol>())
				{
					if (field.Node is { } fieldNode)
						Add(fieldNode.Identifier, field, _describer.Describe(field));
				}
				
				AddProperties(n.Symbol.Properties);
				break;
			
			case ResolvedEnumNode n:
				AddType(n.Symbol, n.Symbol.Node.Identifier);
				AddTypeParameters(n.Symbol.Node.TypeParameters, n.Symbol.TypeParameters);
				foreach (var enumCase in n.Symbol.Cases)
				{
					Add(enumCase.Node.Identifier, enumCase, _describer.DescribeCase(n.Symbol, enumCase));
					foreach (var field in enumCase.Fields)
					{
						if (field.Node is { } fieldNode)
							Add(fieldNode.Identifier, field, _describer.Describe(field));
					}
				}
				
				AddProperties(n.Symbol.Properties);
				break;
			
			case ResolvedTraitNode n:
				Add(n.Symbol.Node.Identifier, n.Symbol, _describer.Describe(n.Symbol));
				AddTypeParameters(n.Symbol.Node.TypeParameters, n.Symbol.TypeParameters);
				foreach (var method in n.Symbol.Functions)
				{
					if (method.Function.Syntax is IFunctionNode function)
						Add(function.Identifier, method, _describer.Describe(method));
					
					if (method.Function.Syntax is not FunctionNode { Body: null } bodiless)
						continue;
					
					AddTypeParameters(bodiless.TypeParameters, method.Function.DeclaredTypeParameters);
					if (_functions?.Invoke(method.Function) is { } info)
						AddParameters(info);
				}
				
				foreach (var constructor in n.Symbol.Constructors)
				{
					if (_functions?.Invoke(constructor) is { } info)
						AddParameters(info);
				}
				
				foreach (var constant in n.Symbol.Constants)
					AddGlobal(constant, _globals?.Invoke(constant));
				
				AddProperties(n.Symbol.Properties);
				break;
			
			case ResolvedImplNode n:
				AddTypeParameters(
				[
					..n.Symbol.Node.TypeParameters,
					..TypeParameterNode.CollectNestedLeaves(n.Symbol.Node.TypeParameters)
				], [..n.Symbol.TypeParameters.Where(n.Symbol.Declares)]);
				
				foreach (var parameter in n.Symbol.FreeParameters)
					if (parameter.Definition is { } definition)
						Add(definition, parameter, SymbolDescriber.DescribeType(parameter));
				
				foreach (var constant in n.Symbol.Constants)
					AddGlobal(constant, _globals?.Invoke(constant));
				
				AddProperties(n.Symbol.Properties);
				
				break;
		}
	}
	
	private void AddLabel(object node)
	{
		var (label, name) = node switch
		{
			ResolvedWhileStatementNode n => (n.Label, n.Label?.Identifier),
			ResolvedDoWhileStatementNode n => (n.Label, n.Label?.Identifier),
			ResolvedLoopStatementNode n => (n.Label, n.Label?.Identifier),
			ResolvedRangeForStatementNode n => (n.Label, n.Label?.Identifier),
			ResolvedCursorForStatementNode n => (n.Label, n.Label?.Identifier),
			ResolvedMetadataLoopStatementNode n => (n.Label, n.Label?.Identifier),
			ResolvedBreakExpressionNode { Syntax: BreakExpressionNode { Label: { } target } } n =>
				(n.Label, FindName(target)),
			ResolvedContinueExpressionNode { Syntax: ContinueExpressionNode { Label: { } target } } n =>
				(n.Label, FindName(target)),
			_ => default
		};
		
		if (label is not null)
			Add(name, label, _describer.Describe(label));
	}
	
	private void AddLoopOperator(Token keyword, IResolvedExpressionNode call, TokenType kind)
	{
		if (call is ResolvedFunctionCallExpressionNode { Function: var info } &&
		    info.Symbol.Syntax is FunctionNode { Identifier.Type: var type } && type == kind)
			Add(keyword, info.Symbol, _describer.DescribeFunction(info));
	}
	
	private void AddPatternNames(ResolvedPattern pattern)
	{
		if (pattern.Syntax is not { } syntax)
			return;
		
		if (pattern is { Case: { } enumCase, EnumType: { } enumType })
		{
			Add(syntax.CaseName, enumCase, _describer.DescribeCase(enumType, enumCase));
			if (syntax.TypePath is [.., var typeName])
				Add(typeName, enumType, SymbolDescriber.DescribeType(enumType));
		}
		
		foreach (var element in syntax.Elements)
		{
			if (element.Field is { } name && pattern.Fields.FirstOrDefault(field => field.Name == name.Text) is
				    { } field)
				Add(name, field, _describer.Describe(field));
		}
	}
	
	private void AddGlobal(GlobalSymbol global, GlobalInfo? info)
	{
		Add(global.Syntax.Identifier, global, _describer.DescribeGlobal(global, info?.Type));
		
		if (info?.Initializer is { } initializer)
			Walk(initializer);
	}
	
	private void AddProperties(IEnumerable<PropertySymbol> properties)
	{
		foreach (var property in properties)
		{
			if (property.Node is { } node)
				Add(node.Identifier, property, _describer.DescribeProperty(property));
			
			foreach (var accessor in new[] { property.Getter, property.Setter }.OfType<FunctionAccessor>())
			{
				if (accessor.Function.Syntax is FunctionNode { Body: null } &&
				    _functions?.Invoke(accessor.Function) is { } info)
					AddParameters(info);
			}
		}
	}
	
	private static Token? FindAccessorName(IExpressionNode syntax) =>
		FindName(syntax is BinaryOpExpressionNode assignment ? assignment.Left : syntax);
	
	private void AddLocal(LocalVariableSymbol local) =>
		Add(local.Identifier, local, SymbolDescriber.DescribeVariable(local, local.Type));
	
	private void AddType(NamedTypeSymbol type, Token identifier) =>
		Add(identifier, type, SymbolDescriber.DescribeType(type));
	
	private void AddTypeParameters(ImmutableArray<TypeParameterNode> nodes, ImmutableArray<TypeParameterSymbol> symbols)
	{
		foreach (var node in nodes)
		{
			if (symbols.FirstOrDefault(symbol => symbol.Definition == node.Identifier) is { } symbol)
				Add(node.Identifier, symbol, SymbolDescriber.DescribeType(symbol));
		}
		
		foreach (var derived in symbols.Where(static symbol => symbol.IsDerived))
			if (derived.Definition is { } definition)
				Add(definition, derived, SymbolDescriber.DescribeType(derived));
	}
	
	private void AddFunction(FunctionInfo info)
	{
		Add(FindDeclaration(info.Symbol) is { } declaration ? declaration : SourceLocation.None, info.Symbol,
			_describer.DescribeFunction(info));
		
		if (info.Symbol.Syntax is FunctionNode function)
			AddTypeParameters(function.TypeParameters, info.Symbol.DeclaredTypeParameters);
		
		AddParameters(info);
	}
	
	private void AddParameters(FunctionInfo info)
	{
		var parameters = info.Symbol.Parameters;
		for (var i = 0; i < parameters.Length && i < info.Signature.ParameterTypes.Length; i++)
		{
			if (parameters[i].IsWritten)
				Add(parameters[i].Definition, parameters[i],
					SymbolDescriber.DescribeParameter(parameters[i], info.Signature, i));
		}
	}
	
	private static Token? FindCallName(IExpressionNode syntax, FunctionSymbol function) => syntax switch
	{
		BinaryOpExpressionNode binary => IsOperator(function) ? binary.Op : null,
		UnaryOpExpressionNode unary => IsOperator(function) ? unary.Op : null,
		IndexerExpressionNode => null,
		CallExpressionNode { Target: AccessExpressionNode { Member: var member } } when
			member.Text == function.DeclaredName => member,
		_ => IsOperator(function) ? null : FindName(syntax)
	};
	
	private static AccessExpressionNode? FindAccess(IExpressionNode syntax) => syntax switch
	{
		AccessExpressionNode access => access,
		CallExpressionNode { Target: AccessExpressionNode access } => access,
		_ => null
	};
	
	private Token? FindDereferenceDot(ResolvedFunctionCallExpressionNode call) =>
		call.Function.Symbol.Operator == TokenType.OpStar &&
		_accesses.TryGetValue(call.Syntax, out var access)
			? access.Dot
			: null;
	
	private static bool IsOperator(FunctionSymbol function) =>
		function.Operator is { IsOperator: true } and not TokenType.OpOpenBracket or TokenType.KeywordIn
			or TokenType.KeywordFor;
	
	private static Token? FindName(IExpressionNode syntax) => syntax switch
	{
		VarExpressionNode variable => variable.Identifier,
		AccessExpressionNode access => access.Member,
		CallExpressionNode call => FindName(call.Target),
		IndexerExpressionNode indexer => FindName(indexer.Target),
		PanicExpressionNode panic => panic.Keyword,
		_ => null
	};
	
	private static VariableSymbol FindCapturedVariable(VariableSymbol variable) =>
		variable is LocalVariableSymbol { Captured: { } captured } ? FindCapturedVariable(captured) : variable;
}
