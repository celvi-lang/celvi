using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector
{
	private sealed record Batch
	(
		FileNode File,
		IDeclarationNode Owner,
		ImmutableArray<IDeclarationNode> Members,
		bool DeclaresOwner = true
	)
	{
		public OpenCopy? Copy { get; init; }
	}
	
	private readonly Queue<(AnswerKind Kind, Batch Batch, Action<Batch> Pass)?> _steps = [];
	private readonly OrderedSet<TypeParameterSymbol> _openParameters = [];
	private readonly List<TraitSymbol> _openRequirements = [];
	
	private void Declare(ImmutableArray<Batch> batches)
	{
		ImmutableArray<Action<Batch>> headerPasses =
		[
			Register, RegisterAttributes, RegisterLocalMembers, DeclareDerivedParameters, RegisterDefaults,
			RegisterTraitTag, RegisterConstraints
		];
		
		foreach (var pass in headerPasses)
			AddSteps(AnswerKind.Header, pass);
		
		AddSteps(AnswerKind.MemberHeaders, RegisterMemberConstraints);
		_steps.Enqueue(null);
		AddSteps(AnswerKind.MemberHeaders, RegisterImplMembers);
		AddSteps(AnswerKind.MemberHeaders, SetCopies);
		FinishSteps();
		return;
		
		void AddSteps(AnswerKind kind, Action<Batch> pass)
		{
			foreach (var batch in batches)
				_steps.Enqueue((kind, batch, pass));
		}
	}
	
	public void DeclareGenerated(IDeclarationNode owner, IDeclarationNode container)
	{
		ImmutableArray<IDeclarationNode> added =
		[
			..owner.OwnedDeclarations.Where(node =>
				node is not TemplateNode && !_symbolTable.DeclarationSymbols.ContainsKey(node))
		];
		
		var file = _symbolTable.DeclarationSymbols[container] as FileSymbol;
		if (file is null)
			_symbols.Update(container);
		else
			_symbols.Add(file, added);
		
		Containment?.AddAccessors(added);
		if (file is null)
		{
			Declare([new(_memberContexts[owner].File.Syntax, owner, added, false)]);
			return;
		}
		
		bodies!.Await(file.Syntax, owner.OwnedDeclarations);
		foreach (var declaration in added.Where(static declaration => declaration is not ImplNode))
			Modules.AddGenerated(file, _symbolTable.DeclarationSymbols[declaration]);
		
		foreach (var context in _fileContexts.Values)
			context.Imports!.Forget(file.Module);
		
		Declare([
			..added.Select(declaration => new Batch(file.Syntax, declaration, [..declaration.OwnedDeclarations]))
		]);
	}
	
	public void FinishSteps()
	{
		if (_steps.Count == 0)
			return;
		
		var waiting = new List<(AnswerKind, Batch, Action<Batch>)?>();
		while (_steps.TryDequeue(out var step))
		{
			if (step is not var (kind, batch, pass))
				FinishHeaders();
			else if (_typePool.Open.Contains(AnswerKind.Header, batch.Owner) ||
			         _typePool.Open.Contains(kind, batch.Owner))
				waiting.Add(step);
			else
				InHeader(kind, batch.Owner, () => pass(batch));
		}
		
		waiting.ForEach(_steps.Enqueue);
		FinishHeaders();
		RegisterConstructorBounds();
		foreach (var parameter in _openParameters.ToList())
		{
			_typePool.RegisterEnumOperations(parameter);
			_typePool.InheritSelfConstructors(parameter);
			if (!_typePool.Open.IsInHeader)
				_openParameters.Remove(parameter);
		}
		
		_typePool.ResetFacts();
		if (!_typePool.Open.IsInHeader)
			FinishSteps();
	}
	
	private void InHeader(AnswerKind kind, IDeclarationNode owner, Action run) => _typePool.Open.Enter(kind, owner,
		() =>
		{
			run();
			return owner;
		}, out _);
	
	private void FinishHeaders()
	{
		if (!_typePool.Open.IsInHeader)
			ReportRequirementCycles();
		
		_typePool.ResetFacts();
		RegisterDerivedTargets();
	}
	
	private IEnumerable<Symbol> GetSymbols(Batch batch) =>
		GetSymbols(batch.DeclaresOwner ? [batch.Owner] : batch.Members);
	
	private IEnumerable<Symbol> GetSymbols(IEnumerable<IDeclarationNode> declarations) =>
		declarations.SelectMany(declaration => GetSymbols(declaration.OwnedDeclarations)
			.Prepend(_symbolTable.DeclarationSymbols[declaration]));
	
	public bool DeclaresParameter((AnswerKind Kind, object Key) header, TypeParameterSymbol parameter)
	{
		var owner = (IDeclarationNode)header.Key;
		return GetSymbols(header.Kind == AnswerKind.Header ? [owner] : owner.OwnedDeclarations)
			.Any(symbol => GetOwnParameters(symbol).Contains(parameter) ||
			               symbol is TraitSymbol trait && trait.Self == parameter);
	}
	
	private void Register(Batch batch)
	{
		var (file, owner, members, declaresOwner) = batch;
		var symbol = _symbolTable.DeclarationSymbols[owner];
		if (declaresOwner)
			RegisterOwner(owner, symbol, _fileContexts[file]);
		
		if (symbol is EnumSymbol enumType && batch.Copy is null && !bodies!.IsWaiting(owner))
			_typePool.AddEnumOperations(enumType);
		
		if (owner is not ImplNode)
			foreach (var member in members)
				RegisterMember(member, _memberContexts[owner]);
	}
	
	private void RegisterOwner(IDeclarationNode owner, Symbol symbol, ResolutionContext fileContext)
	{
		var context = WithTemplate(fileContext, owner);
		_declarations[symbol] = new(owner, WithTypeParameters(context, symbol));
		if (symbol is ImplSymbol impl)
			_impls.Add(impl);
		
		_memberContexts[owner] = symbol is TraitSymbol trait
			? context with { ContainingType = trait.Self, Trait = trait }
			: context with { ContainingType = symbol as TypeSymbol };
	}
	
	private void RegisterMember(IDeclarationNode member, ResolutionContext ownerContext)
	{
		var context = WithTemplate(ownerContext, member);
		var symbol = _symbolTable.DeclarationSymbols[member];
		_declarations[symbol] = new(member, WithTypeParameters(context, symbol));
		if (member is not PropertyNode property)
			return;
		
		foreach (var accessor in property.Accessors)
			_declarations[_symbolTable.DeclarationSymbols[accessor]] = new(accessor, context);
	}
	
	private void RegisterLocalMembers(Batch batch)
	{
		if (batch.Copy is null && !bodies!.IsWaiting(batch.Owner))
			bodies.RegisterLocalMembers([batch.Owner]);
	}
	
	private void SetCopies(Batch batch)
	{
		foreach (var function in GetSymbols(batch).OfType<FunctionSymbol>())
			function.Copy = _declarations[function].Context.Template;
	}
}