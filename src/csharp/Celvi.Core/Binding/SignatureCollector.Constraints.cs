using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector
{
	private void RegisterConstraints(Batch batch)
	{
		using var frame = Own(batch.Owner);
		var symbol = _symbolTable.DeclarationSymbols[batch.Owner];
		if (batch.DeclaresOwner)
			RegisterConstraints(batch.Owner, symbol, _declarations[symbol].Context);
		
		if (symbol is not TraitSymbol trait ||
		    !trait.Node.RequirementTemplates.IsEmpty && bodies!.IsWaiting(trait.Node))
			return;
		
		var context = _declarations[symbol].Context with { ContainingType = trait.Self, Trait = trait };
		if (batch.Copy is not { } copy)
			RegisterRequiredTraits(trait, trait.Node, context);
		else
			RegisterRequirementForms(trait, copy.Traits, context, _typePool.AddOpenRequirement);
	}
	
	private void RegisterMemberConstraints(Batch batch)
	{
		using var frame = Own(batch.Owner);
		if (batch.Owner is not ImplNode)
			RegisterMemberBounds(batch.Members);
	}
	
	private void RegisterConstraints(IDeclarationNode declaration, Symbol symbol, ResolutionContext context)
	{
		switch (declaration)
		{
			case RecordNode record:
				RegisterBounds(record.TypeParameters, ((RecordSymbol)symbol).TypeParameters,
					context with { ContainingType = (RecordSymbol)symbol }, symbol);
				
				RegisterConformances((NamedTypeSymbol)symbol, record.Traits, record.ConstantTraits, context);
				break;
			
			case EnumNode enumNode:
				RegisterBounds(enumNode.TypeParameters, ((EnumSymbol)symbol).TypeParameters,
					context with { ContainingType = (EnumSymbol)symbol }, symbol);
				
				RegisterConformances((NamedTypeSymbol)symbol, enumNode.Traits, enumNode.ConstantTraits, context);
				break;
			
			case FunctionNode function:
				RegisterBounds(function.TypeParameters, ((FunctionSymbol)symbol).DeclaredTypeParameters, context,
					symbol);
				
				break;
			
			case TraitNode traitNode:
				var trait = (TraitSymbol)symbol;
				_typePool.SetBounds(trait.Self, [_typePool.GetTraitType(trait, [..trait.TypeParameters])]);
				RegisterBounds(traitNode.TypeParameters, trait.TypeParameters,
					context with { ContainingType = trait.Self, Trait = trait }, trait);
				
				break;
			
			case ImplNode implNode:
				RegisterImpl((ImplSymbol)symbol, implNode, context);
				break;
		}
	}
	
	private void RegisterTraitTag(Batch batch)
	{
		if (batch is not { DeclaresOwner: true, Owner: TraitNode { Requirements.EnumTag: { } tagNode } traitNode })
			return;
		
		using var frame = Own(traitNode);
		var trait = (TraitSymbol)_symbolTable.DeclarationSymbols[traitNode];
		var context = _declarations[trait].Context with { ContainingType = trait.Self, Trait = trait };
		if (_constraintLists.ResolveEnumTag(tagNode, context) is { } tag)
			_typePool.SetEnumTag(trait.Self, tag);
	}
	
	private void RegisterMemberBounds(IEnumerable<IDeclarationNode> members)
	{
		foreach (var member in members.OfType<FunctionNode>())
		{
			using var frame = Own(member);
			var function = (FunctionSymbol)_symbolTable.DeclarationSymbols[member];
			RegisterBounds(member.TypeParameters, function.DeclaredTypeParameters, _declarations[function].Context,
				function);
		}
	}
	
	private void RegisterBounds(ImmutableArray<TypeParameterNode> nodes, ImmutableArray<TypeParameterSymbol> parameters,
		ResolutionContext context, Symbol? owner = null)
	{
		for (var i = 0; i < nodes.Length && i < parameters.Length; i++)
		{
			if (nodes[i] is { Splice: { } group, SpliceIndex: >= 0 } &&
			    context.FindSplicedTypeParameters(group.Source) is { } sources)
				parameters[i].SplicedFrom = sources[nodes[i].SpliceIndex];
		}
		
		for (var i = 0; i < nodes.Length && i < parameters.Length; i++)
		{
			if (parameters[i].SplicedFrom is { } source)
			{
				var map = parameters.Where(static parameter => parameter.SplicedFrom is not null)
					.ToDictionary(static parameter => parameter.SplicedFrom!,
						static TypeSymbol (parameter) => parameter);
				
				parameters[i].ValueType = source.ValueType is { } sourceValue
					? _typePool.Substitute(sourceValue, map)
					: null;
				
				_typePool.CopyConstraints(source, parameters[i], map);
				continue;
			}
			
			if (nodes[i].ValueType is { } valueType)
				parameters[i].ValueType = ResolveValueType(valueType, context);
			
			_constraintLists.ReportConflicts(nodes[i]);
			var traits = RegisterConstraintList(nodes[i], parameters[i], context, owner);
			if (!traits.IsEmpty)
				_typePool.SetBounds(parameters[i], traits);
		}
		
		if (parameters.Length > nodes.Length)
			RegisterDerivedBounds(nodes, parameters, context, owner);
	}
	
	private ImmutableArray<TraitType> RegisterConstraintList(TypeParameterNode node, TypeParameterSymbol parameter,
		ResolutionContext context, Symbol? owner)
	{
		var deferring = context with
		{
			DeferConstraintCheck = DeferAlways,
			TraitSelf = parameter,
			TraitPlace = owner is TraitSymbol trait && trait.Self == parameter
				? CompletionPlace.Requirement
				: CompletionPlace.Constraint
		};
		
		var bounds = node.Traits.Select(trait =>
		{
			using var part = OwnPart(trait);
			return WithTemplate(deferring, trait).ResolveTraitReference(trait);
		}).ToList();
		
		_constraintLists.ReportRepeatedTraits(node.Traits, bounds, trait => OwnPart(trait));
		if (node.EnumTag is { } tagNode && !parameter.IsSelf &&
		    _constraintLists.ResolveEnumTag(tagNode, context) is { } tag)
			_typePool.SetEnumTag(parameter, tag);
		
		if (owner is not null)
			for (var j = 0; j < bounds.Count; j++)
				if (bounds[j] is { } bound)
					ReportHiddenType(node.Traits[j], bound, GetOwnerVisibility(owner, context), owner.Name);
		
		for (var j = 0; j < bounds.Count; j++)
		{
			if (bounds[j] is TraitType constant && IsConstantTrait(node.ConstantTraits, node.Traits[j]))
				_typePool.AddConstantBound(parameter, constant);
		}
		
		_constrainedParameters.Add((node, parameter, bounds, CurrentOwner));
		_openParameters.Add(parameter);
		ImmutableArray<TypeParameterSymbol> traitParameters = [..bounds.OfType<TypeParameterSymbol>().ToOrderedSet()];
		ImmutableArray<FunctionType> functions = [..bounds.OfType<FunctionType>().ToOrderedSet()];
		if (functions.Length > 1)
			foreach (var functionNode in node.Traits.Where((_, j) => bounds[j] is FunctionType))
				Diagnostics.Add(new(DiagnosticSeverity.Error, functionNode.SourceLocation,
					"Cannot require more than one function type"));
		else if (!functions.IsEmpty)
			_typePool.SetFunctionBounds(parameter, functions);
		
		if (!traitParameters.IsEmpty)
			_typePool.SetParameterBounds(parameter, traitParameters);
		
		if (!node.Constructors.IsEmpty)
			_pendingConstructorBounds.Add((node, parameter, context, owner, CurrentOwner));
		
		return [..bounds.OfType<TraitType>().ToOrderedSet()];
	}
	
	private void ResolveIncompleteHeaders(FileNode node)
	{
		foreach (var header in node.IncompleteHeaders)
		{
			using var frame = Own(new ErrorContainment.Owner(null, true));
			var fileContext = _fileContexts[node];
			var visible = fileContext.GetAllSymbols().Select(static symbol => symbol.Name).ToHashSet();
			var all = SymbolCollector.CreateAllTypeParameters(header.TypeParameters, header.Identifier.Text, [])
				.Where(parameter => !parameter.IsImplicit || !visible.Contains(parameter.Name))
				.ToImmutableArray();
			
			var parameters = all[..header.TypeParameters.Length];
			var context = fileContext with { TypeParameters = all };
			foreach (var derived in all[header.TypeParameters.Length..]
				         .Where(static parameter => !parameter.IsImplicit))
				RecordName?.Invoke(derived.Definition!.Value, derived);
			
			for (var i = 0; i < parameters.Length; i++)
			{
				var parameter = header.TypeParameters[i];
				RecordName?.Invoke(parameter.Identifier, parameters[i]);
				if (parameter.ValueType is { } valueType)
					context.ResolveType(valueType);
				
				var constraints = context with
				{
					DeferConstraintCheck = DeferAlways,
					TraitSelf = parameters[i],
					TraitPlace = CompletionPlace.Constraint
				};
				
				foreach (var trait in parameter.Traits)
					constraints.ResolveTraitReference(trait);
				
				foreach (var type in parameter.Constructors.SelectMany(static constructor => constructor.Types))
					context.ResolveType(type);
				
				if (parameter.DefaultType is { } defaultType)
					context.ResolveType(defaultType);
			}
		}
	}
	
	private TypeSymbol ResolveValueType(ITypeNode node, ResolutionContext context)
	{
		var type = context.ResolveType(node);
		if (type is IntegerType or InvalidType)
			return type;
		
		Diagnostics.Add(new(DiagnosticSeverity.Error, node.SourceLocation, "Value parameters need an integer type"));
		return NativeSymbols.Invalid;
	}
	
	private void RegisterRequiredTraits(TraitSymbol trait, TraitNode node, ResolutionContext context)
	{
		var requirements = node.Requirements;
		foreach (var keyword in requirements.Keywords.Where(static keyword => keyword.Type == TokenType.KeywordTrait))
			Diagnostics.Add(new(DiagnosticSeverity.Error, keyword.SourceLocation, "Cannot use 'trait' in 'req'"));
		
		_constraintLists.ReportKeywordConflicts(requirements.Keywords);
		_typePool.SetRequiredTraits(trait, RegisterConstraintList(requirements, trait.Self, context, trait));
		_openRequirements.Add(trait);
		RegisterRequirementForms(trait, node.RequirementForms, context);
	}
	
	private void RegisterRequirementForms(TraitSymbol trait, ImmutableArray<ITypeNode> forms,
		ResolutionContext context, Action<TraitSymbol, ITypeNode, TraitType>? add = null)
	{
		foreach (var form in forms)
		{
			using var part = OwnPart(form);
			if (WithTemplate(context with { TraitSelf = trait.Self, TraitPlace = CompletionPlace.Requirement }, form)
				    .ResolveTraitReference(form) is TraitType required)
				add?.Invoke(trait, form, required);
		}
	}
	
	private void ReportRedundantConstraints()
	{
		foreach (var (node, parameter, bounds, errorOwner) in _constrainedParameters)
		{
			using var frame = Own(errorOwner);
			var requirers = GetRequirers(node, parameter, bounds);
			var written = _typePool.GetWrittenConstraints(parameter);
			ReportRedundantKeywords(node, written, requirers);
			ReportRedundantConstructors(written, requirers);
			ReportRedundantBounds(node, bounds, requirers);
		}
	}
	
	private void ReportRedundantKeywords(TypeParameterNode node, ParameterConstraints written,
		ImmutableArray<Requirer> requirers)
	{
		foreach (var keyword in SymbolCollector.GetConstraintKeywords(node))
		{
			var tag = keyword.Type == TokenType.KeywordEnum ? written.EnumTag : null;
			if (requirers.FirstOrDefault(requirer => requirer.Constraints.Requires(keyword, tag)) is { } found)
				ReportRedundant(keyword.SourceLocation, keyword.Text, found);
		}
	}
	
	private void ReportRedundantConstructors(ParameterConstraints written, ImmutableArray<Requirer> requirers)
	{
		foreach (var constructor in written.Constructors)
		{
			var location = constructor.Symbol.Syntax.SourceLocation;
			if (requirers.FirstOrDefault(requirer => requirer.Constraints.Requires(constructor)) is { } found)
				ReportRedundant(location, location.GetText().ToString(), found);
		}
	}
	
	private void ReportRedundantBounds(TypeParameterNode node, IReadOnlyList<TypeSymbol?> bounds,
		ImmutableArray<Requirer> requirers)
	{
		for (var i = 0; i < bounds.Count; i++)
		{
			if (bounds[i] is not { } bound || bounds.Count(other => other == bound) > 1)
				continue;
			
			var written = node.Traits[i];
			var isConstant = IsConstantTrait(node.ConstantTraits, written);
			var others = requirers.Where(requirer => !ReferenceEquals(requirer.Trait, written));
			if (others.FirstOrDefault(other => other.Constraints.Requires(bound, isConstant)) is { } found)
				ReportRedundant(written.SourceLocation, bound.Name, found, !isConstant);
		}
	}
	
	private void ReportRedundant(SourceLocation location, string name, Requirer requirer, bool canRemove = true)
	{
		var fix = canRemove ? DiagnosticFix.RemoveRedundantBound(location) : null;
		Diagnostics.Add(new(DiagnosticSeverity.Hint, location, $"Redundant '{name}'")
		{
			Hints = [$"Required by '{requirer.Name}'"],
			Fixes = fix is null ? [] : [fix],
			Lint = Lints.Redundant
		});
	}
	
	private bool RequiresConstant(TraitType trait, TraitType required) =>
		_typePool.HasConstantBound(trait.Trait.Self, required.Trait);
	
	private bool Requires(TraitType trait, TraitType required, TypeSymbol self)
	{
		var visited = new HashSet<TraitType>();
		var pending = new Queue<TraitType>(_typePool.GetRequiredTraits(trait, self));
		while (pending.TryDequeue(out var current))
		{
			if (current == required)
				return true;
			
			if (!visited.Add(current))
				continue;
			
			foreach (var next in _typePool.GetRequiredTraits(current, self))
				pending.Enqueue(next);
		}
		
		return false;
	}
	
	private void ReportRedundantRequirements()
	{
		foreach (var (node, type) in _requiredFields)
		{
			using var frame = Own(node);
			if (!_typePool.HasDefaultPart(type))
				Diagnostics.Add(DiagnosticFix.Redundant(node.Modifiers
					.First(static modifier => modifier.Type == TokenType.KeywordReq).SourceLocation));
		}
	}
	
	private void ReportInheritedConflicts()
	{
		foreach (var (node, parameter, bounds, errorOwner) in _constrainedParameters)
		{
			using var frame = Own(errorOwner);
			var requirers = GetRequirers(node, parameter, bounds);
			if (requirers.IsEmpty)
				continue;
			
			ReportInheritedKeywordConflicts(node, requirers);
			ReportTagConflict(node, _typePool.GetWrittenConstraints(parameter).EnumTag, requirers);
			ReportFunctionConflict(node, bounds, requirers);
		}
	}
	
	private void ReportInheritedKeywordConflicts(TypeParameterNode node, ImmutableArray<Requirer> requirers)
	{
		var claims = node.Keywords
			.Select(static keyword => new Claim(keyword.Type.Representation, keyword.SourceLocation, null))
			.ToList();
		
		foreach (var requirer in requirers)
			claims.AddRange(requirer.Constraints.Keywords.Select(keyword => requirer.Claims(keyword.Representation)));
		
		var drops = claims.Where(static claim => claim.Constraint == TokenType.KeywordDrop.Representation).ToList();
		if (drops.Count == 0)
			return;
		
		foreach (var copying in ConstraintLists.CopyingConstraints)
		{
			var copies = claims.Where(claim => claim.Constraint == copying.Representation).ToList();
			if (copies.Count > 0)
				ReportConflict([..copies, ..drops], $"Cannot combine '{copying.Representation}' and 'drop'");
		}
	}
	
	private void ReportTagConflict(TypeParameterNode node, TypeSymbol? written, ImmutableArray<Requirer> requirers)
	{
		var claims = requirers
			.Where(static requirer => requirer is { Trait: not null, Constraints.EnumTag: IntegerType })
			.Select(static requirer => requirer.Claims(TypePool.DescribeEnumRequirement(requirer.Constraints.EnumTag)))
			.ToList();
		
		if (written is IntegerType)
		{
			var keyword = node.Keywords.First(static keyword => keyword.Type == TokenType.KeywordEnum);
			claims.Add(new(TypePool.DescribeEnumRequirement(written), keyword.SourceLocation, null));
		}
		
		if (claims.Select(static claim => claim.Constraint).Distinct().ToList() is [var first, var second, ..])
			ReportConflict(claims, $"Cannot combine '{first}' and '{second}'");
	}
	
	private void ReportFunctionConflict(TypeParameterNode node, IReadOnlyList<TypeSymbol?> bounds,
		ImmutableArray<Requirer> requirers)
	{
		var claims = new List<Claim>();
		foreach (var requirer in requirers)
		{
			var functions = requirer.Constraints.Functions
				.Where(static function => !TypePool.ContainsTypeParameters(function));
			
			claims.AddRange(functions.Select(function => requirer.Claims(function.Name)));
		}
		
		for (var i = 0; i < bounds.Count; i++)
		{
			if (bounds[i] is FunctionType function && !TypePool.ContainsTypeParameters(function))
				claims.Add(new(function.Name, node.Traits[i].SourceLocation, null));
		}
		
		if (claims.Select(static claim => claim.Constraint).Distinct().Count() > 1)
			ReportConflict(claims, "Cannot require more than one function type");
	}
	
	private void ReportConflict(IReadOnlyList<Claim> claims, string message)
	{
		var required = claims.Where(static claim => claim.RequiredBy is not null).ToList();
		if (required.Count == 0 || claims.Select(static claim => claim.Location).Distinct().Count() < 2)
			return;
		
		foreach (var claim in claims)
		{
			if (claim.Location is not { } location)
				continue;
			
			var reasons = required.Where(other => other == claim || other.Location is null);
			Diagnostics.Add(new(DiagnosticSeverity.Error, location, message)
			{
				Hints = [..reasons.Select(static reason => $"'{reason.RequiredBy}' requires '{reason.Constraint}'")]
			});
		}
	}
	
	private ImmutableArray<Requirer> GetRequirers(TypeParameterNode node, TypeParameterSymbol parameter,
		IReadOnlyList<TypeSymbol?> bounds)
	{
		var requirers = new List<Requirer>();
		if (_typePool.FindTargetPlace(parameter) is { } place)
			requirers.Add(new(place.Type.Name, _typePool.GetTargetRequirements(place)));
		
		for (var i = 0; i < bounds.Count; i++)
		{
			if (bounds[i] is not TraitType trait)
				continue;
			
			var isConstant = IsConstantTrait(node.ConstantTraits, node.Traits[i]);
			requirers.Add(new(trait.Name, _typePool.GetRequirements(trait, isConstant, parameter), node.Traits[i]));
		}
		
		return [..requirers];
	}
	
	private void ReportRequirementCycles()
	{
		var added = _openRequirements.ToList();
		_openRequirements.Clear();
		foreach (var trait in added.Where(RequiresItself).ToList())
		{
			using var frame = Own(trait);
			Diagnostics.Add(new(DiagnosticSeverity.Error, trait.Node.Identifier.SourceLocation,
				$"'{trait.Name}' requires itself"));
			
			_typePool.SetRequiredTraits(trait, []);
		}
	}
	
	private bool RequiresItself(TraitSymbol trait)
	{
		var visited = new HashSet<TraitSymbol>();
		var pending = new Stack<TraitType>(_typePool.GetRequiredTraits(trait));
		while (pending.TryPop(out var current))
		{
			if (current.Trait == trait)
				return true;
			
			if (!visited.Add(current.Trait))
				continue;
			
			foreach (var required in _typePool.GetRequiredTraits(current.Trait))
				pending.Push(required);
		}
		
		return false;
	}
	
	private void RegisterConstructorBounds()
	{
		var pending = _pendingConstructorBounds.ToList();
		_pendingConstructorBounds.Clear();
		foreach (var (node, parameter, context, owner, errorOwner) in pending)
		{
			using var frame = Own(errorOwner);
			var deferring = context with { DeferConstraintCheck = DeferAlways };
			var constructors = node.Constructors
				.Select(constructor => _constraintLists.CollectConstructorBound(constructor, parameter, deferring))
				.ToList();
			
			if (owner is not null)
				for (var i = 0; i < constructors.Count; i++)
				{
					var types = node.Constructors[i].Types;
					var parameterTypes = constructors[i].Signature.ParameterTypes;
					for (var j = 0; j < types.Length && j + 1 < parameterTypes.Length; j++)
						ReportHiddenType(types[j], parameterTypes[j + 1], GetOwnerVisibility(owner, context),
							owner.Name);
				}
			
			_constraintLists.ReportRepeatedConstructors(node.Constructors, constructors);
			_typePool.SetConstructorBounds(parameter,
				[..constructors.Where(static constructor => constructor.Signature.ParameterTypes.Length > 1)]);
		}
	}
	
	private bool DeferAlways(ConstraintCheck check)
	{
		_deferredChecks.Add((check, CurrentOwner));
		return true;
	}
}