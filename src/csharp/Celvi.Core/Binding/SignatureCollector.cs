using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public interface IConstantResolver
{
	IResolvedExpressionNode ResolveInitializer(IExpressionNode initializer, TypeSymbol? type,
		ResolutionContext context);
	
	Constant? EvaluateConstant(IExpressionNode expression, ResolutionContext context, TypeSymbol? targetType);
	
	ValueParameterUse? FindValueParameterUse(IExpressionNode expression, ResolutionContext context);
	
	ResolutionContext WithTemplate(ResolutionContext context, object member);
	
	bool IsStandIn(object declaration);
	
	bool IsForm(object? declaration);
	
	void RegisterLocalMembers(IEnumerable<IDeclarationNode> declarations);
	
	void SettleLocalMembers();
}

public sealed partial class SignatureCollector
{
	private readonly record struct Declaration(IDeclarationNode Node, ResolutionContext Context);
	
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
	private readonly SymbolTable _symbolTable;
	private readonly TypePool _typePool;
	private readonly ConstraintLists _constraintLists;
	private readonly SignatureTable _dependencyTable;
	private readonly SignatureTable.Builder _builder = new();
	private readonly OrderedDictionary<Symbol, Declaration> _declarations = [];
	private readonly Dictionary<IDeclarationNode, ResolutionContext> _memberContexts = [];
	
	public IReadOnlyDictionary<IDeclarationNode, ResolutionContext> MemberContexts => _memberContexts;
	
	private ResolutionContext WithTemplate(ResolutionContext context, object member) =>
		constants?.WithTemplate(context, member) ?? context;
	
	private readonly Dictionary<FileNode, ResolutionContext> _fileContexts = [];
	private readonly OrderedDictionary<SourceLocation, Diagnostic> _projectImportFailures = [];
	private readonly HashSet<Token> _repeatedProjectImports = [];
	private List<ModulePathSymbol?>? projectModules;
	
	private readonly List<(List<(Symbol Symbol, Token Name, string Module)> Imports, ResolutionContext Context)>
		_explicitImports = [];
	
	private readonly HashSet<Token> _redundantImports = [];
	
	private readonly Dictionary<GlobalSymbol, TypeSymbol> _globalTypes = [];
	private readonly Dictionary<PropertySymbol, TypeSymbol> _propertyTypes = [];
	private readonly HashSet<TypeSymbol> _completedTypes = [];
	private readonly HashSet<Symbol> _completedSymbols = [];
	private readonly List<(Symbol Symbol, bool IsValue)> _inProgress = [];
	private readonly HashSet<Symbol> _cyclic = [];
	private readonly List<FunctionInfo> _entryPoints = [];
	private readonly HashSet<Symbol> _conflictingDeclarations = [];
	private readonly ExtSignatureTypes _extSignatureTypes;
	private readonly CopiedParameters _copiedParameters;
	private readonly List<ImplSymbol> _impls = [];
	private readonly Dictionary<ImplSymbol, TypeSymbol> _implTargets = [];
	private readonly List<(ImplSymbol, ImplNode, TypeSymbol, ResolutionContext, bool)> _derivedTargets = [];
	private readonly List<Conformance> _localConformances = [];
	private readonly Dictionary<Conformance, string> _foreignErrors = [];
	private readonly HashSet<FunctionSymbol> _witnessMembers = [];
	private readonly HashSet<GlobalSymbol> _witnessConstants = [];
	
	private readonly List<(TypeConstantUse Use, GlobalSymbol Witness)> _typeConstantsInProgress = [];
	
	private readonly List<(ConstraintCheck Check, ErrorContainment.Owner Owner)> _deferredChecks = [];
	
	private readonly List<(TypeParameterNode, TypeParameterSymbol, ResolutionContext, Symbol?, ErrorContainment.Owner)>
		_pendingConstructorBounds = [];
	
	private readonly List<(TypeParameterNode, List<TypeSymbol?>, TypeSymbol, ErrorContainment.Owner)> _boundLists = [];
	
	private readonly List<(TypeParameterNode Node, TypeParameterSymbol Parameter, List<TypeSymbol?> Bounds,
		ErrorContainment.Owner Owner)> _constrainedParameters = [];
	
	private readonly List<(FieldNode, TypeSymbol)> _requiredFields = [];
	private readonly List<(TypeSymbol Type, ITypeNode Node, ErrorContainment.Owner Owner)> _variadicTypes = [];
	private readonly HashSet<FunctionSymbol> _lambdas = [];
	private IConstantResolver? constants;
	private List<GlobalSymbol>? deferredGlobals;
	
	public DiagnosticList Diagnostics { get; } = new();
	public ConstantEvaluator Evaluator { get; }
	public ModuleIndex Modules { get; }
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
	
	public SignatureCollector(string assemblyName, string? entryPointName, SymbolTable symbolTable,
		TypePool typePool, IEnumerable<AssemblySymbol> dependencies, IEnumerable<AssemblySymbol> indirectDependencies,
		IReadOnlyDictionary<string, string> aliases, uint pointerBitSize)
	{
		_entryPointName = entryPointName;
		_symbolTable = symbolTable;
		_typePool = typePool;
		_constraintLists = new(typePool, Diagnostics);
		_extSignatureTypes = new(typePool);
		_copiedParameters = new(typePool);
		var dependencyList = dependencies.ToImmutableArray();
		var indirectList = indirectDependencies.ToImmutableArray();
		_dependencyTable = SignatureTable.Combine(dependencyList.Concat(indirectList)
			.Select(static a => a.SignatureTable));
		
		Evaluator = new ConstantEvaluator(typePool, pointerBitSize, FindDeclaredGlobal)
			{ ReportFault = Diagnostics.Add };
		
		typePool.FoldParametric =
			(node, map, copy) => Evaluator.Isolate(() =>
				Evaluator.InCopy(copy, () => Evaluator.EvaluateInstance(node, map)));
		
		typePool.ResolveAttributes = EvaluateAttributes;
		typePool.FoldAttribute = FoldAttribute;
		typePool.FunctionInfos = FindFunctionInfo;
		typePool.GlobalInfos = GetGlobalInfo;
		typePool.TypeConstantValue = EvaluateTypeConstant;
		typePool.GlobalTypeOf = GetGlobalType;
		typePool.FindParametricFault =
			(node, map, copy) => Evaluator.Isolate(() =>
				Evaluator.InCopy(copy, () => Evaluator.FindInstanceFault(node, map)));
		
		typePool.IntegerFits = Evaluator.Arithmetic.Fits;
		typePool.MeasureLayout = Evaluator.MeasureLayout;
		Modules = new ModuleIndex(assemblyName, symbolTable, dependencyList, indirectList, aliases);
		typePool.EnterProject(Modules.ProjectFiles);
	}
	
	public void Collect(IReadOnlyCollection<FileNode> files, IConstantResolver constantResolver)
	{
		constants = constantResolver;
		dropsEntryPoint = files.Any(file => file.DroppedNames.Any(name => IsEntryPointName(file, name)));
		_typePool.TypeCompleter = Complete;
		_typePool.TraitCompleter = CompleteTrait;
		_typePool.DefaultResolver = ResolveDefault;
		_typePool.SizeTable.Measurer = Measure;
		
		foreach (var file in files)
			Register(file);
		
		constantResolver.RegisterLocalMembers(files.SelectMany(static file => file.Declarations));
		DeclareDerivedParameters();
		
		foreach (var file in files)
			RegisterDefaults(file);
		
		foreach (var file in files)
			RegisterTraitTags(file);
		
		foreach (var file in files)
			RegisterConstraints(file);
		
		RegisterDerivedTargets();
		
		foreach (var file in files)
			ResolveIncompleteHeaders(file);
		
		ReportRequirementCycles(files);
		ImplyDerivedConstraints();
		InheritSelfConstraints();
		ReportInheritedConflicts();
		ReportRedundantKeywords();
		
		foreach (var impl in _impls)
			RegisterImplMembers(impl);
		
		MarkCopies();
		ResolveDefaults();
		AddImpliedConformances();
		ReportRedundantBounds();
		RegisterConstructorBounds();
		foreach (var constrained in _constrainedParameters)
			_typePool.InheritSelfConstructors(constrained.Parameter);
		
		deferredGlobals = [];
		foreach (var file in files)
		{
			foreach (var declaration in file.Declarations)
			{
				using var frame = Own(declaration);
				Complete(_symbolTable.DeclarationSymbols[declaration]);
			}
		}
		
		ReportRedundantRequirements();
		CheckDefaults();
		ReportDeferredChecks();
		LinkRefinedDefaults(files);
		CheckConformances();
		CompleteDeferredGlobals();
		foreach (var file in files)
			AddMemberAttributes(file.Declarations);
		
		ReportUnreadAttributes();
		EvaluateAttributes();
		CheckImplBlocks();
		ReportVariadicTypes();
		constantResolver.SettleLocalMembers();
		_typePool.TypeCompleter = null;
		_typePool.TraitCompleter = null;
		_typePool.DefaultResolver = null;
		_typePool.SizeTable.Measurer = null;
	}
	
	private T InCopy<T>(ResolutionContext context, Func<T> evaluate) =>
		Evaluator.InCopy(context.Template?.Binding, evaluate);
	
	private void MarkCopies()
	{
		foreach (var (symbol, declaration) in _declarations)
		{
			if (symbol is FunctionSymbol function && declaration.Context.Template is { } copy)
				function.Copy = copy;
		}
	}
	
	private ISize? Measure(TypeSymbol type, Func<ISize?> computeSize)
	{
		var entry = ((Symbol)type, false);
		if (type is not (RecordSymbol or EnumSymbol) || _inProgress.Contains(entry))
			return computeSize();
		
		_inProgress.Add(entry);
		try
		{
			return computeSize();
		}
		finally
		{
			_inProgress.Remove(entry);
		}
	}
	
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
		_builder.Functions[info.Symbol] = info;
		for (var i = 0; i < info.Symbol.Parameters.Length; i++)
			_builder.VariableTypes[info.Symbol.Parameters[i]] = info.Signature.ParameterTypes[i];
	}
	
	public void RemoveLambda(FunctionInfo info)
	{
		_lambdas.Remove(info.Symbol);
		_builder.Functions.Remove(info.Symbol);
		foreach (var parameter in info.Symbol.Parameters)
			_builder.VariableTypes.Remove(parameter);
	}
	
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
	
	public FunctionInfo? FindFunctionInfo(FunctionSymbol function) =>
		_builder.Functions.ContainsKey(function) || _declarations.ContainsKey(function) ||
		_dependencyTable.Functions.ContainsKey(function)
			? GetFunctionInfo(function)
			: _typePool.FindFunctionCopy(function) ?? _typePool.FindNativeFunction(function);
	
	public FunctionInfo GetFunctionInfo(FunctionSymbol function)
	{
		if (_builder.Functions.TryGetValue(function, out var info))
		{
			_typePool.Reads?.Recall((AnswerKind.Signature, function));
			return info;
		}
		
		if (_typePool.FindFunctionCopy(function) is { } copy)
			return copy;
		
		if (_typePool.FindNativeFunction(function) is { } native)
			return native;
		
		if (!_declarations.TryGetValue(function, out var declaration))
			return _dependencyTable.Functions[function];
		
		if (declaration.Node is ConstructorNode or DestructorNode)
		{
			if (declaration.Context.Trait is { } trait)
				CompleteTrait(trait);
			else if (declaration.Context.ImplBlock is { } block)
				CollectBlockConstructors(block);
			else if (declaration.Context.ContainingType is RecordSymbol record)
				CompleteRecord(record);
			
			return _builder.Functions.TryGetValue(function, out info) ? info : CreateInvalidInfo(function, declaration);
		}
		
		if (!Enter(function, false))
			return CreateInvalidInfo(function, declaration);
		
		info = _typePool.Track((AnswerKind.Signature, function), () => declaration.Node switch
		{
			FunctionNode node => CollectFunction(function, node, declaration.Context),
			ExternalFunctionNode node => CollectExternalFunction(function, node, declaration.Context),
			_ => throw new InvalidOperationException()
		}, AnswerScope.Completion);
		
		_builder.Functions[function] = info;
		Exit();
		return info;
	}
	
	public TypeSymbol GetVariableType(VariableSymbol variable)
	{
		if (variable is GlobalSymbol global)
			return GetGlobalType(global);
		
		return _builder.VariableTypes.TryGetValue(variable, out var type)
			? type
			: _dependencyTable.VariableTypes[variable];
	}
	
	public TypeSymbol GetGlobalType(GlobalSymbol global)
	{
		if (_globalTypes.TryGetValue(global, out var type))
			return type;
		
		if (IsTemplateCopy(global) && global is { Definition: { } form, Copy: { } copy })
			return _typePool.Substitute(GetGlobalType(form), copy.Substitution);
		
		if (global is
		    {
			    ContainingType: NamedTypeSymbol { IsGenericInstance: true } instance, Definition: { } definition
		    })
			return _typePool.Substitute(GetGlobalType(definition),
				global.Copy?.Substitution ??
				TypePool.CreateMap(instance.Definition.TypeParameters, instance.TypeArguments));
		
		if (!_declarations.TryGetValue(global, out var declaration))
			return _dependencyTable.Globals[global].Type;
		
		if (!Enter(global, false))
			return NativeSymbols.Invalid;
		
		var node = (GlobalNode)declaration.Node;
		type = RejectValueDyn(node.Type, declaration.Context.ResolveType(node.Type));
		var visibility = GetEffectiveVisibility(global.Visibility, declaration.Context, global.Name);
		ReportHiddenType(node.Type, type, visibility, global.Name);
		_globalTypes[global] = type;
		Exit();
		return type;
	}
	
	public InstanceValue EvaluateTypeConstant(TypeConstantUse use)
	{
		if (TypePool.ContainsTypeParameters(use) || FindTypeConstantSource(use) is not var (declared, map))
			return default;
		
		var index = _typeConstantsInProgress.FindIndex(entry => entry.Use == use);
		if (index >= 0)
		{
			foreach (var (_, member) in _typeConstantsInProgress.Skip(index))
				if (_cyclic.Add(member))
					Diagnostics.Add(new(DiagnosticSeverity.Error, member.Syntax.Identifier.SourceLocation,
						$"'{member.Name}' depends on its own value"));
			
			return new(InvalidConstant.Instance);
		}
		
		_typeConstantsInProgress.Add((use, declared));
		try
		{
			var instance = GetGlobalInfo(declared) is { } info
				? _typePool.FindInstanceValue(info.Value, _typePool.Substitute(info.Type, map), map, declared.Copy,
					info.File, false)
				: default;
			
			return _cyclic.Contains(declared) ? new(InvalidConstant.Instance) : instance;
		}
		finally
		{
			_typeConstantsInProgress.RemoveAt(_typeConstantsInProgress.Count - 1);
		}
	}
	
	public (GlobalSymbol Declared, Constant? Value)? DescribeTypeConstant(TypeConstantUse use) =>
		!TypePool.ContainsTypeParameters(use) && FindTypeConstantSource(use) is var (declared, _)
			? (declared, EvaluateTypeConstant(use).Fold(false))
			: null;
	
	private (GlobalSymbol Declared, Dictionary<TypeParameterSymbol, TypeSymbol> Map)? FindTypeConstantSource(
		TypeConstantUse use)
	{
		var (type, trait, constant) = use;
		if (trait is null)
			return (constant, _typePool.GetTypeConstantMap(use));
		
		if (_typePool.FindConformance(type, trait) is not { } conformance)
			return null;
		
		var written = FindConstantWitness(conformance, constant);
		var copied = written is null || written == constant
			? _typePool.FindCopyConstant(type, constant, conformance)
			: null;
		
		if ((copied ?? written) is not { } witness)
			return null;
		
		var declared = witness.Trait is null && witness.Impl is null
			? type.GetStaticField(witness.Name) ?? witness
			: witness;
		
		return (declared, witness.Impl is not null
			? _typePool.GetConformanceMap(conformance, type)
			: _typePool.GetTypeConstantMap(use));
	}
	
	private static GlobalSymbol? FindConstantWitness(Conformance conformance, GlobalSymbol requirement) =>
		conformance.ConstantWitnesses.GetValueOrDefault(requirement) ??
		(FindConstantCandidate(conformance, requirement.Name) is { IsConstant: true } candidate ? candidate : null) ??
		(requirement.Syntax.Initializer is not null ? requirement : null);
	
	public GlobalInfo? GetGlobalInfo(GlobalSymbol global) =>
		_typePool.Track((AnswerKind.Global, global), () => FindGlobalInfo(global));
	
	private GlobalInfo? FindGlobalInfo(GlobalSymbol global)
	{
		if (_builder.Globals.TryGetValue(global, out var info))
			return info;
		
		if (IsTemplateCopy(global) && global is { Definition: { } form, Copy: { } copy })
			return GetTemplateCopyInfo(global, form, copy);
		
		if (global is { ContainingType: NamedTypeSymbol { IsGenericInstance: true }, Definition: { } definition })
			return GetGlobalInfo(definition) is null
				? null
				: _typePool.InstantiateGlobal(global, Modules);
		
		if (!_declarations.TryGetValue(global, out var declaration))
			return _dependencyTable.Globals[global];
		
		var type = GetGlobalType(global);
		if (!Enter(global, true))
			return null;
		
		var node = (GlobalNode)declaration.Node;
		var context = declaration.Context;
		var (initializer, value) = InCopy(context, () =>
		{
			var resolved = node.Initializer is { } expression
				? constants!.ResolveInitializer(expression, type, context)
				: null;
			
			return (resolved, type is InvalidType
				? InvalidConstant.Instance
				: resolved is null
					? null
					: Evaluator.EvaluateRequired(resolved) ??
					  ((global.ContainingType is NamedTypeSymbol { IsGenericDefinition: true } ||
					    global.Trait is not null ||
					    global.Impl is not null) && IsParametric(resolved)
						  ? new ParametricConstant(resolved)
						  : null));
		});
		
		if (node.IsConstant && type is not InvalidType && _typePool.NeedsDrop(type))
			Diagnostics.Add(new(DiagnosticSeverity.Error, node.Type.SourceLocation,
				"Cannot store values with destructors in constants"));
		
		var mangledName = global.IsImport ? global.ExternalName! : context.Mangle(global);
		
		info = new GlobalInfo(mangledName, global, type, initializer, value, context.File);
		_builder.Globals[global] = info;
		if (global.ContainingType is NamedTypeSymbol { IsGenericDefinition: true })
			_typePool.RegisterGenericGlobal(info);
		
		Exit();
		return info;
	}
	
	private static bool IsTemplateCopy(GlobalSymbol global) => global.Impl is not null || global.Trait is not null;
	
	private readonly Dictionary<GlobalSymbol, GlobalInfo> _templateCopyGlobals = [];
	
	private GlobalInfo? GetTemplateCopyInfo(GlobalSymbol global, GlobalSymbol form, TemplateBinding copy)
	{
		if (_templateCopyGlobals.TryGetValue(global, out var existing))
			return existing;
		
		if (GetGlobalInfo(form) is not { } definition)
			return null;
		
		var value = definition.Value is ParametricConstant parametric && global.Trait is null
			? Evaluator.InCopy(copy, () => Evaluator.EvaluateInstance(parametric.Value, copy.Substitution))
			: definition.Value;
		
		return _templateCopyGlobals[global] = definition with
		{
			Symbol = global,
			Type = _typePool.Substitute(definition.Type, copy.Substitution),
			Value = value ?? InvalidConstant.Instance
		};
	}
	
	private GlobalInfo? FindDeclaredGlobal(GlobalSymbol global) =>
		Declares(global) ? GetGlobalInfo(global) : _typePool.GlobalInfos?.Invoke(global);
	
	private bool Declares(GlobalSymbol global) => global.Definition is { } definition
		? Declares(definition)
		: _declarations.ContainsKey(global) || _dependencyTable.Globals.ContainsKey(global);
	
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
	
	private void CompleteDeferredGlobals()
	{
		var globals = deferredGlobals ?? [];
		deferredGlobals = null;
		foreach (var global in globals)
		{
			using var frame = Own(global);
			GetGlobalInfo(global);
		}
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
	
	private void Register(FileNode node)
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
			GenericTypes = [],
			DeferConstraintCheck = DeferConstraintCheck,
			UsedTestNames = UsedTestNames,
			RecordName = RecordName,
			Probe = Probe
		};
		
		RecordModuleName(node.ModuleName.Parts);
		var imports = CollectImports(node, context);
		_builder.ImportEnvironments[file] = imports;
		context = context with { Imports = imports };
		_fileContexts[node] = context;
		_memberContexts[node] = context;
		
		foreach (var declaration in node.Declarations)
		{
			var declarationContext = WithTemplate(context, declaration);
			var symbol = _symbolTable.DeclarationSymbols[declaration];
			_declarations[symbol] = new(declaration, WithTypeParameters(declarationContext, symbol));
			if (symbol is EnumSymbol { HasPayload: false, IsMatch: false } enumType)
				_typePool.RegisterEnumConversions(enumType);
			
			if (symbol is ImplSymbol impl)
				_impls.Add(impl);
			
			IEnumerable<IDeclarationNode> members = declaration switch
			{
				RecordNode record => [..record.Members, ..record.Forms],
				EnumNode enumNode => enumNode.Members,
				TraitNode trait => [..trait.Members, ..trait.Forms],
				_ => []
			};
			
			var memberContext = symbol is TraitSymbol traitSymbol
				? declarationContext with { ContainingType = traitSymbol.Self, Trait = traitSymbol }
				: declarationContext with { ContainingType = symbol as TypeSymbol };
			
			_memberContexts[declaration] = memberContext;
			foreach (var member in members)
			{
				var templated = WithTemplate(memberContext, member);
				var memberSymbol = _symbolTable.DeclarationSymbols[member];
				_declarations[memberSymbol] = new(member, WithTypeParameters(templated, memberSymbol));
				if (member is not PropertyNode property)
					continue;
				
				foreach (var accessor in property.Accessors)
					_declarations[_symbolTable.DeclarationSymbols[accessor]] = new(accessor, templated);
			}
		}
	}
}