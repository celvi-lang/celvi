using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly record struct CallForm(int Omitted, TypeSymbol? Element, int Packed);
	
	private static ImmutableArray<TypeSymbol> Expand(ImmutableArray<TypeSymbol> parameters, CallForm? form)
	{
		if (form is not { } shape)
			return parameters;
		
		var fixedCount = parameters.Length - (shape.Element is null ? 0 : 1);
		return
		[
			..parameters[..(fixedCount - shape.Omitted)],
			..shape.Element is { } element ? Enumerable.Repeat(element, shape.Packed) : []
		];
	}
	
	private sealed class FunctionCallable(FunctionInfo info, bool hasReceiver = false, CallForm? form = null)
		: ICallable
	{
		private readonly int _skipped = hasReceiver ? 1 : 0;
		
		public FunctionInfo Info { get; } = info;
		public bool HasReceiver { get; } = hasReceiver;
		public CallForm? Form { get; } = form;
		public bool IsGeneric { get; init; }
		public int StandInCount { get; init; }
		public int DiscardCount { get; init; }
		
		public ImmutableArray<TypeSymbol> ParameterTypes { get; } = Expand(hasReceiver
			? [..info.Signature.ParameterTypes.Skip(1)]
			: info.Signature.ParameterTypes, form);
		
		public TypeSymbol ReturnType { get; init; } = info.Signature.ReturnType;
		public bool IsVariadic => !HasReceiver && Info.Signature.IsVariadic;
		public bool HasVariadicParameter => Info.Signature.HasVariadicParameter;
		public ParameterMode GetMode(int index) => Info.Signature.GetMode(Unpack(index));
		public string? GetParameterName(int index) => Info.Symbol.Parameters[Unpack(index)].WrittenName;
		
		private int Unpack(int index) => Form is null
			? index + _skipped
			: Math.Min(index + _skipped, Info.Signature.ParameterTypes.Length - 1);
	}
	
	private sealed class FunctionTypeCallable(FunctionType type, CallForm? form = null) : ICallable
	{
		public FunctionType Type { get; } = type;
		public CallForm? Form { get; } = form;
		public ImmutableArray<TypeSymbol> ParameterTypes { get; } = Expand(type.ParameterTypes, form);
		public TypeSymbol ReturnType => Type.ReturnType;
		public bool IsVariadic => Type.IsVariadic;
		public bool HasVariadicParameter => Type.HasVariadicParameter;
		
		public ParameterMode GetMode(int index) => ParameterMode.Value;
	}
	
	private sealed class ConversionCallable(FunctionInfo info, TypeSymbol target) : ICallable
	{
		public FunctionInfo Info { get; } = info;
		public ImmutableArray<TypeSymbol> ParameterTypes => Info.Signature.ParameterTypes;
		public TypeSymbol ReturnType { get; } = target;
		public ParameterMode GetMode(int index) => Info.Signature.GetMode(index);
	}
	
	private sealed class FieldsCallable(ImmutableArray<TypeSymbol> fields, TypeSymbol record) : ICallable
	{
		public ImmutableArray<TypeSymbol> ParameterTypes { get; } = fields;
		public TypeSymbol ReturnType { get; } = record;
		public ParameterMode GetMode(int index) => ParameterMode.Value;
	}
	
	private sealed class StoreCallable(OperationImpl operation, Token op, TypePool typePool) : ICallable
	{
		public OperationImpl Operation { get; } = operation;
		public Token Op { get; } = op;
		public TypeSymbol Place { get; } = operation.ParameterTypes[0];
		
		public ImmutableArray<TypeSymbol> ParameterTypes { get; } =
			[typePool.GetPointerType(operation.ParameterTypes[0]), ..operation.ParameterTypes.Skip(1)];
		
		public TypeSymbol ReturnType { get; } = operation.ParameterTypes[0];
		
		public ParameterMode GetMode(int index) => index == 0 ? ParameterMode.Mut : ParameterMode.Value;
	}
	
	private ICallable[] Shape(IEnumerable<ICallable> candidates, ImmutableArray<IExpressionNode> arguments)
	{
		var spread = FindSpread(arguments);
		return [..candidates.Select(candidate => Shape(candidate, arguments.Length, spread)).OfType<ICallable>()];
	}
	
	private ICallable? Shape(ICallable candidate, int count, int spread)
	{
		var isVariadic = candidate.HasVariadicParameter;
		var defaults = GetInfo(candidate)?.Signature.Defaults.Length ?? 0;
		if (!isVariadic && defaults == 0)
			return spread < 0 ? candidate : null;
		
		var fixedCount = candidate.ParameterTypes.Length - (isVariadic ? 1 : 0);
		if (spread >= 0)
			return isVariadic && spread == fixedCount && count == fixedCount + 1 ? candidate : null;
		
		var omitted = Math.Max(fixedCount - count, 0);
		if (omitted > defaults || !isVariadic && omitted == 0)
			return candidate;
		
		TypeSymbol? element = null;
		if (isVariadic && (element = _typePool.FindVariadicElement(candidate.ParameterTypes[^1])) is null)
			return null;
		
		var form = new CallForm(omitted, element, Math.Max(count - fixedCount, 0));
		return candidate switch
		{
			FunctionCallable callable => new FunctionCallable(callable.Info, callable.HasReceiver, form)
				{ ReturnType = callable.ReturnType },
			FunctionTypeCallable callable => new FunctionTypeCallable(callable.Type, form),
			_ => candidate
		};
	}
	
	private static FunctionInfo? GetInfo(ICallable callable) => (callable as FunctionCallable)?.Info;
	
	private bool IsUnknown(ICallable callable) =>
		callable.ParameterTypes.Any(IsInvalid) || GetInfo(callable) is { } info && IsUnfinished(info.Symbol);
	
	private static CallForm? GetForm(ICallable callable) => callable switch
	{
		FunctionCallable function => function.Form,
		FunctionTypeCallable type => type.Form,
		_ => null
	};
	
	private CallForm? Repack(ICallable candidate, FunctionInfo info) => GetForm(candidate) switch
	{
		{ Element: null } form => form,
		{ } form => _typePool.FindVariadicElement(info.Signature.ParameterTypes[^1]) is { } element
			? form with { Element = element }
			: null,
		null => null
	};
}

public interface ICallable
{
	ImmutableArray<TypeSymbol> ParameterTypes { get; }
	TypeSymbol ReturnType { get; }
	bool IsVariadic => false;
	bool HasVariadicParameter => false;
	bool IsGeneric => false;
	int StandInCount => 0;
	int DiscardCount => 0;
	bool Accepts(IReadOnlyList<IResolvedExpressionNode> arguments) => true;
	ParameterMode GetMode(int index) => ParameterMode.Value;
	string? GetParameterName(int index) => null;
}