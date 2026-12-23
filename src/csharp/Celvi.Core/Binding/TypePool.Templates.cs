using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public interface ITemplateExpander
{
	bool Declares(IDeclarationNode declaration);
	
	IReadOnlyList<InstanceCopy> ExpandInstance(RecordSymbol instance);
	
	IReadOnlyList<CaseCopy> ExpandEnumInstance(EnumSymbol instance);
	
	IReadOnlyList<TraitType> ExpandRequirements(TraitType trait);
	
	MemberCopies ExpandTrait(TraitType trait);
	
	MemberCopies ExpandImpl(ImplSymbol impl, NamedTypeSymbol type);
	
	T Detach<T>(IDeclarationNode owner, Func<T> resolve, List<Diagnostic> diagnostics);
}

public sealed partial class TypePool
{
	private readonly List<ITemplateExpander> _expanders = [];
	private readonly Dictionary<RecordSymbol, IReadOnlyList<InstanceCopy>> _instanceCopies = [];
	private readonly Dictionary<EnumSymbol, IReadOnlyList<CaseCopy>> _caseCopies = [];
	private readonly Dictionary<TraitType, IReadOnlyList<TraitType>> _requirementCopies = [];
	private readonly Dictionary<TraitType, MemberCopies> _traitCopies = [];
	private readonly Dictionary<(ImplSymbol, NamedTypeSymbol), MemberCopies> _implCopies = [];
	private readonly Dictionary<FunctionSymbol, FunctionInfo> _functionCopies = [];
	private readonly Dictionary<TypeSymbol, List<(SourceLocation Form, string Message)>> _instanceErrors = [];
	private readonly List<Diagnostic> _expansionDiagnostics = [];
	
	public void AddExpander(ITemplateExpander expander) => _expanders.Add(expander);
	
	public void AddFunctionCopy(FunctionInfo info) => _functionCopies[info.Symbol] = info;
	
	public FunctionInfo FindFunctionCopy(FunctionInfo function, IEnumerable<Symbol>? siblings,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active) => siblings is not null &&
		                                                           FindFormCopy(siblings, function.Symbol,
			                                                           active) is FunctionSymbol copy &&
		                                                           FunctionInfos?.Invoke(copy) is { } info
		? function.TypeArguments.IsDefaultOrEmpty ? info : InstantiateFunction(info, function.TypeArguments)
		: function;
	
	public static TypeConstantUse FindConstantCopy(TypeConstantUse use, IEnumerable<Symbol>? siblings,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active) => siblings is not null &&
		                                                           FindFormCopy(siblings, use.Constant,
			                                                           active) is GlobalSymbol copy
		? use with { Constant = copy }
		: use;
	
	public FunctionInfo? FindFunctionCopy(FunctionSymbol function) =>
		_functionCopies.TryGetValue(function, out var info) ? info : null;
	
	public void AddInstanceError(TypeSymbol type, SourceLocation form, string message) =>
		_instanceErrors.GetOrAdd(type).Add((form, message));
	
	public IReadOnlyList<(SourceLocation Form, string Message)> TakeInstanceErrors(TypeSymbol type) =>
		_instanceErrors.Remove(type, out var errors) ? errors : [];
	
	public List<Diagnostic> TakeInstanceErrors()
	{
		List<Diagnostic> errors =
		[
			.._expansionDiagnostics,
			.._instanceErrors.Values.SelectMany(static errors => errors)
				.Select(static error => new Diagnostic(DiagnosticSeverity.Error, error.Form, error.Message))
		];
		
		_expansionDiagnostics.Clear();
		_instanceErrors.Clear();
		return errors;
	}
	
	public MemberCopies ExpandTrait(TraitType trait) => trait.Trait.Node.Forms.IsEmpty
		? MemberCopies.Empty
		: Expand(_traitCopies, trait, trait, trait.Trait.Node, MemberCopies.Empty,
			expander => expander.ExpandTrait(trait));
	
	public MemberCopies ExpandImpl(ImplSymbol impl, TypeSymbol type) =>
		impl.Node.Forms.IsEmpty || type is not NamedTypeSymbol named
			? MemberCopies.Empty
			: Expand(_implCopies, (impl, named), named, impl.Node, MemberCopies.Empty,
				expander => expander.ExpandImpl(impl, named));
	
	private IReadOnlyList<TraitType> ExpandRequirements(TraitType trait) =>
		trait.Trait.Node.RequirementForms.IsEmpty
			? []
			: Expand(_requirementCopies, trait, trait, trait.Trait.Node, [],
				expander => expander.ExpandRequirements(trait));
	
	private IReadOnlyList<InstanceCopy> ExpandInstance(RecordSymbol instance)
	{
		instance.Expand?.Invoke(instance);
		return _instanceCopies.GetValueOrDefault(instance, []);
	}
	
	private IReadOnlyList<CaseCopy> ExpandEnumInstance(EnumSymbol instance)
	{
		instance.Expand?.Invoke(instance);
		return _caseCopies.GetValueOrDefault(instance, []);
	}
	
	private IReadOnlyList<InstanceCopy> CreateCopies(RecordSymbol instance) =>
		((RecordSymbol)instance.Definition).Node is { Forms.IsEmpty: false } node
			? Expand(_instanceCopies, instance, instance, node, [], expander => expander.ExpandInstance(instance))
			: [];
	
	private IReadOnlyList<CaseCopy> CreateCopies(EnumSymbol instance) =>
		(EnumSymbol)instance.Definition is { CaseForms.IsEmpty: false } definition
			? Expand(_caseCopies, instance, instance, definition.Node, [],
				expander => expander.ExpandEnumInstance(instance))
			: [];
	
	private TCopies Expand<TKey, TCopies>(Dictionary<TKey, TCopies> copies, TKey key, TypeSymbol subject,
		IDeclarationNode declaration, TCopies none, Func<ITemplateExpander, TCopies> expand) where TKey : notnull
	{
		if (copies.TryGetValue(key, out var existing))
		{
			Reads?.Recall((copies, key));
			return existing;
		}
		
		if (_expanders.FindLast(expander => expander.Declares(declaration)) is not { } owner)
			return none;
		
		copies[key] = none;
		var found = new List<Diagnostic>();
		copies[key] = Track((copies, key), () => owner.Detach(declaration, () => expand(owner), found));
		if (owner == _expanders[^1])
		{
			_expansionDiagnostics.AddRange(found);
			return copies[key];
		}
		
		foreach (var error in found.Where(static error => error.Severity == DiagnosticSeverity.Error))
			AddInstanceError(subject, error.SourceLocation, error.Message);
		
		return copies[key];
	}
}