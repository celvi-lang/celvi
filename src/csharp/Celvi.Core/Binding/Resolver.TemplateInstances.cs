using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private void ReportInstanceErrors(TypeSymbol type, SourceLocation location)
	{
		if (isRereadingHeaders)
			return;
		
		var errors = _typePool.GetInstanceErrors(type);
		if (errors.Count > 0)
			Note(new InstanceErrors(type, CurrentOwner, [
				..errors.Select(error =>
					new Diagnostic(DiagnosticSeverity.Error, location, error.Message))
			]));
	}
	
	public T Detach<T>(Func<T> resolve, IDeclarationNode? owner = null, List<Diagnostic>? errors = null)
	{
		var inference = (survey, settledTypes, settledSurvey);
		var targets = (storeTarget, placeTarget);
		var outerNames = (expandingOwner, searchedName);
		var capturedSignatureErrors = _signatures.Diagnostics.Redirect(errors);
		(survey, settledTypes, settledSurvey) = (null, null, null);
		(storeTarget, placeTarget) = (null, null);
		(expandingOwner, searchedName) = (owner, null);
		try
		{
			return Separate(errors, () => _evaluator.Isolate(resolve));
		}
		finally
		{
			(survey, settledTypes, settledSurvey) = inference;
			(storeTarget, placeTarget) = targets;
			(expandingOwner, searchedName) = outerNames;
			_signatures.Diagnostics.Redirect(capturedSignatureErrors);
		}
	}
	
	public IReadOnlyList<InstanceCopy> ExpandInstance(RecordSymbol instance)
	{
		var definition = (RecordSymbol)instance.Definition;
		var context = _signatures.MemberContexts[definition.Node];
		var copies = new List<InstanceCopy>();
		var functionNames = instance.Methods.Select(static method => method.Name).ToHashSet();
		var names = instance.Members.Where(static member => member is not MethodSymbol)
			.Select(static member => member.Name)
			.Concat(instance.StaticFields.Select(static global => global.Name))
			.Concat(instance.Properties.Select(static property => property.Name))
			.ToHashSet();
		
		var map = TypePool.CreateMap(definition.TypeParameters, instance.TypeArguments);
		var instanceBinding = new TemplateBinding(_typePool, map)
		{
			Instance = instance,
			Siblings = () => _typePool.GetInstanceCopies(instance)
		};
		
		var forms = definition.Node.Forms;
		foreach (var (node, binding) in BindForms(forms, static form => form.SourceLocation, context, instanceBinding))
		{
			var form = _symbolTable.DeclarationSymbols[node];
			if (form is FunctionSymbol { Kind: FunctionKind.Constructor } constructor)
			{
				Add(CopyFunction(constructor, constructor.Name, binding), null);
				continue;
			}
			
			var formName = Templates.FormNames[node];
			if (ComputeName(formName, context with { Template = TemplateScope.Of(binding) }) is not { } name)
				continue;
			
			var isFree = form is FunctionSymbol
				? functionNames.Add(name) | !names.Contains(name)
				: !functionNames.Contains(name) & names.Add(name);
			
			if (!isFree)
			{
				_typePool.AddInstanceError(instance, formName.SourceLocation,
					$"'{name}' is declared more than once in '{instance.Name}'");
				
				continue;
			}
			
			Add(CopyMember(form, name, binding, instance), form is FieldSymbol field
				? _typePool.Substitute(_signatures.GetFormType(field), binding.Substitution)
				: null);
			
			continue;
			
			void Add(Symbol member, TypeSymbol? type) =>
				copies.Add(new(member, type, definition.Node.FormSlots[node], binding.Items));
		}
		
		var generated = copies.Select(static copy => copy.Member).ToList();
		ReportSameConstructors(instance, generated.OfType<FunctionSymbol>());
		ReportFunctionConflicts(instance, definition.Methods, generated.OfType<MethodSymbol>(), map);
		return copies;
	}
	
	private void ReportSameConstructors(TypeSymbol instance, IEnumerable<FunctionSymbol> constructors)
	{
		var seen = new List<FunctionSignature>();
		foreach (var constructor in constructors.Where(static function => function.Kind == FunctionKind.Constructor))
		{
			var signature = _typePool.GetSignature(constructor).Signature;
			if (seen.Any(other => SignatureCollector.HasSameParameters(other, signature)))
				_typePool.AddInstanceError(instance, Templates.FormNames[constructor.Syntax]
						.SourceLocation, $"'{instance.Name}.new' is declared more than once with the same signature");
			
			seen.Add(signature);
		}
	}
	
	private void ReportFunctionConflicts(TypeSymbol instance, IEnumerable<MethodSymbol> written,
		IEnumerable<MethodSymbol> copies, Dictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var seen = written.Select(method => (method.Name, Signature: SubstituteSignature(method))).ToList();
		foreach (var copy in copies)
		{
			var signature = SubstituteSignature(copy);
			var others = seen.Where(other => other.Name == copy.Name).Select(static other => other.Signature).ToList();
			if (others.Count > 0 && _signatures.DescribeConflict(copy.Name, signature, others,
				    copy.Function.Kind == FunctionKind.Method) is { } conflict)
				_typePool.AddInstanceError(instance, Templates.FormNames[copy.Function.Syntax].SourceLocation,
					conflict);
			
			seen.Add((copy.Name, signature));
		}
		
		FunctionSignature SubstituteSignature(MethodSymbol method) =>
			_typePool.SubstituteSignature(_typePool.GetSignature(method.Function).Signature, map);
	}
	
	private Symbol CopyMember(Symbol form, string name, TemplateBinding binding, TypeSymbol owner) => form switch
	{
		FieldSymbol field => new FieldSymbol(name, field.Node, field.IsMutable) { Copy = binding },
		FunctionSymbol function => new MethodSymbol(name, CopyFunction(function, name, binding)),
		PropertySymbol property => CopyProperty(property, name, binding, owner),
		GlobalSymbol global => new GlobalSymbol(global.Syntax, global.Visibility, name)
		{
			Definition = global,
			Copy = binding,
			Impl = global.Impl,
			Trait = global.Trait
		},
		_ => throw new InvalidOperationException()
	};
	
	private PropertySymbol CopyProperty(PropertySymbol form, string name, TemplateBinding binding, TypeSymbol owner)
	{
		var getter = form.Getter is FunctionAccessor { Function: var get } ? CopyFunction(get, name, binding) : null;
		var setter = form.Setter is FunctionAccessor { Function: var set } ? CopyFunction(set, name, binding) : null;
		var copy = new PropertySymbol(name)
		{
			Node = form.Node,
			Copy = binding,
			Visibility = form.Visibility,
			ContainingType = owner,
			Getter = getter is null ? form.Getter : new FunctionAccessor(getter),
			Setter = setter is null ? form.Setter : new FunctionAccessor(setter)
		};
		
		foreach (var accessor in new[] { getter, setter }.OfType<FunctionSymbol>())
			accessor.Property = copy;
		
		return copy;
	}
	
	private FunctionSymbol CopyFunction(FunctionSymbol form, string name, TemplateBinding binding)
	{
		var copy = new FunctionSymbol(name, form.Syntax, form.Visibility, form.ContainingFunction, form.Parameters,
			form.Kind)
		{
			DeclaredName = name,
			Form = form,
			Copy = TemplateScope.Of(binding),
			Trait = form.Trait,
			Impl = form.Impl,
			TypeParameters = form.TypeParameters,
			DeclaredTypeParameters = form.DeclaredTypeParameters,
			QualifiedName = form.QualifiedName
		};
		
		_signatures.RegisterCopy(copy, binding.Substitution);
		return copy;
	}
	
	public MemberCopies ExpandImpl(ImplSymbol impl, NamedTypeSymbol type)
	{
		var context = _signatures.MemberContexts[impl.Node];
		if (_typePool.BindBlock(impl, type.TypeArguments) is not { } arguments ||
		    arguments.Length != impl.TypeParameters.Length)
			return MemberCopies.Empty;
		
		var map = TypePool.CreateMap(impl.TypeParameters, arguments);
		
		var copies = new MemberCopies([], [], [], []);
		var traits = impl.Traits.Select(trait => (TraitType)_typePool.Substitute(trait, map)).ToList();
		var names = impl.Constants.Select(static constant => constant.Name)
			.Concat(impl.Properties.Select(static property => property.Name))
			.ToHashSet();
		
		var instance = new TemplateBinding(_typePool, map)
		{
			Siblings = () => TypePool.GetCopies(_typePool.ExpandImpl(impl, type))
		};
		
		foreach (var (form, binding) in BindForms(impl.Node.Forms, static form => form.SourceLocation, context,
			         instance))
			CopyImplForm(form, context with { Template = TemplateScope.Of(binding) }, binding, type, traits, names,
				copies);
		
		ReportSameConstructors(type, copies.Constructors);
		ReportFunctionConflicts(type, impl.Functions, copies.Functions, map);
		return copies;
	}
	
	private void CopyImplForm(IDeclarationNode node, ResolutionContext context, TemplateBinding binding,
		TypeSymbol type, List<TraitType> traits, HashSet<string> names, MemberCopies copies)
	{
		var form = _symbolTable.DeclarationSymbols[node];
		if (form is FunctionSymbol { Kind: FunctionKind.Constructor } constructor)
		{
			copies.Constructors.Add(CopyFunction(constructor, constructor.Name, binding));
			return;
		}
		
		var formName = Templates.FormNames[node];
		if (ComputeName(formName, context) is not { } name)
			return;
		
		if (traits.Count > 0 && !traits.Any(trait => GetTraitMemberNames(trait, form).Contains(name)))
			_typePool.AddInstanceError(type, formName.SourceLocation,
				$"'{name}' isn't a member of {string.Join(" or ", traits.Select(static t => $"'{t.Name}'"))}");
		
		if (form is not FunctionSymbol && !names.Add(name))
		{
			_typePool.AddInstanceError(type, formName.SourceLocation,
				$"'{name}' is declared more than once in '{type.Name}'");
			
			return;
		}
		
		copies.Add(CopyMember(form, name, binding, type));
	}
	
	private IEnumerable<string> GetTraitMemberNames(TraitType trait, Symbol form) => form switch
	{
		PropertySymbol => trait.Trait.Properties.Concat(_typePool.ExpandTrait(trait).Properties)
			.Select(static property => property.Name),
		GlobalSymbol => trait.Trait.Constants.Concat(_typePool.ExpandTrait(trait).Constants)
			.Select(static constant => constant.Name),
		_ => trait.Trait.Functions.Concat(_typePool.ExpandTrait(trait).Functions)
			.Select(static method => method.Name)
	};
	
	private readonly HashSet<TypeSymbol> _checkedInstances = [];
	
	private void CheckInstanceRequirements(TypeSymbol type)
	{
		if (type is not NamedTypeSymbol { IsGenericInstance: true } || !_checkedInstances.Add(type))
			return;
		
		var conformances = _typePool.FindConformances(type)
			.Where(static conformance => conformance.Deferred.Count > 0 || !conformance.Trait.Node.Forms.IsEmpty);
		
		_typePool.CheckCopyAttributes(type);
		foreach (var conformance in conformances)
		{
			var trait = _typePool.GetConformanceTrait(conformance, type);
			var unmet = _typePool.FindUnmetRequirements(type, conformance)
				.DistinctBy(static entry => entry.Requirement is FunctionSymbol { Property: { } property }
					? property
					: entry.Requirement);
			
			foreach (var (name, _) in unmet)
				_typePool.AddInstanceError(type, conformance.Location,
					$"'{DiagnosticReporter.DescribeType(type)}' needs '{trait.Name}.{name}'");
		}
	}
	
	private void ExpandImpls(TypeSymbol type)
	{
		if (type is not NamedTypeSymbol { IsGenericInstance: true } named)
			return;
		
		_ = named.Listed;
		var impls = _typePool.Conformances
			.Select(static conformance => (conformance.Impl, conformance.Target))
			.Concat(_typePool.MemberBlocks.Select(static block => (Impl: (ImplSymbol?)block.Impl, block.Target)))
			.Where(entry => entry.Target is NamedTypeSymbol target && target.Definition == named.Definition)
			.Select(static entry => entry.Impl)
			.OfType<ImplSymbol>()
			.Distinct();
		
		foreach (var impl in impls)
			_typePool.ExpandImpl(impl, type);
	}
	
	public IReadOnlyList<CaseCopy> ExpandEnumInstance(EnumSymbol instance)
	{
		var definition = (EnumSymbol)instance.Definition;
		var context = _signatures.MemberContexts[definition.Node];
		var names = instance.Cases.Select(static enumCase => enumCase.Name).ToHashSet();
		var copies = new List<CaseCopy>();
		var instanceBinding = new TemplateBinding(_typePool,
			TypePool.CreateMap(definition.TypeParameters, instance.TypeArguments)) { Instance = instance };
		
		var matchedType = definition.IsMatch
			? _typePool.Substitute(_typePool.GetMatchedType(definition), instanceBinding.Substitution)
			: null;
		
		foreach (var (node, binding) in BindForms(definition.CaseForms.Select(static form => form.Node),
			         static node => node.Identifier.SourceLocation, context, instanceBinding))
		{
			var form = definition.CaseForms.First(form => form.Node == node);
			var copyContext = context with { Template = TemplateScope.Of(binding) };
			if (ComputeName(Templates.FormNames[form.Node], copyContext) is not { } name)
				continue;
			
			if (!names.Add(name))
			{
				_typePool.AddInstanceError(instance, Templates.FormNames[form.Node].SourceLocation,
					$"Case '{name}' is declared more than once in '{instance.Name}'");
				
				continue;
			}
			
			var copy = new EnumCaseSymbol(form.Node, definition.Cases.Length + copies.Count,
				form.Fields.Select(static field => new FieldSymbol(field.Name, field.Node, field.IsMutable)), name)
			{
				Type = instance,
				Copy = binding
			};
			
			copies.Add(matchedType is null
				? new(copy, [
					.._signatures.GetFormTypes(definition, form)
						.Select(type => _typePool.Substitute(type, binding.Substitution))
				], [], binding.Items)
				: new(copy, [..form.Fields.Select(_ => matchedType)],
					EvaluateMatchCopy(instance, form, name, matchedType, binding), binding.Items));
		}
		
		if (instance.Cases.IsEmpty && copies.Count == 0)
			_typePool.AddInstanceError(instance, definition.Node.Identifier.SourceLocation,
				$"'{instance.Name}' needs at least one case");
		
		if (matchedType is not null)
			foreach (var message in _signatures.CheckMatchInstance(instance, matchedType,
			         [
				         ..definition.Cases.Select(enumCase => _typePool.GetMatchValues(definition, enumCase)),
				         ..copies.Select(static copy => copy.Values)
			         ]))
				_typePool.AddInstanceError(instance, definition.Node.Identifier.SourceLocation, message);
		
		return copies;
	}
	
	private ImmutableArray<BigInteger> EvaluateMatchCopy(EnumSymbol instance, EnumCaseSymbol form, string name,
		TypeSymbol matchedType, TemplateBinding binding)
	{
		var errors = new List<string>();
		var values = _signatures.EvaluateMatchCopy(form, name, matchedType, binding, errors);
		foreach (var error in errors)
			_typePool.AddInstanceError(instance, Templates.FormNames[form.Node].SourceLocation, error);
		
		return values;
	}
	
	public IReadOnlyList<TraitType> ExpandRequirements(TraitType trait)
	{
		var context = _signatures.MemberContexts[trait.Trait.Node];
		var required = new List<TraitType>();
		var instance = new TemplateBinding(_typePool, TypePool.CreateMap(trait.Trait.TypeParameters, trait.Arguments));
		foreach (var (form, binding) in BindForms(trait.Trait.Node.RequirementForms,
			         static form => form.SourceLocation, context, instance))
		{
			var copyContext = context with
			{
				Template = TemplateScope.Of(binding),
				TraitSelf = trait.Trait.Self,
				TraitPlace = CompletionPlace.Requirement
			};
			
			if (copyContext.ResolveTraitReference(form) is TraitType resolved)
				required.Add((TraitType)_typePool.Substitute(resolved, binding.Substitution));
		}
		
		return required;
	}
	
	public MemberCopies ExpandTrait(TraitType trait)
	{
		var context = _signatures.MemberContexts[trait.Trait.Node];
		var copies = new MemberCopies([], [], [], []);
		var instance = new TemplateBinding(_typePool, TypePool.CreateMap(trait.Trait.TypeParameters, trait.Arguments))
		{
			Siblings = () => TypePool.GetCopies(_typePool.ExpandTrait(trait))
		};
		
		var forms = trait.Trait.Node.Forms;
		foreach (var (form, binding) in BindForms(forms, static form => form.SourceLocation, context, instance))
		{
			if (ComputeName(Templates.FormNames[form], context with { Template = TemplateScope.Of(binding) }) is
			    { } name)
				copies.Add(CopyMember(_symbolTable.DeclarationSymbols[form], name, binding, trait.Trait.Self));
		}
		
		return copies;
	}
	
	private IEnumerable<(TForm Form, TemplateBinding Binding)> BindForms<TForm>(IEnumerable<TForm> forms,
		Func<TForm, SourceLocation> locate, ResolutionContext context, TemplateBinding instance)
		where TForm : notnull => forms
		.SelectMany(form => BindForm(Templates.Choices[form], 0, context, instance, [])
			.Select(copy => (Form: form, copy.Binding, Place: copy.Place.Add(locate(form).Range.Start))))
		.OrderBy(static copy => copy.Place, _placeOrder)
		.Select(static copy => (copy.Form, copy.Binding));
	
	private static readonly Comparer<ImmutableArray<int>> _placeOrder =
		Comparer<ImmutableArray<int>>.Create(static (x, y) => x.AsSpan().SequenceCompareTo(y.AsSpan()));
	
	private IEnumerable<(TemplateBinding Binding, ImmutableArray<int> Place)> BindForm(
		ImmutableArray<TemplateChoice> choices, int index, ResolutionContext context, TemplateBinding binding,
		ImmutableArray<int> place)
	{
		if (index == choices.Length)
		{
			yield return (binding, place);
			yield break;
		}
		
		var (identity, key, _) = choices[index];
		var start = identity.SourceLocation.Range.Start;
		if (identity.Binding is not { } name)
		{
			if (EvaluateCondition(identity, context, binding) is not { } holds || holds == identity.IsElse)
				yield break;
			
			var held = BindCondition(GetTemplateCondition(identity, context, binding), binding, holds);
			foreach (var copy in BindForm(choices, index + 1, context, WithLocals(held, choices[..(index + 1)]),
				         [..place, start, 0]))
				yield return copy;
			
			yield break;
		}
		
		if (GetTemplateLoop(identity, context, binding) is not { } loop)
			yield break;
		
		foreach (var item in FindTemplateItems(identity, loop, binding)
			         .Where(item => key is null || Equals(GetItemKey(item), key)))
		{
			var bound = binding.With(name.Text, GetTemplateName(loop, name), loop, item,
				GetTemplateIndex(loop, identity, context));
			
			foreach (var copy in BindForm(choices, index + 1, context, WithLocals(bound, choices[..(index + 1)]),
				         [..place, start, item.Index]))
				yield return copy;
		}
	}
}