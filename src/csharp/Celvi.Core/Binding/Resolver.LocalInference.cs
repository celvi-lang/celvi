using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private LocalSurvey? survey;
	private LocalSurvey? settledSurvey;
	private IReadOnlyDictionary<ISyntaxNode, Expectation>? settledTypes;
	
	private T InferLocals<T>(Func<T> resolve)
	{
		if (survey is not null || settledTypes is not null)
			return resolve();
		
		var activeSurvey = survey = new LocalSurvey();
		var surveyed = Gather(resolve);
		survey = null;
		var hasOpenRows = activeSurvey.SawOpenRow && surveyed.Findings.Find<CaseRow>()
			.GroupBy(static row => row.Row)
			.Any(static states => states.Last().IsOpen);
		
		if (activeSurvey.IsEmpty && !hasOpenRows)
			return Use(surveyed);
		
		keptAnswers = new();
		var settlement = activeSurvey.Settle(surveyed.Findings.Find<LocalUse>(), ConvertsInOneStep, CastsInOneStep,
			AcceptsType);
		
		foreach (var (local, types) in settlement.Conflicts)
			Diagnostics.Error(local.Identifier.SourceLocation,
				$"Cannot infer the type of '{local.Identifier.Text}' from {JoinNames(types)}");
		
		settledTypes = settlement.Types.ToDictionary();
		settledSurvey = activeSurvey;
		var result = resolve();
		settledTypes = null;
		settledSurvey = null;
		return result;
	}
	
	private bool AcceptsType(OpenLocal local, TypeSymbol type) =>
		local.Value?.Type is not UntypedType || CanResolveAs(local, type);
	
	private bool ConvertsInOneStep(TypeSymbol from, TypeSymbol to) =>
		from == to || _conversionTable.FindImplicit(from, to) is not null ||
		FindUserConversion(from, null, ParameterMode.Value, to) is { IsAmbiguous: false };
	
	private bool CastsInOneStep(TypeSymbol from, TypeSymbol to) =>
		from == to || _conversionTable.FindExplicit(from, to) is not null ||
		FindUserConversion(from, null, ParameterMode.Value, to, true) is { IsAmbiguous: false } ||
		_typePool.GetConstructors(to).Any(constructor => constructor.Signature.ParameterTypes is [var parameter] &&
		                                                 parameter == from);
	
	private OpenLocal DeclareOpen(OpenLocal local, IEnumerable<IResolvedExpressionNode> values)
	{
		var activeSurvey = survey!;
		local = activeSurvey.Declare(local);
		var linked = values
			.SelectMany(value => activeSurvey.GetTracked(value))
			.Where(static tracked => tracked.IsWhole)
			.Select(static tracked => tracked.Local)
			.ToOrderedSet();
		
		foreach (var other in linked)
			Link(local, other);
		
		return local;
	}
	
	private OpenLocal? DeclareIfOpen(ISyntaxNode declaration, Token name, IExpressionNode initializer,
		IResolvedExpressionNode value)
	{
		if (survey is null || !IsOpenValue(value) && !IsOpenSyntax(initializer))
			return null;
		
		var isCaseName = IsCaseNameSyntax(initializer);
		return DeclareOpen(new(declaration, name, initializer, CurrentResolutionContext)
		{
			Value = isCaseName ? CreateCaseName(GetCaseToken(initializer)!.Value, initializer) : value,
			IsCaseName = isCaseName,
			NeedsTarget = NeedsTarget(value),
			Lambda = FindLambda(initializer)
		}, [value]);
	}
	
	private T ResolveIn<T>(ResolutionContext context, Func<T> resolve)
	{
		_resolutionContexts.Push(context);
		var result = resolve();
		_resolutionContexts.Pop();
		return result;
	}
	
	private void MarkCaseRow(ArrayExpressionNode row, bool isOpen)
	{
		if (survey is null)
			return;
		
		survey.SawOpenRow |= isOpen;
		Note(new CaseRow(row, isOpen));
	}
	
	private bool IsUndecided(IExpressionNode syntax, IResolvedExpressionNode value) =>
		survey is not null && (IsCaseNameSyntax(syntax) || syntax is LambdaExpressionNode ||
		                       FindOpenPlace(value) is not null);
	
	private void Link(OpenLocal local, OpenLocal other)
	{
		if (survey is not null && local != other)
			Note(new LocalUse(local, LocalUseKind.Link, null, other));
	}
	
	private void RecordUse(OpenLocal local, TypeSymbol type, LocalUseKind kind)
	{
		if (survey is not null && !IsInvalid(type) && !ContainsUntyped(type))
			Note(new LocalUse(local, kind, GetLambdaSignature(type), null));
	}
	
	private TypeSymbol GetLambdaSignature(TypeSymbol type) => type switch
	{
		FunctionType { Shared: { } shared } => shared,
		ClosureType closure => closure.Signature,
		ArrayType { LengthParameter: null } array =>
			_typePool.GetArrayType(GetLambdaSignature(array.ElementType), array.Length),
		_ => type
	};
	
	private static bool ContainsUntyped(TypeSymbol type) => type switch
	{
		UntypedType => true,
		PointerType pointer => ContainsUntyped(pointer.BaseType),
		ArrayType array => ContainsUntyped(array.ElementType),
		FunctionType function => function.ParameterTypes.Append(function.ReturnType).Any(ContainsUntyped),
		_ => type.TypeArguments.Any(ContainsUntyped)
	};
	
	private void RecordMaterialization(IResolvedExpressionNode node, TypeSymbol target)
	{
		if (survey is not { } activeSurvey || activeSurvey.IsDefaulted(node))
			return;
		
		if (node is ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpAt } address &&
		    target is PointerType { BaseType: var pointee })
		{
			RecordMaterialization(address.Operand, pointee);
			return;
		}
		
		var type = target;
		if (!CouldBecome(node, type))
			return;
		
		var isTextAsTemplate = node.Type is UntypedStringType && type is FStrType;
		foreach (var tracked in activeSurvey.GetTracked(node))
			if (!tracked.IsWhole || !isTextAsTemplate)
				RecordUse(tracked.Local, Wrap(type, tracked.Lengths), LocalUseKind.Read);
	}
	
	private void RecordCast(IResolvedExpressionNode node, TypeSymbol target)
	{
		if (survey is not { } activeSurvey)
			return;
		
		activeSurvey.MarkDefaulted(node);
		foreach (var tracked in activeSurvey.GetTracked(node).Where(static tracked => tracked.IsWhole))
			RecordUse(tracked.Local, target, LocalUseKind.Cast);
	}
	
	private TypeSymbol Wrap(TypeSymbol type, ImmutableArray<BigInteger> lengths)
	{
		for (var i = lengths.Length - 1; i >= 0; i--)
			type = _typePool.GetArrayType(type, lengths[i]);
		
		return type;
	}
	
	private OpenLocal? FindElement(IResolvedExpressionNode array) => FindElement(FindStoredLocals(array));
	
	private OpenLocal? FindElement(IEnumerable<TrackedLocal> arrays)
	{
		foreach (var tracked in arrays)
		{
			var depth = tracked.Lengths.Length;
			if (tracked.Local.Elements.TryGetValue(depth, out var known))
				return known;
			
			var syntax = tracked.Local.Initializer as ArrayExpressionNode;
			for (var i = 0; i < depth && syntax is not null; i++)
				syntax = syntax.Values is [ArrayExpressionNode inner, ..] ? inner : null;
			
			if (syntax is { Values: [var element, ..] })
				return tracked.Local.Elements[depth] = ResolveIn(tracked.Local.Context,
					() => CreateElement(tracked, element, syntax.Values.Length));
		}
		
		return null;
	}
	
	private OpenLocal CreateElement(TrackedLocal tracked, IExpressionNode element, int length)
	{
		var value = Ask(() => VisitNode(element, null)).Value;
		return new(tracked.Local.Declaration, tracked.Local.Identifier, element, CurrentResolutionContext)
		{
			Owner = tracked.Local,
			Value = value,
			Lengths = [..tracked.Lengths, length],
			IsCaseName = IsCaseNameSyntax(element),
			NeedsTarget = NeedsTarget(value),
			Lambda = FindLambda(element)
		};
	}
	
	private bool CouldBecome(IResolvedExpressionNode node, TypeSymbol type) => node switch
	{
		ResolvedCaseNameExpressionNode => type is EnumSymbol,
		{ Type: FunctionGroupType group } => type is FunctionType function && FindFunction(group, function) is not null,
		_ => node.Type is UntypedType untyped &&
		     untyped.MaterializationCost(type, MaterializationMode.Overload) != int.MaxValue
	};
	
	private bool IsOpenValue(IResolvedExpressionNode value) =>
		!IsInvalid(value) &&
		value.Type is UntypedType and not (NeverType or FunctionGroupType { Functions.Length: 1 }) ||
		value.Type is FunctionGroupType { Functions: [var only] } && !GetOpenTypeParameters(only).IsEmpty ||
		!survey!.GetTracked(value).IsEmpty;
	
	private bool IsOpenSyntax(IExpressionNode node) => node switch
	{
		LiteralExpressionNode { Token: { Suffix: null, Type: var type } } => type is TokenType.IntegerLiteral
			or TokenType.FloatLiteral or TokenType.StringLiteral or TokenType.KeywordNull,
		InterpolatedStringExpressionNode or UndefExpressionNode { Type: null } => true,
		ArrayExpressionNode array => !array.Values.IsEmpty && array.Values.All(IsOpenSyntax) || HoldsOpenLambda(array),
		MatchExpressionNode match => match.Arms.All(IsOpenArm) || HoldsOpenLambda(match),
		LambdaExpressionNode lambda => HoldsOpenLambda(lambda),
		UnaryOpExpressionNode { Op.Type: TokenType.OpMinus } unary => IsOpenSyntax(unary.Operand),
		_ => FindOpenLocal(node) is not null || IsCaseNameSyntax(node)
	};
	
	private bool HoldsOpenLambda(IExpressionNode node) => node switch
	{
		LambdaExpressionNode lambda => lambda.Parameters.Any(static parameter => parameter.Type is null),
		ArrayExpressionNode array => array.Values.Any(HoldsOpenLambda),
		MatchExpressionNode match => match.Arms.Any(arm =>
			arm.Value is { } value && InArm(arm, () => HoldsOpenLambda(value))),
		_ => FindOpenLocal(node) is { } local ? local.Lambda is not null : IsOpenFunction(node)
	};
	
	private static bool IsName(IExpressionNode node) => node switch
	{
		VarExpressionNode => true,
		AccessExpressionNode access => IsName(access.Target),
		_ => false
	};
	
	private bool IsOpenFunction(IExpressionNode node)
	{
		if (!IsName(node))
			return false;
		
		var value = Ask(() => VisitNode(node, null)).Value;
		return value.Type is FunctionGroupType { Functions: [_, _, ..] } ||
		       value.Type is FunctionGroupType { Functions: [var only] } && !GetOpenTypeParameters(only).IsEmpty;
	}
	
	private bool IsOpenArm(MatchExpressionArmNode arm) =>
		arm.Value is { } value && InArm(arm, () => IsOpenSyntax(value));
	
	private bool IsBareArm(MatchExpressionArmNode arm) => arm.Value is { } value && InArm(arm, () => IsBareCase(value));
	
	private T InArm<T>(MatchExpressionArmNode arm, Func<T> resolve)
	{
		var bindings = arm.Patterns
			.SelectMany(static pattern => pattern.BoundNames)
			.Select(static name => new LocalVariableSymbol(name, NativeSymbols.Invalid, false));
		
		return ResolveIn(CurrentResolutionContext with { LocalScope = CurrentScope.With(bindings) }, resolve);
	}
	
	private OpenLocal? FindOpenLocal(IExpressionNode node)
	{
		switch (node)
		{
			case VarExpressionNode name:
				return FindLocal(name) is { } local ? survey?.Find(local) : null;
			
			case UnaryOpExpressionNode { Op.Type: TokenType.OpStar, Operand: VarExpressionNode name }:
				return FindLocal(name) is { } pointer ? survey?.FindAddress(pointer)?.Local : null;
			
			case IndexerExpressionNode { Target: var target, Arguments.Length: 1 } when
				FindOpenLocal(target) is { } array:
				return FindElement([array.Tracked, ..array.Value is { } value ? survey!.GetTracked(value) : []]);
			
			default:
				return null;
		}
	}
	
	private LocalVariableSymbol? FindLocal(VarExpressionNode name) =>
		CurrentResolutionContext.Resolve(name.Identifier.Text) switch
		{
			CapturedSymbol captured => FindCapturedLocal(captured),
			var symbol => symbol as LocalVariableSymbol
		};
	
	private bool IsCaseNameSyntax(IExpressionNode node) => GetCaseToken(node) is { } name &&
	                                                       CurrentResolutionContext.Resolve(name.Text) is null;
	
	private static Token? GetCaseToken(IExpressionNode node) => node switch
	{
		VarExpressionNode variable => variable.Identifier,
		CallExpressionNode { Target: VarExpressionNode callee } => callee.Identifier,
		_ => null
	};
	
	private static bool NeedsTarget(IResolvedExpressionNode value) => value.Type is not UntypedType or CaseNameType;
	
	private OpenLocal? FindOpenPlace(IResolvedExpressionNode node) => survey?.Find(node);
	
	private IResolvedExpressionNode ReadPointee(IResolvedExpressionNode pointer, IResolvedExpressionNode place)
	{
		if (FindOpenAddress(pointer) is not var (open, _))
			return place;
		
		if (place.Syntax != storeTarget && place.Syntax != placeTarget)
			return Substitute(open);
		
		survey!.Bind(place, open);
		return place;
	}
	
	private ResolvedInvalidExpressionNode RecordRepointing(BinaryOpExpressionNode node, OpenLocal pointee)
	{
		RecordPointee(pointee, VisitNode(node.Right, null));
		return new(node, CurrentTargetType);
	}
	
	private bool RecordComparison(IResolvedExpressionNode left, IResolvedExpressionNode right)
	{
		if (FindOpenAddress(left) is var (first, _))
			RecordPointee(first, right);
		else if (FindOpenAddress(right) is var (second, _))
			RecordPointee(second, left);
		else
			return false;
		
		return true;
	}
	
	private void RecordPointee(OpenLocal pointee, IResolvedExpressionNode pointer)
	{
		if (FindOpenAddress(pointer) is var (other, _))
		{
			if (pointee.Tracked.IsWhole && other.Tracked.IsWhole)
				Link(pointee, other);
		}
		else if (pointer.Type is PointerType { BaseType: var type } && type != NativeSymbols.Void)
			RecordPlaceUse(pointee, type);
	}
	
	private void RecordPlaceUse(OpenLocal open, TypeSymbol type)
	{
		var (local, lengths) = open.Tracked;
		RecordUse(local, Wrap(type, lengths), LocalUseKind.Read);
		RecordUse(local, Wrap(type, lengths), LocalUseKind.Write);
	}
	
	private bool CouldStillBecome(IResolvedExpressionNode place, TypeSymbol type) =>
		place is ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { Identifier: var name } } &&
		settledSurvey?.Find(name) is { } open && settledTypes?.ContainsKey(open.Declaration) == false &&
		CanResolveAs(open, type);
	
	private bool CanResolveAs(OpenLocal open, TypeSymbol type) =>
		ResolveIn(open.Context, () => CanResolveAs(open.Initializer, type));
	
	private bool CanResolveAs(IExpressionNode syntax, TypeSymbol type)
	{
		var tried = Ask(() => VisitNode(syntax, type));
		return !tried.HasErrors && tried.Value.Type == type;
	}
	
	private IResolvedExpressionNode Substitute(OpenLocal local) =>
		survey!.Copy(AskOnce(local.Reads, CurrentExpectation, () => ResolveRead(local, CurrentExpectation)));
	
	private IResolvedExpressionNode ResolveRead(OpenLocal local, Expectation expectation)
	{
		var (expected, _) = expectation;
		var value = ResolveIn(local.Context, () => local switch
		{
			{ IsCaseName: true } => CreateCaseName(GetCaseToken(local.Initializer)!.Value, local.Initializer),
			{ Initializer: LambdaExpressionNode lambda } => ResolveLambda(lambda, expected as FunctionType,
				open: expectation.Open),
			_ => ((IExpressionNodeVisitor<IResolvedExpressionNode>)this).Visit(local.Initializer)
		});
		
		var tracked = local.Tracked;
		if (local.Initializer is LambdaExpressionNode && expected is FunctionType && !IsInvalid(value))
			RecordUse(tracked.Local, Wrap(expectation.Open.IsEmpty ? expected : FindSignature(value), tracked.Lengths),
				LocalUseKind.Read);
		else if (expected is not null && !IsInvalid(value) && value.Type is not UntypedType &&
		         GuidesType(local.Initializer, expected))
			RecordUse(tracked.Local, Wrap(value.Type, tracked.Lengths), LocalUseKind.Read);
		
		survey!.Track(value, [tracked]);
		return value;
	}
	
	private TypeSymbol FindSignature(IResolvedExpressionNode lambda) =>
		lambda is ResolvedFunctionGroupExpressionNode { Group.Functions: [var function] }
			? GetNaturalType(function)
			: GetLambdaSignature(lambda.Type);
	
	private bool GuidesType(IExpressionNode initializer, TypeSymbol expected) =>
		initializer is not ArrayExpressionNode array || expected is ArrayType ||
		FindConvertedElementType(expected, array.Values.Length) is not null;
	
	private ImmutableArray<TrackedLocal> FindStoredLocals(IResolvedExpressionNode node) =>
		FindOpenPlace(node) is { } open ? [open.Tracked] : survey?.GetTracked(node) ?? [];
	
	private IResolvedExpressionNode RecordStore(BinaryOpExpressionNode node, ImmutableArray<TrackedLocal> places)
	{
		var value = VisitNode(node.Right, null);
		var linked = survey!.GetTracked(value);
		foreach (var place in places.Where(static place => place.IsWhole))
		{
			foreach (var other in linked.Where(static other => other.IsWhole))
				Link(place.Local, other.Local);
		}
		
		if (linked.IsEmpty && !IsInvalid(value))
		{
			var isLiteral = value.Type is UntypedType and not NeverType;
			foreach (var place in places)
				RecordUse(place.Local, Wrap(isLiteral ? GetDefaultType(value) : AsPlace(value).Type, place.Lengths),
					isLiteral ? LocalUseKind.Literal : LocalUseKind.Write);
		}
		
		return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
	}
	
	private Fit? FindOpenConversion(OpenAddress address, TypeSymbol target)
	{
		var (open, isReadOnly) = address;
		if (target is PointerType pointer)
			return isReadOnly && !pointer.IsReadOnly
				? Fit.None
				: new(Route.Direct, MatchOpenAddress(open, pointer.BaseType));
		
		return FindAddressedArray(open, target) is { } array
			? new(Route.Direct, MatchOpenPlace(open, array) is var cost and < int.MaxValue
				? cost + UserConversionCost
				: int.MaxValue)
			: null;
	}
	
	private OpenAddress? FindOpenAddress(IResolvedExpressionNode arg) => arg switch
	{
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpAt, Type: PointerType pointer } address =>
			FindOpenPlace(address.Operand) is { } open ? new(open, pointer.IsReadOnly) : null,
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { Captured: null } local } =>
			survey?.FindAddress(local),
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { Captured: not null } captured }
		} => survey?.FindAddress(GetCapturedLocal(captured)),
		ResolvedBinaryOpExpressionNode { Operation: PointerOffsetImpl } offset => FindOpenAddress(offset.Left),
		_ => null
	};
	
	private static LocalVariableSymbol GetCapturedLocal(LocalVariableSymbol local)
	{
		while (local.Captured is LocalVariableSymbol captured)
			local = captured;
		
		return local;
	}
	
	private void RecordAddressUse(IResolvedExpressionNode address, TypeSymbol target)
	{
		if (FindOpenAddress(address) is not var (open, _))
			return;
		
		if (target is PointerType { BaseType: var pointee })
		{
			if (pointee != NativeSymbols.Void &&
			    (open.Value is null || open.Lambda is not null || HaveSameShape(open.Value.Type, pointee)))
				RecordPlaceUse(open, FindOpenConformer(open, pointee) ?? pointee);
		}
		else if (FindAddressedArray(open, target) is { } array)
			RecordPlaceUse(open, array);
	}
	
	private ArrayType? FindAddressedArray(OpenLocal open, TypeSymbol target)
	{
		if (open.Value is not { Type: ArrayType { LengthParameter: null } value })
			return null;
		
		var arrays = GetInwardConversions(target)
			.Where(static info => info.Signature.GetMode(0) == ParameterMode.Value)
			.Where(static info => info.Signature.ParameterTypes[0] is PointerType { IsReadOnly: true })
			.Select(static info => ((PointerType)info.Signature.ParameterTypes[0]).BaseType)
			.OfType<ArrayType>()
			.Where(source => source.LengthParameter is not null || source.Length == value.Length)
			.Select(source => _typePool.GetArrayType(source.ElementType, value.Length))
			.ToOrderedSet();
		
		return arrays is [var only] ? only : null;
	}
	
	private int MatchOpenAddress(OpenLocal open, TypeSymbol pointee) =>
		FindOpenConformer(open, pointee) is { } conformer && MatchOpenPlace(open, conformer) is var cost &&
		cost < int.MaxValue
			? cost + 1
			: MatchOpenPlace(open, pointee);
	
	private TypeSymbol? FindOpenConformer(OpenLocal open, TypeSymbol pointee) =>
		pointee is DynType dyn && open.Value is ResolvedLiteralExpressionNode { Type: UntypedType } literal
			? FindLiteralConformer(literal, dyn)
			: null;
	
	private int MatchOpenPlace(OpenLocal open, TypeSymbol target) => open.Value switch
	{
		null => 0,
		_ when open.Lambda is not null => CanResolveAs(open, target) ? 0 : int.MaxValue,
		{ Type: ArrayType type } when type == target => 0,
		{ Type: ArrayType } when target is ArrayType => CanResolveAs(open, target) ? 1 : int.MaxValue,
		var value when !CouldBecome(value, target) => int.MaxValue,
		ResolvedCaseNameExpressionNode or { Type: FunctionGroupType } => 0,
		{ Type: UntypedType untyped } => untyped.MaterializationCost(target, MaterializationMode.Overload),
		_ => 0
	};
}