using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<(FileSymbol File, TypeSymbol Type, MethodQuery Query), List<MethodSymbol>>
		_methodCache = [];
	
	private int methodCacheVersion;
	
	private IResolvedExpressionNode VisitMemberCall(CallExpressionNode node, AccessExpressionNode access,
		IndexerExpressionNode? indexer = null)
	{
		if (FindTraitView(access.Target) is var (trait, view))
			return VisitTraitCall(node, access, trait, view, indexer);
		
		if (CurrentResolutionContext.TryResolveExpressionAsType(access.Target) is { } type)
		{
			ProbeMember(access, () => GetStaticCandidates(type));
			return indexer is not null && type is EnumSymbol && HasCase(type, access.Member.Text)
				? Error(node, "Cannot pass type arguments to cases", indexer.SourceLocation)
				: VisitStaticCall(node, access, ResolveStaticOwner(node, access, type), indexer);
		}
		
		if (access.Member.Type != TokenType.Identifier)
			return Error(node, $"Cannot call '{access.Member.Text}' through a value", access.Member.SourceLocation);
		
		var target = AsPlace(VisitNode(access.Target, null));
		if (target is ResolvedLiteralExpressionNode { Type: UntypedType })
			target = MaterializeAsDefault(target);
		
		if (IsInvalid(target))
			return VisitIndirectCall(node, target);
		
		var targetType = target.Type;
		ProbeMember(access, () => GetValueMemberCandidates(targetType));
		var owner = GetMemberOwner(target.Type, access.Member.Text);
		if (owner is DynType dyn)
			return VisitDynCall(node, access, DereferenceTo(owner, target, access.Target), dyn, indexer);
		
		if (FindMember(owner, access.Member.Text) is FieldSymbol or PropertySymbol ||
		    GetPropertyMember(owner, access.Member.Text) is not null)
			return VisitIndirectCall(node, Index(indexer, ResolveAccess(access, target)));
		
		var functions = FindFunctions(owner, access.Member.Text);
		var methods = functions.Where(static function => function.HasReceiver).ToArray();
		if (methods.Length == 0)
		{
			RecordCallees(node.Target, functions.Select(static function => function.Function));
			if (functions.Any(function => IsUnfinished(function.Function)))
				return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
			
			return Error(node, DescribeMissingMember(owner, access.Member.Text), access.Member.SourceLocation);
		}
		
		var accessible = methods.Where(method => CanAccess(owner, method.Function)).ToArray();
		if (accessible.Length == 0)
			return Error(node, ReportHiddenMember(access.Member.SourceLocation, access.Member.Text, methods));
		
		target = DereferenceTo(owner, target, access.Target);
		return ResolveMethodCall(node, access.Member.Text, accessible, owner, target, indexer);
	}
	
	private IResolvedExpressionNode Index(IndexerExpressionNode? indexer, IResolvedExpressionNode target) =>
		indexer is null ? target : ResolveIndexing(indexer, target);
	
	private IResolvedExpressionNode? VisitBuiltInPick(CallExpressionNode node, Token op, TypeSymbol type)
	{
		if (op.Type == TokenType.Identifier || type is not (PrimitiveType or PointerType))
			return null;
		
		OperationImpl[] operations = [.._operatorRegistry.GetOwnedCandidates(op.Type, type)];
		
		ICallable[] owned =
		[
			..operations.Select(ICallable (operation) =>
				IsAssignment(op.Type) ? new StoreCallable(operation, op, _typePool) : operation)
		];
		
		return owned.Length == 0 ? null : ResolveCall(node, $"{type.Name}.{op.Text}", owned, null);
	}
	
	private readonly record struct MethodQuery(string? Name, TokenType? Operator)
	{
		public bool Finds(MethodSymbol method) =>
			Operator is { } op ? method.Function.Operator == op : method.Name == Name;
	}
	
	private IReadOnlyList<MethodSymbol> GetMethods(TypeSymbol type, string writtenName) =>
		GetMethods(type, new MethodQuery(writtenName, null));
	
	private IReadOnlyList<MethodSymbol> GetMethods(TypeSymbol type, MethodQuery query)
	{
		if (FindLocalFunction(type, query) is { } local)
			return [local];
		
		RequireMember(type, query);
		if (methodCacheVersion != _typePool.ConformanceVersion)
		{
			_methodCache.Clear();
			methodCacheVersion = _typePool.ConformanceVersion;
		}
		
		var key = (CurrentResolutionContext.File, type, query);
		if (_methodCache.TryGetValue(key, out var cached))
			return cached;
		
		var found = _typePool.Open.Watch<List<MethodSymbol>>(() => [..FindMethods(type, query)], out var isFinal);
		if (isFinal && !_typePool.Open.SawUnfinished && methodCacheVersion == _typePool.ConformanceVersion)
			_methodCache[key] = found;
		
		return found;
	}
	
	private IReadOnlyList<MethodSymbol> GetOperators(TypeSymbol type, TokenType op) =>
		GetMethods(type, new MethodQuery(null, op));
	
	private IEnumerable<MethodSymbol> FindMethods(TypeSymbol type, MethodQuery query)
	{
		var own = type.Methods.Where(query.Finds).ToList();
		return own.Concat(GetTraitMethods(type, query).Where(method =>
			method.Function.Impl is not { IsExtension: true } impl ||
			!own.Any(member => HidesExtension(member.Function, method.Function, impl))));
	}
	
	private bool HidesExtension(FunctionSymbol member, FunctionSymbol extension, ImplSymbol impl)
	{
		var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
		if (_typePool.GetMemberBlockTarget(impl) is NamedTypeSymbol { TypeParameters: var declared })
			for (var i = 0; i < declared.Length && i < impl.TargetArguments.Length; i++)
				if (impl.TargetArguments[i] is TypeParameterSymbol parameter)
					map[parameter] = declared[i];
		
		var own = GetFunctionInfo(member).Signature;
		var added = _typePool.SubstituteSignature(GetFunctionInfo(extension).Signature, map);
		return own.ParameterTypes.SequenceEqual(added.ParameterTypes) &&
		       Enumerable.Range(0, own.ParameterTypes.Length).All(i => own.GetMode(i) == added.GetMode(i));
	}
	
	private bool IsActive(ImplSymbol impl)
	{
		if (impl.ExtensionFile is not { Module: var module })
			return true;
		
		var context = CurrentResolutionContext;
		return context.File.Module == module || context.Imports?.Activates(module) == true;
	}
	
	private bool IsVisibleExtensionMember(ImplSymbol impl, Visibility visibility)
	{
		if (impl.ExtensionFile is not { } file)
			return true;
		
		var context = CurrentResolutionContext;
		return visibility switch
		{
			Visibility.Private => context.File == file,
			Visibility.Module => context.File.Module == file.Module,
			Visibility.Project => context.Modules is not { } modules || modules.AssemblyName == impl.ExtensionAssembly,
			_ => true
		};
	}
	
	private IEnumerable<ImplSymbol> GetActiveMemberBlocks(TypeSymbol type) =>
		_typePool.FindMemberBlocks(type).Where(IsActive);
	
	private IEnumerable<MethodSymbol> GetTraitMethods(TypeSymbol type, MethodQuery query)
	{
		if (type is DynType dyn)
			return GetDynTraits(dyn)
				.SelectMany(trait => GetInstanceMethods(trait, query))
				.Where(method => IsDynMember(method.Function));
		
		if (type is TypeParameterSymbol parameter)
			return GetNarrowedBounds(parameter).SelectMany(trait => GetInstanceMethods(trait, query))
				.Concat(GetActiveMemberBlocks(parameter).SelectMany(impl => impl.Functions.Where(method =>
					query.Finds(method) && IsVisibleExtensionMember(impl, method.Function.Visibility))));
		
		var conformances = GetVisibleConformances(type).ToList();
		return GetImpls(conformances, type)
			.SelectMany(impl => impl.Functions.Concat(_typePool.ExpandImpl(impl, type).Functions).Where(method =>
				query.Finds(method) && IsVisibleExtensionMember(impl, method.Function.Visibility)))
			.Concat(conformances.SelectMany(conformance =>
				GetInstanceMethods(_typePool.GetConformanceTrait(conformance, type), query)
					.Where(method => method.Function.Visibility == Visibility.Private ||
					                 IsDefaultWitness(conformance, method.Function) &&
					                 _typePool.FindCopyWitness(type, method.Function, conformance) is null)));
	}
	
	private IEnumerable<MethodSymbol> GetInstanceMethods(TraitType trait, string writtenName) =>
		GetInstanceMethods(trait, new MethodQuery(writtenName, null));
	
	private IEnumerable<MethodSymbol> GetInstanceMethods(TraitType trait, MethodQuery query)
	{
		var methods = trait.Trait.Functions.Concat(_typePool.ExpandTrait(trait).Functions)
			.Where(method => query.Finds(method) && method.Function.Refines is null);
		
		return trait.Arguments.IsEmpty
			? methods
			: methods.Select(method => new MethodSymbol(method.Name, method.Function)
			{
				TraitArguments = trait.Arguments
			});
	}
	
	private IEnumerable<MethodSymbol> GetPickedMethods(TraitType trait, TypeSymbol self, string name)
	{
		var visited = new HashSet<TraitType>();
		var pending = new Queue<TraitType>([trait]);
		while (pending.TryDequeue(out var current))
		{
			if (!visited.Add(current))
				continue;
			
			foreach (var method in GetInstanceMethods(current, name))
				yield return method;
			
			foreach (var required in _typePool.GetRequiredTraits(current, self))
				pending.Enqueue(required);
		}
	}
	
	private IEnumerable<Conformance> GetVisibleConformances(TypeSymbol type) => _typePool.FindConformances(type)
		.Where(conformance => CurrentResolutionContext.IsVisible(conformance.Trait));
	
	private IEnumerable<ImplSymbol> GetImpls(IEnumerable<Conformance> conformances, TypeSymbol type) => conformances
		.Select(static conformance => conformance.Impl)
		.OfType<ImplSymbol>()
		.Concat(GetActiveMemberBlocks(type))
		.ToOrderedSet();
}