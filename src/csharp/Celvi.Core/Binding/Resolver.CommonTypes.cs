using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private TypeSymbol? UnifyTypes(IList<IResolvedExpressionNode> values)
	{
		if (values.Count == 0)
			return NativeSymbols.Never;
		
		// Materialize untyped integer values left to right
		for (var i = 0; i < values.Count - 1; i++)
		{
			values[i] = MaterializeWithPeer(values[i], values[i + 1].Type);
			values[i + 1] = MaterializeWithPeer(values[i + 1], values[i].Type);
		}
		
		// Propagate materialized values back right to left
		for (var i = values.Count - 1; i > 0; i--)
		{
			values[i] = MaterializeWithPeer(values[i], values[i - 1].Type);
			values[i - 1] = MaterializeWithPeer(values[i - 1], values[i].Type);
		}
		
		for (var i = 0; i < values.Count; i++)
			values[i] = MaterializeAsDefault(values[i]);
		
		TypeSymbol? commonType = values[0].Type;
		for (var i = 1; i < values.Count && commonType is not null; i++)
			commonType = FindCommonType(commonType, values[i].Type);
		
		return commonType;
	}
	
	private TypeSymbol? FindCommonType(TypeSymbol a, TypeSymbol b)
	{
		if (a == b || b is NeverType)
			return a;
		
		if (a is NeverType)
			return b;
		
		if (AnyInvalid(a, b))
			return NativeSymbols.Invalid;
		
		if (a is FunctionType { Shared: { } shared } && b is FunctionType { Shared: { } other } && shared == other)
			return shared;
		
		if (_conversionTable.FindImplicit(a, b) is not null)
			return b;
		
		if (_conversionTable.FindImplicit(b, a) is not null)
			return a;
		
		return null;
	}
	
	private static string JoinTypeNames(IEnumerable<IResolvedExpressionNode> values) =>
		string.Join(", ", values.Select(static v => $"'{v.Type.Name}'").ToOrderedSet());
	
	private static bool HoldsDistinctClosures(IEnumerable<TypeSymbol> types)
	{
		var distinct = types.ToOrderedSet();
		return distinct.Count > 1 && distinct.Any(ContainsClosure) &&
		       distinct.Select(static type => type.Name).Distinct().Count() < distinct.Count;
	}
	
	private static bool ContainsClosure(TypeSymbol type) => type switch
	{
		ClosureType => true,
		PointerType pointer => ContainsClosure(pointer.BaseType),
		ArrayType array => ContainsClosure(array.ElementType),
		_ => type.TypeArguments.Any(ContainsClosure)
	};
}