using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Analysis;

public sealed class KnownValues : IEquatable<KnownValues>
{
	private readonly (object Holder, Constant Value)[] _values;
	private readonly int _hash;
	
	private KnownValues((object Holder, Constant Value)[] values)
	{
		_values = values;
		_hash = values.Aggregate(0,
			static (sum, entry) => sum + HashCode.Combine(entry.Holder, HashValue(entry.Value)));
	}
	
	public static KnownValues Empty { get; } = new([]);
	
	public IReadOnlyList<(object Holder, Constant Value)> Entries => _values;
	
	public Constant? Get(object holder) =>
		IndexOf(holder) is var index and >= 0 ? _values[index].Value : null;
	
	public KnownValues With(object holder, Constant? value)
	{
		var index = IndexOf(holder);
		if (value is null)
			return index < 0 ? this : new([.._values[..index], .._values[(index + 1)..]]);
		
		if (index < 0)
			return new([.._values, (holder, value)]);
		
		if (Same(_values[index].Value, value))
			return this;
		
		var values = ((object Holder, Constant Value)[])_values.Clone();
		values[index] = (holder, value);
		return new(values);
	}
	
	public KnownValues Intersect(KnownValues other)
	{
		if (ReferenceEquals(this, other))
			return this;
		
		var kept = _values.Where(entry => other.Get(entry.Holder) is { } value && Same(entry.Value, value)).ToArray();
		return kept.Length == _values.Length ? this : new(kept);
	}
	
	public KnownValues Without(Func<object, bool> isGone) =>
		_values.Any(entry => isGone(entry.Holder)) ? new([.._values.Where(entry => !isGone(entry.Holder))]) : this;
	
	public bool Equals(KnownValues? other) => other is not null &&
	                                          (ReferenceEquals(this, other) ||
	                                           other._values.Length == _values.Length && other._hash == _hash &&
	                                           _values.All(entry => other.Get(entry.Holder) is { } value &&
	                                                                Same(entry.Value, value)));
	
	public override bool Equals(object? obj) => obj is KnownValues other && Equals(other);
	
	public override int GetHashCode() => _hash;
	
	private int IndexOf(object holder)
	{
		for (var i = 0; i < _values.Length; i++)
		{
			if (ReferenceEquals(_values[i].Holder, holder))
				return i;
		}
		
		return -1;
	}
	
	private static int HashValue(Constant value) => value switch
	{
		IntegerConstant integer => integer.Value.GetHashCode(),
		BoolConstant flag => flag.Value ? 1 : 0,
		_ => 0
	};
	
	internal static bool Same(Constant first, Constant second) => (first, second) switch
	{
		(IntegerConstant a, IntegerConstant b) => a.Value == b.Value && a.Type == b.Type,
		(BoolConstant a, BoolConstant b) => a.Value == b.Value,
		_ => false
	};
}

public sealed class ValueEvaluator(ConstantArithmetic arithmetic)
{
	public Constant? Evaluate(Value value, KnownValues known) =>
		Find(value, known) is var found and (IntegerConstant or BoolConstant) ? found : null;
	
	private Constant? Find(Value value, KnownValues known) => value switch
	{
		ConstantValue v => v.ToConstant(),
		VariableValue { Variable.Symbol: LocalVariableSymbol local } => known.Get(local),
		RegisterValue v => known.Get(v),
		BinOpValue v => FindResult(v, Evaluate(v.Left, known), Evaluate(v.Right, known)),
		UnaryOpValue { Op: not (UnaryOperation.AddressOf or UnaryOperation.Dereference) } v
			when Evaluate(v.Operand, known) is { } operand => arithmetic.Apply(v.Op, operand, v.Type),
		ConversionValue v when Evaluate(v.Source, known) is { } source => arithmetic.Convert(source, v.Conversion),
		_ => null
	};
	
	private Constant? FindResult(BinOpValue value, Constant? left, Constant? right)
	{
		if (left is not null && right is not null)
			return arithmetic.Apply(value.Op, left, right, value.Type);
		
		var known = left ?? right;
		return (value.Op, known) is (BinaryOperation.LogicalAnd, BoolConstant { Value: false })
			or (BinaryOperation.LogicalOr, BoolConstant { Value: true })
				? known
				: null;
	}
	
	public BigInteger? EvaluateInteger(Value value, KnownValues known) =>
		Evaluate(value, known) is IntegerConstant integer ? integer.Value : null;
	
	public Constant? Advance(IntegerConstant value, BigInteger delta, bool wraps) => arithmetic.Apply(
		wraps ? BinaryOperation.WrappingAddition : BinaryOperation.Addition, value,
		new IntegerConstant(value.Type, delta), value.Type);
}