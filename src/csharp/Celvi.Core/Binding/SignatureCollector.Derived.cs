using System.Collections.Immutable;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector
{
	private void DeclareDerivedParameters(Batch batch)
	{
		var symbols = GetSymbols(batch).ToList();
		var removed = new HashSet<TypeParameterSymbol>();
		foreach (var symbol in symbols)
		{
			var candidates = GetOwnParameters(symbol).Where(static parameter => parameter.IsImplicit).ToList();
			var declared = symbol is FunctionSymbol { Impl: { } impl } ? impl : symbol;
			if (candidates.Count > 0)
				removed.UnionWith(FindReferences(candidates, _declarations[declared].Context));
		}
		
		if (removed.Count > 0)
			RemoveParameters(symbols, removed);
		
		foreach (var symbol in symbols.Where(static symbol => symbol is not FunctionSymbol { Impl: not null }))
			GroupParameters(GetOwnParameters(symbol));
	}
	
	private void GroupParameters(ImmutableArray<TypeParameterSymbol> parameters) =>
		GroupParameters(parameters, [..parameters.Where(static parameter => parameter.IsDerived)]);
	
	private void GroupParameters(ImmutableArray<TypeParameterSymbol> parameters,
		ImmutableArray<TypeParameterSymbol> derived, TypeSymbol? target = null)
	{
		if (derived.IsEmpty && target is null)
			return;
		
		_typePool.SetParameterGroup(new(parameters, derived, target));
		_openParameters.UnionWith(derived);
	}
	
	private void RemoveParameters(List<Symbol> symbols, HashSet<TypeParameterSymbol> removed)
	{
		foreach (var symbol in symbols)
		{
			switch (symbol)
			{
				case FunctionSymbol function:
					function.TypeParameters = [..function.TypeParameters.Where(p => !removed.Contains(p))];
					function.DeclaredTypeParameters =
						[..function.DeclaredTypeParameters.Where(p => !removed.Contains(p))];
					
					break;
				
				case NamedTypeSymbol type:
					type.RemoveTypeParameters(removed);
					break;
				
				case TraitSymbol trait:
					trait.TypeParameters = [..trait.TypeParameters.Where(p => !removed.Contains(p))];
					break;
			}
		}
		
		foreach (var function in symbols.OfType<FunctionSymbol>())
		{
			if (_declarations.TryGetValue(function, out var declaration) &&
			    !declaration.Context.TypeParameters.IsDefault)
				_declarations[function] = declaration with
				{
					Context = declaration.Context with { TypeParameters = function.DeclaredTypeParameters }
				};
		}
	}
	
	public IEnumerable<Token> GetDerivedParameterNames(IDeclarationNode node) =>
		_symbolTable.DeclarationSymbols.GetValueOrDefault(node) is { } symbol
			? GetOwnParameters(symbol)
				.Where(static parameter => parameter.IsDerived)
				.Select(static parameter => parameter.Definition)
				.OfType<Token>()
			: [];
	
	private static ImmutableArray<TypeParameterSymbol> GetOwnParameters(Symbol symbol) => symbol switch
	{
		FunctionSymbol function => function.DeclaredTypeParameters,
		NamedTypeSymbol type => type.TypeParameters,
		TraitSymbol trait => trait.TypeParameters,
		_ => []
	};
	
	private static IEnumerable<TypeParameterSymbol> FindReferences(List<TypeParameterSymbol> candidates,
		ResolutionContext context)
	{
		var outer = context with
		{
			TypeParameters = context.TypeParameters.IsDefault
				? context.TypeParameters
				: [..context.TypeParameters.Where(static parameter => !parameter.IsImplicit)]
		};
		
		return candidates.Where(candidate => outer.Resolve(candidate.Name) is not null);
	}
	
	private static bool OmitsDerived(ImmutableArray<TypeParameterSymbol> parameters, int written) =>
		written < parameters.Length && parameters.Skip(written).All(static parameter => parameter.IsDerived);
	
	private static bool CanTake(ImmutableArray<TypeParameterSymbol> parameters, int written) =>
		parameters.Length == written || OmitsDerived(parameters, written);
	
	private ImmutableArray<TypeSymbol>? CompleteTargetArguments(NamedTypeSymbol target,
		IReadOnlyList<TypeSymbol> arguments, SourceLocation location)
	{
		if (_typePool.CompleteArguments(target.TypeParameters, arguments, null, out var uninferred) is { } completed)
			return completed;
		
		var map = _typePool.MapKnownArguments(target.TypeParameters, arguments);
		foreach (var omitted in target.TypeParameters.Where(parameter => !map.ContainsKey(parameter)).ToList())
		{
			if (IsNamedByParameter(omitted, map))
				map.Add(omitted, new TypeParameterSymbol(omitted.Name, []) { IsDerived = true, IsOmitted = true });
		}
		
		if (map.Count == target.TypeParameters.Length)
			return [..target.TypeParameters.Select(parameter => map[parameter])];
		
		for (var i = 0; i < arguments.Count; i++)
		{
			if (_typePool.FindConstraintViolation(target.TypeParameters[i], arguments[i], map) is { } violation)
			{
				Diagnostics.Add(violation.At(location));
				return null;
			}
		}
		
		var missing = uninferred ?? target.TypeParameters[arguments.Count];
		Diagnostics.Add(new(DiagnosticSeverity.Error, location, $"Cannot infer '{missing.Name}' for '{target.Name}'"));
		return null;
	}
	
	private bool IsNamedByParameter(TypeParameterSymbol omitted,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) => map
		.Where(static entry => entry.Value is TypeParameterSymbol)
		.SelectMany(entry => _typePool.GetDeclaredBounds(entry.Key))
		.SelectMany(TypePool.FindTypeParameters)
		.Contains(omitted);
	
	private bool CompleteDerivedTarget(ImplSymbol impl, NamedTypeSymbol target, SourceLocation location)
	{
		if (CompleteTargetArguments(target, impl.TargetArguments, location) is not { } completed)
			return false;
		
		var written = impl.TargetArguments.Length;
		var bound = completed.Skip(written).OfType<TypeParameterSymbol>()
			.Where(parameter => parameter.IsOmitted || impl.FreeParameters.Contains(parameter))
			.ToOrderedSet();
		
		impl.TargetArguments = completed;
		impl.TypeParameters = impl.TypeParameters.InsertRange(written, completed.Skip(written).Select((argument, i) =>
			argument is TypeParameterSymbol parameter && bound.Contains(parameter)
				? parameter
				: new TypeParameterSymbol(target.TypeParameters[written + i].Name, []) { IsDerived = true }));
		
		UpdateBlockParameters(impl, bound);
		return true;
	}
	
	private static void BindTargetFreeParameters(ImplSymbol impl, ImmutableArray<TypeParameterSymbol> bound)
	{
		if (bound.IsEmpty)
			return;
		
		impl.TypeParameters = impl.TypeParameters.AddRange(bound);
		UpdateBlockParameters(impl, [..bound]);
	}
	
	private static void UpdateBlockParameters(ImplSymbol impl, OrderedSet<TypeParameterSymbol> bound)
	{
		foreach (var constructor in impl.Written.Constructors)
			constructor.TypeParameters = impl.TypeParameters;
		
		impl.FreeParameters = [..impl.FreeParameters.Where(parameter => !bound.Contains(parameter))];
		impl.TargetFreeParameters = [..impl.TargetFreeParameters, ..bound];
		ImmutableArray<TypeParameterSymbol> outer = impl.Node.Traits.IsEmpty
			? impl.TypeParameters
			: [..impl.TypeParameters, ..impl.FreeParameters];
		
		foreach (var function in GetBlockFunctions(impl))
		{
			function.DeclaredTypeParameters = [..function.DeclaredTypeParameters.Where(p => !bound.Contains(p))];
			function.TypeParameters = [..outer, ..function.DeclaredTypeParameters];
		}
	}
	
	private void RegisterDerivedBounds(ImmutableArray<TypeParameterNode> nodes,
		ImmutableArray<TypeParameterSymbol> parameters, ResolutionContext context, Symbol? owner) =>
		RegisterBounds([..TypeParameterNode.CollectDeclared(nodes)],
			[..parameters.Where(static parameter => parameter is { IsDerived: true, IsImplicit: false })], context,
			owner);
}