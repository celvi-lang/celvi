using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private enum Route
	{
		None,
		Direct,
		Place,
		Fallback,
		Convert,
		Call,
		Erase,
		Template,
		Hole,
		Arms,
		Pass
	}
	
	private sealed class Fit(Route route, int cost, Conversion? conversion = null)
	{
		public static Fit None { get; } = new(Route.None, int.MaxValue);
		public static Fit Same { get; } = new(Route.Direct, 0);
		
		public Route Route { get; } = cost == int.MaxValue ? Route.None : route;
		public int Cost { get; } = cost;
		public Conversion? Conversion { get; } = conversion;
		public TypeSymbol? Settled { get; init; }
		public Fit? Inner { get; init; }
		public bool Works => Route != Route.None;
	}
	
	private Fit FindConversion(IResolvedExpressionNode value, TypeSymbol target)
	{
		if (FindOpenAddress(value) is { } address && FindOpenConversion(address, target) is { } open)
			return open;
		
		if (value is ResolvedCaseNameExpressionNode caseName)
			return FindCaseConversion(caseName, target);
		
		if (value.Type == target)
			return Fit.Same;
		
		if (value.Type is UntypedType)
			return FindLiteralConversion(value, target);
		
		if (AsPlace(value) is var place && place != value && !CanConvertToDyn(value.Type, target))
			return FindConversion(place, target) is { Works: true } inner
				? new(Route.Place, inner.Cost + 1, inner.Conversion) { Inner = inner }
				: Fit.None;
		
		if (FindConversion(value.Type, target) is { Works: true } typed)
			return typed;
		
		return IsStored(value) && IsWritablePlace(value) && FindLendingConversion(value, target) is { } lending
			? new(Route.Call, lending.Cost, lending)
			: Fit.None;
	}
	
	private Fit FindConversion(TypeSymbol source, TypeSymbol target)
	{
		if (source == target)
			return Fit.Same;
		
		if (_conversionTable.FindImplicit(source, target) is { } native)
			return new(Route.Convert, native.Cost, native);
		
		if (CanConvertToDyn(source, target))
			return new(Route.Erase, 1);
		
		if (target is FStrType && source == NativeSymbols.Str)
			return new(Route.Template, 1);
		
		if (FindUserConversion(source, null, ParameterMode.Value, target) is { } declared)
			return new(Route.Call, declared.Cost, declared);
		
		return CanFillHole(source, target) ? new(Route.Hole, HoleCost) : Fit.None;
	}
	
	private Fit FindCaseConversion(ResolvedCaseNameExpressionNode caseName, TypeSymbol target)
	{
		if (target is EnumSymbol enumType && ChooseCase(enumType, caseName) != CaseChoice.Symbol)
			return new(Route.Direct, IsViableCase(enumType, caseName) ? 0 : 1) { Settled = target };
		
		return caseName.Symbol is not null &&
		       FindConversion(Ask(() => GetFallback(caseName)).Value, target) is { Works: true } inner
			? new(Route.Fallback, inner.Cost, inner.Conversion) { Inner = inner }
			: Fit.None;
	}
	
	private Fit FindLiteralConversion(IResolvedExpressionNode value, TypeSymbol target)
	{
		if (FindLiteralCost(value, target) is var cost and < int.MaxValue)
			return new(Route.Direct, cost) { Settled = target };
		
		if (target is FStrType && value is ResolvedMetadataExpressionNode { Type: UntypedStringType })
			return new(Route.Template, 2) { Settled = NativeSymbols.Str };
		
		if (GetDefaultType(value) is var type && CanConvertToDyn(type, target))
			return new(Route.Erase, 1) { Settled = type };
		
		if (target is DynType dyn && value is ResolvedLiteralExpressionNode literal &&
		    FindLiteralConformer(literal, dyn) is { } conformer)
			return new(Route.Erase, 2 + FindLiteralCost(literal, conformer)) { Settled = conformer };
		
		if (FindUserConversion(value, target) is { } declared)
			return new(Route.Call, declared.Cost, declared) { Settled = declared.From };
		
		if (value is ResolvedMatchExpressionNode match)
			return new(Route.Arms, match.Arms.Max(arm => FindConversion(arm.Value, target).Cost));
		
		return value is not ResolvedInterpolatedStringExpressionNode && CanFillHole(type, target)
			? new(Route.Hole, HoleCost)
			: Fit.None;
	}
	
	private int FindLiteralCost(IResolvedExpressionNode value, TypeSymbol target) => value switch
	{
		ResolvedMatchExpressionNode { Type: UntypedType and not NeverType } match => FindResults(match)
			.Where(static result => result is not ResolvedMatchExpressionNode { Type: UntypedType })
			.Max(result => FindLiteralCost(result, target)),
		ResolvedFunctionGroupExpressionNode { Group: var group } => target is FunctionType type &&
		                                                            FindFunction(group, type) is { } function
			? (function.Symbol.IsExternal == type.IsExternal ? 0 : 1) +
			  (FunctionGroupType.Matches(function, type) ? 0 : 1)
			: int.MaxValue,
		ResolvedLiteralExpressionNode literal when !LiteralFits(literal, target) => int.MaxValue,
		ResolvedInterpolatedStringExpressionNode template when target is FStrType fstr &&
		                                                       !HolesConform(template, fstr) => int.MaxValue,
		ResolvedMetadataExpressionNode when target is not (IntegerType or StringType) => int.MaxValue,
		{ Type: UntypedType untyped } => untyped.MaterializationCost(target, MaterializationMode.Overload),
		_ => int.MaxValue
	};
	
	private bool LiteralFits(ResolvedLiteralExpressionNode literal, TypeSymbol target) => (literal.Type, target) switch
	{
		(UntypedIntegerType, IntegerType type) => IntegerValueIn(literal, type) is not null,
		(UntypedIntegerType, FloatType type) => IsExactInFloat(DefaultIntegerValue(literal), type),
		(UntypedFloatType, FloatType type) => FitsInFloat(literal.Value!, type),
		_ => true
	};
	
	private Fit FindArgumentConversion(IResolvedExpressionNode arg, TypeSymbol target, ParameterMode mode)
	{
		if (mode != ParameterMode.Mut)
			return arg is not ResolvedMutArgumentExpressionNode lent ? FindConversion(arg, target)
				: FindLendingConversion(lent.Place, target) is { } lending ? new(Route.Call, lending.Cost, lending)
				: Fit.None;
		
		if (AsMutArgument(arg) is not { Place: var place } argument || GetMutTarget(target, mode) is not { } declared)
			return Fit.None;
		
		if (FindOpenPlace(place) is { } open)
			return new(Route.Pass, MatchOpenPlace(open, declared));
		
		if (IsMutPlaceOf(place, declared))
			return new(Route.Pass, place.Type == declared ? 0 : 1);
		
		return FindUserConversion(argument, declared) is { } conversion
			? new(Route.Call, conversion.Cost, conversion)
			: Fit.None;
	}
	
	private IResolvedExpressionNode Convert(IResolvedExpressionNode value, TypeSymbol target, Fit fit)
	{
		if (fit.Settled is { } type)
			value = MaterializeExpression(value, type);
		
		return fit.Route switch
		{
			Route.Place => Convert(AsPlace(value), target, fit.Inner!),
			Route.Fallback => Convert(MaterializeExpression(value, target), target, fit.Inner!),
			Route.Convert => new ResolvedConversionExpressionNode(value, fit.Conversion!, value.Syntax),
			Route.Call => ApplyUserConversion(value, (FunctionConversion)fit.Conversion!),
			Route.Erase => ConvertToDyn(value, target),
			Route.Template => CreateTextTemplate(value, (FStrType)target),
			Route.Hole => CreateHoleTemplate(value, (FStrType)target),
			Route.Arms => CoerceMatch((ResolvedMatchExpressionNode)value, target),
			Route.Pass => ApplyMutArgument(AsMutArgument(value)!, target),
			_ => value
		};
	}
	
	[return: NotNullIfNotNull(nameof(value))]
	private IResolvedExpressionNode? CoerceToType(IResolvedExpressionNode? value, TypeSymbol target)
	{
		if (value is null || value.Type == target)
			return value;
		
		RecordAddressUse(value, target);
		if (IsInvalid(value) || IsInvalid(target))
			return new ResolvedConversionExpressionNode(value, new IdentityConversion(target), value.Syntax);
		
		return FindConversion(value, target) is { Works: true } fit
			? Convert(value, target, fit)
			: ReportMismatch(value, target);
	}
	
	private IResolvedExpressionNode ReportMismatch(IResolvedExpressionNode value, TypeSymbol target)
	{
		if (value.Type is UntypedType && MaterializeExpression(value, target) is { Type: not UntypedType } settled)
			return CoerceToType(settled, target);
		
		value = AsPlace(value);
		if (value is ResolvedMatchExpressionNode { Type: UntypedType } match)
			return CoerceMatch(match, target);
		
		if (value is ResolvedFunctionGroupExpressionNode group)
			return ReportFunctionMismatch(group, target);
		
		if (value.Type is ClosureType && target is FunctionType)
			return Retain(value, Error(value.Syntax, $"Cannot convert a lambda with captures to '{target.Name}'",
				target));
		
		if (HoldsDistinctClosures([value.Type, target]))
			return Retain(value, Error(value.Syntax, "Cannot convert between different lambdas", target));
		
		if (TypePool.ContainsInvalid(value.Type) || TypePool.ContainsInvalid(target))
			return new ResolvedInvalidExpressionNode(value.Syntax, target);
		
		if (value is ResolvedLiteralExpressionNode { Type: UntypedIntegerType untyped, Value: BigInteger number } &&
		    target is IntegerType { IsSigned: var isSigned } && !(untyped.IsUnsigned && isSigned))
			return Retain(value, Error(value.Syntax, number == _integerBound
				? IntegerTooLarge
				: $"'{number}' doesn't fit in '{target.Name}'", target));
		
		if (DescribeLiteralMismatch(value, target) is { } literalMismatch)
			return Retain(value, Error(value.Syntax, literalMismatch, target));
		
		var from = DiagnosticReporter.DescribeType(value.Type);
		return Retain(value, Error(value.Syntax, new Diagnostic(DiagnosticSeverity.Error,
			value.Syntax.SourceLocation, $"Cannot convert type '{from}' to '{DiagnosticReporter.DescribeType(target)}'")
		{
			Fixes = FitsByAddress(value, target)
				? [DiagnosticFix.Insert("Add '@'", value.Syntax.SourceLocation, "@")]
				: []
		}, target));
	}
	
	private bool FitsByAddress(IResolvedExpressionNode source, TypeSymbol target)
	{
		if (target is not PointerType pointer || !CanTakeAddress(source, pointer.IsReadOnly))
			return false;
		
		var address = _typePool.GetPointerType(source.Type, pointer.IsReadOnly);
		return address == target || CanConvertToDyn(address, target) || CouldBecome(source, pointer.BaseType) ||
		       CouldStillBecome(source, pointer.BaseType) ||
		       source.Syntax is ArrayExpressionNode array && CanResolveAs(array, pointer.BaseType);
	}
	
	private bool CanTakeAddress(IResolvedExpressionNode place, bool isReadOnly) => HasAddress(place)
		? isReadOnly || IsWritablePlace(place)
		: isReadOnly && IsSimpleTemporary(place);
	
	private static bool IsSimpleTemporary(IResolvedExpressionNode value) =>
		!IsInvalid(value) && value is not ResolvedCaseNameExpressionNode && IsTemporary(value) &&
		value.Syntax is LiteralExpressionNode or ArrayExpressionNode or CallExpressionNode or AccessExpressionNode
			or IndexerExpressionNode or VarExpressionNode;
	
	private DiagnosticFix? AddAddresses(IResolvedExpressionNode[] args, IEnumerable<ICallable> candidates,
		Func<IResolvedExpressionNode[], bool> succeeds)
	{
		foreach (var candidate in candidates)
		{
			var missing = Enumerable.Range(0, Math.Min(args.Length, candidate.ParameterTypes.Length))
				.Where(i => candidate.ParameterTypes[i] is PointerType pointer && args[i].Type is not PointerType &&
				            CanTakeAddress(args[i], pointer.IsReadOnly))
				.ToHashSet();
			
			if (missing.Count > 0 && succeeds([
				    ..args.Select((arg, i) => missing.Contains(i) ? TakeAddress(arg, arg.Syntax) : arg)
			    ]))
				return new("Add '@'",
					missing.Order().Select(i => new TextEdit(args[i].Syntax.SourceLocation.Start, "@")).ToArray());
		}
		
		return null;
	}
}