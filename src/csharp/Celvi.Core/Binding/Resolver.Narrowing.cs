using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private static IEnumerable<(IResolvedExpressionNode Test, bool Holds)> FindKnownTests(
		IResolvedExpressionNode condition, bool holds) => condition switch
	{
		ResolvedBinaryOpExpressionNode { Operation: NativeImpl { Op: var op } } node
			when op == (holds ? TokenType.OpAmpersandAmpersand : TokenType.OpBarBar) =>
			FindKnownTests(node.Left, holds).Concat(FindKnownTests(node.Right, holds)),
		ResolvedUnaryOpExpressionNode { Operation: NativeImpl { Op: TokenType.OpBang } } node =>
			FindKnownTests(node.Operand, !holds),
		ResolvedIsExpressionNode { Pattern.PairLoop.Pairing: { } pairing } when holds =>
			[(condition, true), ..pairing.Facts],
		_ => [(condition, holds)]
	};
	
	private static IEnumerable<IResolvedExpressionNode> FindHeldTests(IResolvedExpressionNode condition, bool holds) =>
		FindKnownTests(condition, holds).Where(static known => known.Holds).Select(static known => known.Test);
	
	private static bool IsReadOnlyTest((IResolvedExpressionNode Test, bool Holds) known) =>
		known is { Holds: false, Test: ResolvedMetadataExpressionNode { Kind: MetadataKind.MethodIsMut } };
	
	private static bool IsTypeArgumentTest((IResolvedExpressionNode Test, bool Holds) known) =>
		known is { Holds: false, Test: ResolvedMetadataExpressionNode { Kind: MetadataKind.ArgumentIsValue } };
	
	private static bool NarrowsType(ResolvedMetadataExpressionNode test) => test switch
	{
		{ Kind: not MetadataKind.ConstraintTest } or { Tested: not TypeParameterSymbol } => false,
		{ Tested: TypeParameterSymbol { Origin: { } origin }, Loop: var loop } => loop is null ||
			origin == loop.ItemType,
		_ => test is { Loop: not null, Described: null }
	};
	
	private static IEnumerable<(TypeParameterSymbol Origin, TypeSymbol Narrowed)> FindSameTypes(
		List<IResolvedExpressionNode> tests) => tests.OfType<ResolvedMetadataExpressionNode>()
		.Select(static test => test switch
		{
			{
					Kind: MetadataKind.SameType, Described: TypeParameterSymbol { IsValue: false } first,
					Tested: { } second
				} =>
				(first, second),
			{
					Kind: MetadataKind.SameType, Described: { } first,
					Tested: TypeParameterSymbol { IsValue: false } second
				} =>
				(second, first),
			_ => ((TypeParameterSymbol, TypeSymbol)?)null
		})
		.OfType<(TypeParameterSymbol, TypeSymbol)>()
		.Concat(FindPairLoops(tests)
			.Where(static loop => loop.Pairing!.Type is not null)
			.Select(static loop => (loop.ItemType, loop.Pairing!.Type!)));
	
	private static IEnumerable<MetadataLoop> FindPairLoops(IEnumerable<IResolvedExpressionNode> tests) =>
		tests.OfType<ResolvedIsExpressionNode>().Select(static test => test.Pattern.PairLoop).OfType<MetadataLoop>();
	
	private IEnumerable<(TypeSymbol Type, TypeParameterSymbol Trait)> FindConformances(
		IEnumerable<IResolvedExpressionNode> tests) => tests.OfType<ResolvedMetadataExpressionNode>()
		.Where(static test => test is
		{
			Kind: MetadataKind.ConstraintTest, Loop: null, Described: not (null or TypeParameterSymbol),
			Tested: TypeParameterSymbol
		})
		.SelectMany(test => _typePool.GetParameterBounds((TypeParameterSymbol)test.Tested!)
			.Select(bound => (test.Described!, bound)));
	
	private static TypeParameterSymbol NarrowedOrigin(ResolvedMetadataExpressionNode test) =>
		((TypeParameterSymbol)test.Tested!).Origin ?? test.Loop!.ItemType;
	
	private static IEnumerable<LocalVariableSymbol> GetBindings(IResolvedExpressionNode condition, bool holds) =>
		FindHeldTests(condition, holds).SelectMany(static test => test switch
		{
			ResolvedIsExpressionNode node => node.Pattern.AllBindings,
			ResolvedInvalidExpressionNode node => node.Bindings,
			_ => []
		});
	
	private static IEnumerable<LocalVariableSymbol> GetTrueBindings(IResolvedExpressionNode condition) =>
		GetBindings(condition, true);
	
	private static bool Narrows(IResolvedExpressionNode test) =>
		test is ResolvedIsExpressionNode { Pattern.TraitLoop: not null } or
			ResolvedIsExpressionNode { Pattern.CaseLoop: not null } or
			ResolvedMetadataExpressionNode
			{
				Kind: MetadataKind.FieldIsWritable or MetadataKind.CaseHasDefault or MetadataKind.ArgumentIsValue
				or MetadataKind.FunctionHasResult
			} or
			ResolvedMetadataExpressionNode { Kind: MetadataKind.ConstraintTest, Loop: not null } or
			ResolvedMetadataExpressionNode
			{
				Kind: MetadataKind.ConstraintTest, Tested: TypeParameterSymbol { Origin: not null }
			} ||
		!GetDeclaredTypes(test).IsEmpty ||
		GetBindings(test, true).Any();
	
	private static ImmutableArray<TypeParameterSymbol> GetDeclaredTypes(IResolvedExpressionNode test) => test switch
	{
		ResolvedIsExpressionNode node => node.Pattern.DeclaredTypes,
		ResolvedMetadataExpressionNode node => node.DeclaredTypes,
		_ => []
	};
	
	private static IEnumerable<MetadataLoop> FindMetadataTests(List<IResolvedExpressionNode> tests,
		MetadataKind kind) => tests.OfType<ResolvedMetadataExpressionNode>()
		.Where(test => test.Kind == kind)
		.Select(static test => test.Loop!);
	
	private T WithNarrowings<T>(IResolvedExpressionNode? condition, bool holds, Func<T> resolve)
	{
		if (condition is null)
			return resolve();
		
		var outerTests = heldTests;
		heldTests = new(condition, holds, outerTests);
		var tests = FindHeldTests(condition, holds).ToList();
		var narrowings = tests.OfType<ResolvedIsExpressionNode>()
			.Select(static test => test.Pattern)
			.Where(static pattern => pattern is { TraitLoop: not null, NarrowedType: not null })
			.Select(static pattern => (Loop: pattern.TraitLoop!, Narrowed: pattern.NarrowedType!))
			.Concat(tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(static test => test is { Kind: MetadataKind.ConstraintTest, Loop: not null, Described: null })
				.Select(static test => (Loop: test.Loop!, Narrowed: (TypeParameterSymbol)test.Tested!)))
			.ToList();
		
		var instantiations = tests.OfType<ResolvedMetadataExpressionNode>()
			.Where(static test => test is
			{
				Kind: MetadataKind.ConstraintTest, Loop: not null, Described: TypeParameterSymbol
			})
			.Select(static test => (StandIn: (TypeParameterSymbol)test.Described!,
				Narrowed: (TypeParameterSymbol)test.Tested!))
			.ToList();
		
		var restoreInstantiations = Override(_instantiationNarrowings, instantiations);
		var restoreNarrowings = Override(_narrowings, narrowings);
		var writable = FindMetadataTests(tests, MetadataKind.FieldIsWritable)
			.Concat(FindPairLoops(tests).Where(static loop => loop.Pairing!.IsWritable))
			.Where(_writableLoops.Add)
			.ToList();
		
		var readOnly = FindKnownTests(condition, holds)
			.Where(IsReadOnlyTest)
			.Select(static known => ((ResolvedMetadataExpressionNode)known.Test).Loop!)
			.Concat(FindPairLoops(tests).Where(static loop => loop.Pairing!.IsReadOnlyMethod))
			.Where(_readOnlyMethodLoops.Add)
			.ToList();
		
		var defaulted = FindMetadataTests(tests, MetadataKind.CaseHasDefault).Where(_defaultLoops.Add).ToList();
		var values = FindMetadataTests(tests, MetadataKind.ArgumentIsValue).Where(_valueArgumentLoops.Add).ToList();
		var results = FindMetadataTests(tests, MetadataKind.FunctionHasResult).Select(static loop => loop.ResultType)
			.ToList();
		
		var lengths = FindLengthFacts(condition, holds).ToList();
		var conformances = FindConformances(tests).ToList();
		var fits = tests.Select(FindFit).OfType<(SpliceGroup, IExpressionNode)>().ToList();
		
		var cases = new List<(object Root, CaseNarrowing? Previous, CaseNarrowing Current)>();
		foreach (var test in tests.OfType<ResolvedIsExpressionNode>())
		{
			if (test.Pattern.CaseLoop is { } caseLoop && FindNarrowedRoot(test.Value) is { } root)
				cases.Add((root, _caseNarrowings.GetValueOrDefault(root), NarrowCase(root, caseLoop)));
		}
		
		var typeNarrowings = tests.OfType<ResolvedMetadataExpressionNode>()
			.Where(NarrowsType)
			.Select(static test => (Origin: NarrowedOrigin(test), Narrowed: (TypeParameterSymbol)test.Tested!))
			.ToList();
		
		ImmutableArray<TypeParameterSymbol> declared = [..tests.SelectMany(static test => GetDeclaredTypes(test))];
		var typed = FindKnownTests(condition, holds)
			.Where(IsTypeArgumentTest)
			.Select(static known => ((ResolvedMetadataExpressionNode)known.Test).Loop!.ItemType)
			.ToList();
		
		var sameTypes = FindSameTypes(tests).ToList();
		var scoped = typeNarrowings.Count > 0 || sameTypes.Count > 0 || !declared.IsEmpty || typed.Count > 0 ||
		             values.Count > 0 || results.Count > 0 || lengths.Count > 0 || conformances.Count > 0 ||
		             fits.Count > 0;
		
		if (scoped)
		{
			var context = CurrentResolutionContext;
			var map = context.TypeNarrowings?.ToDictionary() ?? [];
			foreach (var (origin, narrowed) in typeNarrowings)
			{
				var type = narrowed.Shapes is [var shape, ..] ? shape : narrowed;
				if (map.GetValueOrDefault(origin) is TypeParameterSymbol outer && outer != type)
					map[outer] = type;
				
				map[origin] = type;
			}
			
			foreach (var (origin, narrowed) in sameTypes)
				map[origin] = narrowed;
			
			foreach (var parameter in declared)
			{
				if (_typePool.SubstituteKnown(parameter) is var value && value != parameter)
					map[parameter] = value;
			}
			
			foreach (var (origin, narrowed) in map.ToList())
				map[origin] = _typePool.Substitute(narrowed, map);
			
			_resolutionContexts.Push(context with
			{
				TypeNarrowings = map,
				ScopedTypes = Append(context.ScopedTypes, declared),
				ValueArguments = Append(context.ValueArguments, values.Select(static loop => loop.ItemType)),
				KnownResults = Append(context.KnownResults, results),
				KnownLengths = Append(context.KnownLengths, lengths),
				KnownFits = Append(context.KnownFits, fits),
				KnownConformances = Append(context.KnownConformances, conformances),
				UntestedArguments = [..Append(context.UntestedArguments).Where(argument => !typed.Contains(argument))]
			});
		}
		
		try
		{
			return resolve();
		}
		finally
		{
			heldTests = outerTests;
			if (scoped)
				_resolutionContexts.Pop();
			
			restoreNarrowings();
			restoreInstantiations();
			_writableLoops.ExceptWith(writable);
			_readOnlyMethodLoops.ExceptWith(readOnly);
			_defaultLoops.ExceptWith(defaulted);
			_valueArgumentLoops.ExceptWith(values);
			foreach (var (root, earlier, current) in Enumerable.Reverse(cases))
			{
				if (_caseNarrowings.GetValueOrDefault(root) != current)
					continue;
				
				if (earlier is null)
					_caseNarrowings.Remove(root);
				else
					_caseNarrowings[root] = earlier;
			}
		}
	}
	
	private static Action Override<TKey, T>(Dictionary<TKey, T> known, IEnumerable<(TKey Key, T Value)> changes)
		where TKey : notnull where T : class
	{
		var previous = new Stack<(TKey, T?)>();
		foreach (var (key, value) in changes)
		{
			previous.Push((key, known.GetValueOrDefault(key)));
			known[key] = value;
		}
		
		return () =>
		{
			foreach (var (key, value) in previous)
			{
				if (value is null)
					known.Remove(key);
				else
					known[key] = value;
			}
		};
	}
}