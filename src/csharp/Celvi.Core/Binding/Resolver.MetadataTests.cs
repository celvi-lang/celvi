using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private IResolvedExpressionNode? TryResolveMetadataTest(IsExpressionNode node, IResolvedExpressionNode value)
	{
		RecordLoopVariable(node.Value, value);
		if (value.Type is LoopItemType info)
			return IsInLambda(info.Loop, node.Value, node.Value.SourceLocation.GetText().ToString())
				? new ResolvedInvalidExpressionNode(node, NativeSymbols.Bool)
				: ResolveAttributeTest(node, info.Loop, null);
		
		if (value.Type is TypeInfoType typeInfo)
			return ResolveAttributeTest(node, null, typeInfo.Described);
		
		return value.Type is TypeParameterSymbol parameter && _fieldTypeLoops.TryGetValue(parameter, out var loop)
			? ResolveFieldTraitTest(node, value, loop)
			: null;
	}
	
	private TypeSymbol GetItemValueType(MetadataLoop loop)
	{
		if (loop is { List.SplicedParameters: [_, ..] parameters, FixedIndex: { } spliced } &&
		    spliced < parameters.Length && CurrentResolutionContext.ContainingFunction is { } containing &&
		    containing.Symbol.Parameters.IndexOf(parameters[spliced]) is >= 0 and var position)
			return containing.Signature.ParameterTypes[position];
		
		if (loop is { List.IsPack: true, FixedIndex: { } index, FunctionLoop: { } function } &&
		    FindPackShape(function) is { } packShape &&
		    index + GetPackOffset(function) < packShape.ParameterTypes.Length)
			return packShape.ParameterTypes[index + GetPackOffset(function)];
		
		return GetNarrowedItemType(loop);
	}
	
	private TypeSymbol GetNarrowedItemType(MetadataLoop loop) =>
		_narrowings.GetValueOrDefault(loop, loop.ItemType) is { Shapes: [var shape, ..] }
			? CurrentResolutionContext.Narrow(shape)
			: CurrentResolutionContext.Narrow(_narrowings.GetValueOrDefault(loop, loop.ItemType));
	
	private bool IsDescribedBy(TypeSymbol type, TypeSymbol described) =>
		type == described || type == CurrentResolutionContext.Narrow(described) ||
		type is TypeParameterSymbol parameter && _fieldTypeLoops.TryGetValue(parameter, out var loop) &&
		loop.ItemType == described;
	
	private ITypeNode? GetAttributeTypeNode(IsExpressionNode node)
	{
		if (node.Pattern.Hash is not null)
			return GetTestedTypeNode(node);
		
		Diagnostics.Error(node.Pattern.SourceLocation, "Expected '#'");
		return null;
	}
	
	private ITypeNode? GetTestedTypeNode(IsExpressionNode node)
	{
		var pattern = node.Pattern;
		if (pattern.Kind is not (PatternKind.Case or PatternKind.Type) || pattern.HasParentheses)
		{
			Diagnostics.Error(pattern.SourceLocation, "Expected a type");
			return null;
		}
		
		return GetWrittenType(pattern);
	}
	
	private IResolvedExpressionNode ResolveAttributeTest(IsExpressionNode node, MetadataLoop? loop, TypeSymbol? owner)
	{
		RejectConstantPattern(node.Pattern);
		if (GetAttributeTypeNode(node) is not { } typeNode)
			return new ResolvedInvalidExpressionNode(node, NativeSymbols.Bool);
		
		var names = DeclareTestNames([typeNode], node.Pattern.Declared);
		return WithTestNames(names, () => ResolveAttributeTest(node, typeNode, names, loop, owner));
	}
	
	private IResolvedExpressionNode ResolveAttributeTest(IsExpressionNode node, ITypeNode typeNode, TestNames names,
		MetadataLoop? loop, TypeSymbol? owner)
	{
		var type = CurrentResolutionContext.ResolveType(typeNode);
		if (IsInvalid(type))
			return new ResolvedInvalidExpressionNode(node, NativeSymbols.Bool);
		
		AssignDerivations(names, [(type, owner, DerivationSource.Attribute)], loop);
		var trailing = node.Pattern.Binding;
		if (trailing?.Mode is { } mode)
			Diagnostics.Error(mode.SourceLocation, mode.Type == TokenType.OpAt
				? "Cannot change attributes"
				: $"Cannot use '{mode.Text}' after a type");
		
		var binding = trailing?.CaseName is { IsDiscard: false } token
			? new LocalVariableSymbol(token, _typePool.GetPointerType(type, true), false)
			{
				IsPatternBinding = true,
				IsAlias = true,
				IsAttributeBinding = true
			}
			: null;
		
		var subject = new ResolvedMetadataExpressionNode(MetadataKind.AttributeTest, NativeSymbols.Bool, node.Value)
		{
			Loop = loop,
			Described = owner,
			Tested = type
		};
		
		var pattern = new ResolvedPattern(null, [])
		{
			TestedType = type,
			TypeBinding = binding,
			AttributeLoop = loop,
			AttributeOwner = owner,
			DeclaredTypes = names.Named
		};
		
		return new ResolvedIsExpressionNode(subject, pattern, false, false, node);
	}
	
	private IResolvedExpressionNode ResolveFieldTraitTest(IsExpressionNode node, IResolvedExpressionNode value,
		MetadataLoop loop)
	{
		if (GetTestedTypeNode(node) is not { } typeNode)
			return new ResolvedInvalidExpressionNode(node, NativeSymbols.Bool);
		
		var names = DeclareTestNames([typeNode], node.Pattern.Declared);
		return WithTestNames(names, () => ResolveFieldTraitTest(node, typeNode, names, value, loop));
	}
	
	private IResolvedExpressionNode ResolveFieldTraitTest(IsExpressionNode node, ITypeNode typeNode, TestNames names,
		IResolvedExpressionNode value, MetadataLoop loop)
	{
		var narrowed = new TypeParameterSymbol(loop.ItemType.Name, []) { IsImplicit = true };
		if ((CurrentResolutionContext with { TraitSelf = narrowed }).ResolveTrait(typeNode) is not { } trait)
			return new ResolvedInvalidExpressionNode(node, NativeSymbols.Bool);
		
		AssignDerivations(names, [(trait, narrowed, DerivationSource.Conformance)], null);
		var current = _narrowings.GetValueOrDefault(loop, loop.ItemType);
		_typePool.SetBounds(narrowed, [.._typePool.GetBounds(current), trait]);
		_typePool.CopyConstantBounds(current, narrowed);
		var isConstant = node.Pattern.Constant is not null;
		if (isConstant)
			_typePool.AddConstantBound(narrowed, trait);
		
		loop.Narrowed.Add(narrowed);
		_fieldTypeLoops[narrowed] = loop;
		
		var trailing = node.Pattern.Binding;
		var isMut = trailing?.Mode?.Type == TokenType.OpAt && IsWritableSource(value);
		RejectModeAfterType(trailing);
		var pattern = new ResolvedPattern(null, [])
		{
			TestedType = trait,
			TypeBinding = CreateTypeBinding(trailing, _typePool.GetPointerType(narrowed, true), isMut),
			TraitLoop = loop,
			NarrowedType = narrowed,
			IsConstantTest = isConstant,
			DeclaredTypes = names.Named
		};
		
		return new ResolvedIsExpressionNode(value, pattern, isMut, false, node);
	}
	
	private void RejectConstantPattern(PatternNode pattern)
	{
		if (pattern.Constant is { } constant)
			Diagnostics.Error(constant.SourceLocation, $"Cannot use '{constant.Text}' in this pattern");
	}
	
	private TypeSymbol? ResolveTestedType(IExpressionNode expression)
	{
		if (expression is not (VarExpressionNode or AccessExpressionNode or IndexerExpressionNode
			    or TypeExpressionNode) ||
		    (CurrentResolutionContext with { UntestedArguments = default }).TryResolveExpressionAsType(expression) is
		    not { } type || ModuleType.Describes(type))
			return null;
		
		return type is TypeParameterSymbol parameter && _fieldTypeLoops.TryGetValue(parameter, out var loop) &&
		       loop.BindsType
			? loop.ItemType
			: type;
	}
	
	private TypeSymbol? ResolveTestedTrait(IExpressionNode expression) => expression switch
	{
		VarExpressionNode variable => CurrentResolutionContext.FindTraitType(
			new IdentifierTypeNode(variable.Identifier)),
		IndexerExpressionNode indexer => CurrentResolutionContext.ResolveTraitArgument(indexer),
		TypeExpressionNode written => CurrentResolutionContext.FindTraitType(written.Type),
		_ => null
	};
	
	private ResolvedInvalidExpressionNode RejectTypeOfTest(IExpressionNode node, IExpressionNode subject) =>
		Error(node, $"Cannot test '{subject.SourceLocation.GetText().ToString()}'", NativeSymbols.Bool, subject);
	
	private bool IsMetadataSubject(IResolvedExpressionNode value) =>
		TypePool.IsMetadataType(value.Type) ||
		value.Type is TypeParameterSymbol parameter && _fieldTypeLoops.ContainsKey(parameter);
	
	private (List<ResolvedPattern> Patterns, IResolvedExpressionNode? Guard) ResolveMetadataArm(IExpressionNode subject,
		ImmutableArray<PatternNode> patterns, IExpressionNode? guard)
	{
		if (patterns.IsEmpty)
			return ([], null);
		
		var tested = subject is TypeOfExpressionNode described ? new TypeExpressionNode(described.Target) : subject;
		var isType = ResolveTestedType(tested) is not null;
		var tests = patterns
			.Select(pattern => isType && pattern.Hash is null
				? ResolveTypeArm(tested, pattern)
				: VisitNode(new IsExpressionNode(tested, pattern, pattern.SourceLocation), NativeSymbols.Bool))
			.ToList();
		
		if (tests.Count > 1)
		{
			foreach (var binding in tests.SelectMany(GetTrueBindings))
				Diagnostics.Error(binding.Identifier.SourceLocation, "Cannot bind names in arms with several patterns");
		}
		
		var test = tests.Aggregate((left, right) => Combine(left, right, TokenType.OpBarBar));
		List<ResolvedPattern> matchesAll = [new ResolvedPattern(null, []) { Record = NativeSymbols.Bool }];
		if (guard is null)
			return (matchesAll, test);
		
		var condition = WithNarrowings(test, true,
			() => VisitInScope(guard, GetTrueBindings(test), new(NativeSymbols.Bool, false)));
		
		return (matchesAll, Combine(test, condition, TokenType.OpAmpersandAmpersand));
	}
	
	private IResolvedExpressionNode ResolveTypeArm(IExpressionNode subject, PatternNode pattern)
	{
		if (GetTestedTypeNode(new IsExpressionNode(subject, pattern, pattern.SourceLocation)) is not { } typeNode)
			return new ResolvedInvalidExpressionNode(subject, NativeSymbols.Bool);
		
		if (pattern.Binding is { } binding)
			Diagnostics.Error(binding.SourceLocation, "Cannot bind names to types");
		
		var location = pattern.SourceLocation;
		IExpressionNode test = CurrentResolutionContext.NamesTrait(typeNode)
			? new ConstraintTestExpressionNode(subject,
				new TypeParameterNode(new Token(TokenType.OpColon, location, ":"), [], [typeNode], []), location)
			: new BinaryOpExpressionNode(subject, new Token(TokenType.OpEqualEqual, location, "=="),
				new TypeExpressionNode(typeNode), location);
		
		return VisitNode(test, NativeSymbols.Bool);
	}
	
	private static ResolvedBinaryOpExpressionNode Combine(IResolvedExpressionNode left, IResolvedExpressionNode right,
		TokenType op) =>
		new(left, right, new NativeImpl(op, NativeSymbols.Bool, NativeSymbols.Bool, NativeSymbols.Bool), right.Syntax);
}