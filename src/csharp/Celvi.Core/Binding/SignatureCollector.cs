using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector : IDeclarations
{
	private readonly record struct Declaration(IDeclarationNode Node, ResolutionContext Context);
	
	private sealed record Claim(string Constraint, SourceLocation? Location, string? RequiredBy);
	
	private sealed record Requirer(string Name, ParameterConstraints Constraints, ITypeNode? Trait = null)
	{
		public Claim Claims(string constraint) => new(constraint, Trait?.SourceLocation, Name);
	}
	
	private sealed record UnfinishedTarget
	(
		ImplNode Node,
		TypeSymbol Target,
		ResolutionContext Context,
		bool IsNested
	);
	
	private enum MemberKind
	{
		Field,
		Case,
		Function,
		Property
	}
	
	private static readonly HashSet<TokenType> _unaryOperators =
		[TokenType.OpPlus, TokenType.OpMinus, TokenType.OpTilde];
	
	private static readonly HashSet<TokenType> _compoundOperators =
	[
		TokenType.OpPlusEqual, TokenType.OpMinusEqual, TokenType.OpStarEqual, TokenType.OpSlashEqual,
		TokenType.OpPercentEqual, TokenType.OpPlusPercentEqual, TokenType.OpMinusPercentEqual,
		TokenType.OpStarPercentEqual, TokenType.OpLessLessEqual, TokenType.OpGreaterGreaterEqual,
		TokenType.OpLessLessLessEqual, TokenType.OpGreaterGreaterGreaterEqual, TokenType.OpAmpersandEqual,
		TokenType.OpBarEqual, TokenType.OpHatEqual
	];
	
	private readonly string? _entryPointName;
	private bool dropsEntryPoint;
	private readonly SymbolCollector _symbols;
	private readonly SymbolTable _symbolTable;
	private readonly TypePool _typePool;
	private readonly ConstraintLists _constraintLists;
	private readonly SignatureTable _dependencyTable;
	private readonly SignatureTable.Builder _builder = new();
	private readonly OrderedDictionary<Symbol, Declaration> _declarations = [];
	private readonly Dictionary<IDeclarationNode, ResolutionContext> _memberContexts = [];
	private readonly Dictionary<FileNode, ResolutionContext> _fileContexts = [];
	private readonly OrderedDictionary<SourceLocation, Diagnostic> _projectImportFailures = [];
	private readonly HashSet<Token> _repeatedProjectImports = [];
	private readonly Dictionary<FileNode, List<ModulePathSymbol?>> _importPaths = [];
	private List<ModulePathSymbol?>? projectModules;
	
	private readonly List<(List<(Symbol Symbol, Token Name, string Module)> Imports, ResolutionContext Context)>
		_explicitImports = [];
	
	private readonly HashSet<Token> _redundantImports = [];
	
	private readonly Dictionary<PropertySymbol, TypeSymbol> _propertyTypes = [];
	private readonly HashSet<object> _cyclic = new(ReferenceEqualityComparer.Instance);
	private readonly List<FunctionInfo> _entryPoints = [];
	private readonly HashSet<Symbol> _conflictingDeclarations = [];
	private readonly ExtSignatureTypes _extSignatureTypes;
	private readonly CopiedParameters _copiedParameters;
	private readonly List<ImplSymbol> _impls = [];
	private readonly Dictionary<ImplSymbol, TypeSymbol> _implTargets = [];
	private readonly OrderedDictionary<ImplSymbol, UnfinishedTarget> _derivedTargets = [];
	private readonly OrderedDictionary<ImplSymbol, UnfinishedTarget> _unfinishedTargets = [];
	private readonly List<Conformance> _localConformances = [];
	private readonly Dictionary<Conformance, string> _foreignErrors = [];
	private readonly HashSet<FunctionSymbol> _witnessMembers = [];
	private readonly HashSet<GlobalSymbol> _witnessConstants = [];
	
	private readonly List<(ConstraintCheck Check, ErrorContainment.Owner Owner)> _deferredChecks = [];
	
	private readonly List<(TypeParameterNode, TypeParameterSymbol, ResolutionContext, Symbol?, ErrorContainment.Owner)>
		_pendingConstructorBounds = [];
	
	private readonly List<(TypeParameterNode Node, TypeParameterSymbol Parameter, List<TypeSymbol?> Bounds,
		ErrorContainment.Owner Owner)> _constrainedParameters = [];
	
	private readonly List<(FieldNode, TypeSymbol)> _requiredFields = [];
	private readonly List<(TypeSymbol Type, ITypeNode Node, ErrorContainment.Owner Owner)> _variadicTypes = [];
	private readonly HashSet<FunctionSymbol> _lambdas = [];
	private readonly List<GlobalSymbol> _globalsToCheck = [];
	private IBodies? bodies;
	
	public DiagnosticList Diagnostics { get; } = new();
	public List<Diagnostic> LayoutCycles { get; } = [];
	public ConstantEvaluator Evaluator { get; }
	public ModuleIndex Modules { get; }
	public IReadOnlyDictionary<IDeclarationNode, ResolutionContext> MemberContexts => _memberContexts;
	public bool QualifiesEntryPoint { get; init; }
	public Action<Token, Symbol>? RecordName { get; init; }
	public HashSet<SourceLocation> UsedTestNames { get; } = [];
	public CompletionProbe? Probe { get; init; }
	public ImmutableArray<ImportExpression> ProjectImports { get; init; } = [];
	public ImmutableArray<ImportExpression> OwnPrelude { get; init; } = [];
	
	public ErrorContainment? Containment
	{
		get => _extSignatureTypes.Containment;
		init => _extSignatureTypes.Containment = _copiedParameters.Containment = value;
	}
	
	public SignatureCollector(string assemblyName, string? entryPointName, SymbolCollector symbols,
		TypePool typePool, IEnumerable<AssemblySymbol> dependencies, IEnumerable<AssemblySymbol> indirectDependencies,
		IReadOnlyDictionary<string, string> aliases, uint pointerBitSize)
	{
		_entryPointName = entryPointName;
		_symbols = symbols;
		_symbolTable = symbols.Table;
		_typePool = typePool;
		_constraintLists = new(typePool, Diagnostics);
		_extSignatureTypes = new(typePool);
		_copiedParameters = new(typePool);
		var dependencyList = dependencies.ToImmutableArray();
		var indirectList = indirectDependencies.ToImmutableArray();
		_dependencyTable = SignatureTable.Combine(dependencyList.Concat(indirectList)
			.Select(static a => a.SignatureTable));
		
		Evaluator = new ConstantEvaluator(typePool, pointerBitSize, Diagnostics);
		Modules = new ModuleIndex(assemblyName, _symbolTable, dependencyList, indirectList, aliases);
	}
	
	public void Collect(IReadOnlyCollection<FileNode> files, IBodies projectBodies)
	{
		bodies = projectBodies;
		dropsEntryPoint = files.Any(file => file.DroppedNames.Any(name => IsEntryPointName(file, name)));
		foreach (var file in files)
			RegisterFile(file);
		
		foreach (var file in files)
			bodies.Await(file, file.WrittenDeclarations.OfType<TemplateNode>());
		
		foreach (var file in files)
			bodies.Await(file, file.Declarations);
		
		var isGenerating = bodies.IsGenerating;
		if (!isGenerating)
			ReportImports(files);
		
		Declare(
		[
			..files.SelectMany(static file => file.Declarations.Select(declaration =>
					new Batch(file, declaration, [..declaration.OwnedDeclarations])))
				.OrderBy(batch => bodies.Templates.Owners.ContainsKey(batch.Owner))
		]);
		
		if (isGenerating)
		{
			bodies.Generate();
			_symbols.Collect(files);
			ReportImports(files);
		}
		
		foreach (var file in files)
			ResolveIncompleteHeaders(file);
		
		foreach (var parameter in _pendingDefaults.Keys)
			_typePool.GetDefaultArgument(parameter);
		
		AddImpliedConformances();
		ReportRedundantConstraints();
		CheckDeclarations([..files.SelectMany(static file => file.Declarations)]);
		ReportRedundantRequirements();
		ReportRedundantConformances();
	}
	
	private void ReportImports(IReadOnlyCollection<FileNode> files)
	{
		foreach (var file in files)
		{
			var context = _fileContexts[file];
			foreach (var import in file.Imports)
				ProbeImport(import, context);
			
			context.Imports!.Names = CollectImports(file, context, true);
		}
	}
	
	private void CheckDeclarations(IReadOnlyCollection<IDeclarationNode> declarations, Action? checkOpen = null)
	{
		ReportInheritedConflicts();
		foreach (var declaration in declarations)
		{
			using var frame = Own(declaration);
			Check(_symbolTable.DeclarationSymbols[declaration]);
		}
		
		checkOpen?.Invoke();
		CheckDefaults();
		ReportDeferredChecks();
		LinkRefinedDefaults(declarations);
		CheckConformances();
		foreach (var global in _globalsToCheck)
			_typePool.FindGlobal(global);
		
		ReportUnreadAttributes();
		foreach (var node in _attributeOwners.Keys)
			_typePool.GetDeclaredAttributes(node);
		
		CheckImplBlocks();
		ReportVariadicTypes();
	}
	
	private ResolutionContext WithTemplate(ResolutionContext context, object member) =>
		bodies?.WithTemplate(context, member) ?? context;
	
	void IDeclarations.ReportCycle(IReadOnlyList<(AnswerKind Kind, object Key)> cycle)
	{
		if (cycle.Any(static entry => entry.Kind == AnswerKind.Template))
			return;
		
		bodies!.Detach(() =>
		{
			foreach (var (kind, key) in cycle.OrderByDescending(static entry =>
				         entry.Kind is AnswerKind.CaseValues or AnswerKind.ConstantBody))
				ReportParticipant(kind, key);
			
			return cycle;
		});
	}
	
	private void ReportParticipant(AnswerKind kind, object key)
	{
		if (kind == AnswerKind.Attributes && _attributeOwners.TryGetValue(key, out var attributes))
		{
			if (_cyclic.Add(key))
				ReportOn(attributes.Owner, new(DiagnosticSeverity.Error,
					attributes.Written[0].Value.SourceLocation, "Attributes cannot depend on themselves"));
			
			return;
		}
		
		(Symbol Symbol, SourceLocation Location, string Subject)? participant = (kind, key) switch
		{
			(AnswerKind.Global or AnswerKind.GlobalType, GlobalSymbol global) =>
				(global.Definition ?? global, global.Syntax.Identifier.SourceLocation, "value"),
			(AnswerKind.TypeConstant, TypeConstantUse use)
				when _typePool.FindTypeConstantSource(use) is var (declared, _) =>
				(declared.Definition ?? declared, declared.Syntax.Identifier.SourceLocation, "value"),
			(AnswerKind.CaseValues, EnumSymbol { IsGenericInstance: false } enumType) =>
				(enumType, enumType.Node.Identifier.SourceLocation, "values"),
			(AnswerKind.Signature, FunctionSymbol function) =>
				(function, GetIdentifier(function.Syntax).SourceLocation, "signature"),
			(AnswerKind.ConstantBody, FunctionSymbol function) =>
				(function, GetIdentifier(function.Syntax).SourceLocation, "body"),
			(AnswerKind.FoldedFunction, FunctionSymbol function) => (function, function.Definition, "value"),
			(AnswerKind.DefaultArgument, (FunctionInfo function, int index))
				when TypePool.GetDefaultedParameter(function, index) is var parameter =>
				(parameter, parameter.Definition, "default"),
			(AnswerKind.DefaultTypeArgument, TypeParameterSymbol parameter) =>
				(parameter, _pendingDefaults[parameter].Node.Identifier.SourceLocation, "default"),
			(AnswerKind.Size or AnswerKind.SmallestSize, NamedTypeSymbol type) =>
				(type.OriginalDefinition, GetNode(type).SourceLocation, "layout"),
			(AnswerKind.WrittenFields or AnswerKind.Fields or AnswerKind.MatchedType,
				NamedTypeSymbol { IsGenericInstance: false } type) =>
				(type, GetNode(type).SourceLocation, "layout"),
			_ => null
		};
		
		if (participant is not var (symbol, location, subject) || !_cyclic.Add(symbol))
			return;
		
		using var frame = symbol is TypeParameterSymbol cyclic
			? Own(_pendingDefaults[cyclic].Owner)
			: Own(key is (FunctionInfo owner, int) ? owner.Symbol : symbol);
		
		var error = new Diagnostic(DiagnosticSeverity.Error, location, $"'{symbol.Name}' depends on its own {subject}");
		Diagnostics.Add(error);
		if (subject == "layout")
			LayoutCycles.Add(error);
	}
	
	private static IDeclarationNode GetNode(NamedTypeSymbol type) =>
		type is EnumSymbol enumType ? enumType.Node : ((RecordSymbol)type).Node;
	
	private T InCopy<T>(ResolutionContext context, Func<T> evaluate) =>
		Evaluator.InCopy(context.Template?.Binding, evaluate);
	
	public TypeSymbol GetImplTarget(ImplSymbol impl) => _implTargets.GetValueOrDefault(impl, NativeSymbols.Invalid);
	
	public AssemblySymbol FinishAssembly(string name)
	{
		ReportDuplicateDeclarations();
		Diagnostics.AddRange(_projectImportFailures.Values);
		var importers = new OrderedDictionary<Symbol, HashSet<string>>();
		var ambiguous = new OrderedDictionary<Token, (Symbol Symbol, SortedSet<string> Modules)>();
		foreach (var (imports, context) in _explicitImports)
			CollectImportConflicts(imports, context, ambiguous, importers);
		
		ReportImportConflicts(ambiguous);
		ReportImportedDeclarations(importers);
		
		ReportPlainNameConflicts();
		ReportModuleConflicts();
		ReportLayoutCycles();
		ReportEntryPoint();
		ReportExtSignatureTypes();
		_copiedParameters.Report(Diagnostics);
		foreach (var (symbol, declaration) in _declarations)
		{
			if (declaration.Node is FunctionNode { Identifier.Type: TokenType.OpQuestion })
				_builder.InlineContexts[(FunctionSymbol)symbol] = new(declaration.Context);
		}
		
		FunctionInfo? entryPoint = _entryPoints.Count == 1 ? _entryPoints[0] : null;
		return new(name, _symbolTable, _builder.Build(), entryPoint);
	}
	
	public bool IsWitness(FunctionSymbol function) => _witnessMembers.Contains(function);
	
	public bool IsWitness(GlobalSymbol constant) => _witnessConstants.Contains(constant);
	
	public bool IsLocal(Symbol symbol) =>
		_declarations.ContainsKey(symbol) || symbol is FunctionSymbol function && _lambdas.Contains(function);
	
	public void AddLambda(FunctionInfo info)
	{
		_lambdas.Add(info.Symbol);
		_typePool.KeepSignature(info);
		for (var i = 0; i < info.Symbol.Parameters.Length; i++)
			_builder.VariableTypes[info.Symbol.Parameters[i]] = info.Signature.ParameterTypes[i];
	}
	
	public void UseLambda(FunctionInfo info) => _builder.Functions[info.Symbol] = info;
	
	public ImportEnvironment GetImports(FileSymbol file) => _builder.ImportEnvironments[file];
	
	public ImportEnvironment? FindImports(FileSymbol file) => _builder.ImportEnvironments.GetValueOrDefault(file);
	
	public IEnumerable<KeyValuePair<string, FunctionSymbol>> PanicTargets =>
		_dependencyTable.PanicTargets.Concat(_builder.PanicTargets);
	
	public void AddPanicTarget(string path, FunctionSymbol target) => _builder.PanicTargets[path] = target;
	
	public ResolutionContext? FindDeclarationContext(Symbol symbol) =>
		_declarations.TryGetValue(symbol, out var declaration) ? declaration.Context : null;
	
	public ResolutionContext? FindInlineContext(FunctionSymbol function) => FindDeclarationContext(function) ??
	                                                                        (_dependencyTable.InlineContexts
		                                                                        .TryGetValue(function,
			                                                                        out var declaration)
		                                                                        ? declaration.Context
		                                                                        : null);
	
	public TypeSymbol GetVariableType(VariableSymbol variable)
	{
		if (variable is GlobalSymbol global)
			return _typePool.GetGlobalType(global);
		
		return _builder.VariableTypes.TryGetValue(variable, out var type)
			? type
			: _dependencyTable.VariableTypes[variable];
	}
	
	public FunctionInfo? FindFunctionInfo(FunctionSymbol function) =>
		_builder.Functions.TryGetValue(function, out var info) ||
		_dependencyTable.Functions.TryGetValue(function, out info)
			? info
			: _typePool.FindSignature(function);
	
	public GlobalInfo? FindGlobalInfo(GlobalSymbol global) =>
		_builder.Globals.TryGetValue(global, out var info) || _dependencyTable.Globals.TryGetValue(global, out info)
			? info
			: _typePool.FindGlobal(global);
	
	public (GlobalSymbol Declared, Constant? Value)? DescribeTypeConstant(TypeConstantUse use) =>
		!TypePool.ContainsTypeParameters(use) && _typePool.FindTypeConstantSource(use) is var (declared, _)
			? (declared, _typePool.GetTypeConstant(use).Fold(false))
			: null;
	
	TypeSymbol IDeclarations.ResolveGlobalType(GlobalSymbol global)
	{
		if (!_declarations.TryGetValue(global, out var declaration))
			return _dependencyTable.Globals.TryGetValue(global, out var known) ? known.Type : NativeSymbols.Invalid;
		
		using var frame = Own(global);
		var node = (GlobalNode)declaration.Node;
		var type = RejectValueDyn(node.Type, declaration.Context.ResolveType(node.Type));
		var visibility = GetEffectiveVisibility(global.Visibility, declaration.Context, global.Name);
		ReportHiddenType(node.Type, type, visibility, global.Name);
		return type;
	}
	
	GlobalInfo? IDeclarations.ResolveGlobal(GlobalSymbol global)
	{
		if (!_declarations.TryGetValue(global, out var declaration))
			return _dependencyTable.Globals.TryGetValue(global, out var known) ? known : null;
		
		using var frame = Own(global);
		var context = declaration.Context;
		return _builder.Globals[global] = InCopy(context, () =>
		{
			var node = (GlobalNode)declaration.Node;
			var type = _typePool.GetGlobalType(global);
			var initializer = node.Initializer is { } expression
				? bodies!.ResolveInitializer(expression, type, context)
				: null;
			
			if (node.IsConstant && type is not InvalidType && _typePool.NeedsDrop(type))
				Diagnostics.Add(new(DiagnosticSeverity.Error, node.Type.SourceLocation,
					"Cannot store values with destructors in constants"));
			
			return new GlobalInfo(global.IsImport ? global.ExternalName! : context.Mangle(global), global, type,
				initializer, EvaluateInitializer(global, type, initializer), context.File);
		});
	}
	
	private Constant? EvaluateInitializer(GlobalSymbol global, TypeSymbol type, IResolvedExpressionNode? initializer)
	{
		if (type is InvalidType)
			return InvalidConstant.Instance;
		
		if (initializer is null)
			return null;
		
		var isGeneric = global.ContainingType is NamedTypeSymbol { IsGenericDefinition: true } ||
		                global.Trait is not null || global.Impl is not null;
		
		return Evaluator.EvaluateRequired(initializer) ??
		       (isGeneric && IsParametric(initializer) ? new ParametricConstant(initializer) : null);
	}
	
	private ErrorContainment.Owner CurrentOwner => Containment?.Current ?? default;
	
	private ErrorContainment.Scope Own(IDeclarationNode? declaration)
	{
		Containment?.Enter(declaration);
		return new(Containment);
	}
	
	private ErrorContainment.Scope OwnPart(object part) =>
		Own((Containment?.Current ?? default) with { Part = part });
	
	private ErrorContainment.Scope Own(ErrorContainment.Owner owner)
	{
		Containment?.Enter(owner);
		return new(Containment);
	}
	
	private ErrorContainment.Scope Own(Symbol symbol) => Own(GetDeclaration(symbol));
	
	private void ReportOn(IDeclarationNode? subject, Diagnostic diagnostic)
	{
		using var frame = Own(subject);
		Diagnostics.Add(diagnostic);
	}
	
	public IDeclarationNode? GetDeclaration(Symbol symbol) =>
		_declarations.TryGetValue(symbol, out var declaration) ? declaration.Node : null;
	
	private void RecordModuleName(ImmutableArray<Token> parts)
	{
		var module = Modules.Root;
		foreach (var part in parts)
		{
			if (!module.Children.TryGetValue(part.Text, out var child))
				return;
			
			RecordName?.Invoke(part, child);
			module = child;
		}
	}
	
	private static Func<IndexerExpressionNode, Func<TypeSymbol?>, TypeSymbol?> KeepTypes()
	{
		var types = new Dictionary<IndexerExpressionNode, TypeSymbol?>();
		return (node, resolve) => types.TryGetValue(node, out var type) ? type : types[node] = resolve();
	}
	
	private void RegisterFile(FileNode node)
	{
		var file = (FileSymbol)_symbolTable.DeclarationSymbols[node];
		var context = new ResolutionContext
		{
			File = file,
			Modules = Modules,
			TypePool = _typePool,
			Diagnostics = Diagnostics,
			ExtSignatureTypes = _extSignatureTypes,
			Containment = Containment,
			EvaluateConstant = EvaluateConstant,
			FindValueParameterUse = FindValueParameterUse,
			KeepType = KeepTypes(),
			DeferConstraintCheck = DeferConstraintCheck,
			MarkTestNameUsed = definition => UsedTestNames.Add(definition),
			RecordName = RecordName,
			Probe = Probe
		};
		
		RecordModuleName(node.ModuleName.Parts);
		_importPaths[node] = ResolveImportPaths(node, context);
		var imports = new ImportEnvironment(() => CollectImports(node, context, false));
		_builder.ImportEnvironments[file] = imports;
		_fileContexts[node] = _memberContexts[node] = context with { Imports = imports };
	}
}