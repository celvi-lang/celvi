using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly List<IBodies> _projects = [];
	private readonly Dictionary<TypeSymbol, List<(SourceLocation Form, string Message)>> _instanceErrors = [];
	private readonly List<Diagnostic> _expansionDiagnostics = [];
	
	public FunctionInfo FindFunctionCopy(FunctionInfo function, IEnumerable<Symbol>? siblings,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active) => siblings is not null &&
		                                                           FindFormCopy(siblings, function.Symbol,
			                                                           active) is FunctionSymbol copy &&
		                                                           FindSignature(copy) is { } info
		? function.TypeArguments.IsDefaultOrEmpty ? info : InstantiateFunction(info, function.TypeArguments)
		: function;
	
	public static TypeConstantUse FindConstantCopy(TypeConstantUse use, IEnumerable<Symbol>? siblings,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active) => siblings is not null &&
		                                                           FindFormCopy(siblings, use.Constant,
			                                                           active) is GlobalSymbol copy
		? use with { Constant = copy }
		: use;
	
	public void AddInstanceError(TypeSymbol type, SourceLocation form, string message) =>
		Open.Report(() => _instanceErrors.GetOrAdd(type).Add((form, message)));
	
	public IReadOnlyList<(SourceLocation Form, string Message)> GetInstanceErrors(TypeSymbol type) =>
		_instanceErrors.GetValueOrDefault(type, []);
	
	public bool TakeInstanceErrors(TypeSymbol type) => _instanceErrors.Remove(type);
	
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
	
	public MemberCopies ExpandTrait(TraitType trait) =>
		trait.Trait.Node.Forms.IsEmpty || Open.Contains(AnswerKind.TraitCopies, trait)
			? MemberCopies.Empty
			: _traitCopies.Ask(trait);
	
	public MemberCopies ExpandImpl(ImplSymbol impl, TypeSymbol type) =>
		impl.Node.Forms.IsEmpty || type is not NamedTypeSymbol named ||
		Open.Contains(AnswerKind.ImplCopies, (impl, named))
			? MemberCopies.Empty
			: _implCopies.Ask((impl, named));
	
	private IReadOnlyList<TraitType> ExpandRequirements(TraitType trait) =>
		trait.Trait.Node.RequirementForms.IsEmpty || Open.Contains(AnswerKind.RequirementCopies, trait)
			? []
			: _requirementCopies.Ask(trait);
	
	private static IReadOnlyList<InstanceCopy> ExpandInstance(RecordSymbol instance) =>
		instance.Listed.Copies;
	
	private static IReadOnlyList<CaseCopy> ExpandEnumInstance(EnumSymbol instance) =>
		instance.Listed.CaseCopies;
	
	private IReadOnlyList<TraitType> CopyRequirements(TraitType trait) =>
		Expand<IReadOnlyList<TraitType>>(trait, trait.Trait.Node, [], bodies => bodies.ExpandRequirements(trait));
	
	private MemberCopies CopyMembers(TraitType trait) =>
		Expand(trait, trait.Trait.Node, MemberCopies.Empty, bodies => bodies.ExpandTrait(trait));
	
	private MemberCopies CopyMembers((ImplSymbol Impl, NamedTypeSymbol Type) key) =>
		Expand(key.Type, key.Impl.Node, MemberCopies.Empty, bodies => bodies.ExpandImpl(key.Impl, key.Type));
	
	private TCopies Expand<TCopies>(TypeSymbol subject, IDeclarationNode declaration, TCopies none,
		Func<IBodies, TCopies> expand)
	{
		if (_projects.FindLast(project => project.Declares(declaration)) is not { } owner)
			return none;
		
		var found = new List<Diagnostic>();
		var copies = owner.Detach(() => expand(owner), declaration, found);
		if (owner == Open.Bodies)
			Open.Report(() => _expansionDiagnostics.AddRange(found));
		else
			foreach (var error in found.Where(static error => error.Severity == DiagnosticSeverity.Error))
				AddInstanceError(subject, error.SourceLocation, error.Message);
		
		return copies;
	}
}