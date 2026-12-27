using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(OwnExpressionNode node)
	{
		var isPlace = IsPlaceSyntax(node.Value) ||
		              node.Value is BinaryOpExpressionNode binary && IsAssignment(binary.Op.Type);
		
		var value = VisitNode(node.Value, isPlace ? null : CurrentTargetType);
		if (IsInvalid(value))
			return value;
		
		if (value.Type is DynType dyn)
			return Error(node, $"Cannot use '{dyn.Name}' by value");
		
		if (isPlace && value.Type is not UntypedType)
			return new ResolvedOwnExpressionNode(value, node);
		
		Diagnostics.Error(node.Value.SourceLocation, "Cannot move unstored values");
		return value;
	}
	
	private bool IsOwnedOutright(IResolvedExpressionNode place) => place switch
	{
		ResolvedVarExpressionNode { Symbol: LocalVariableSymbol { IsAlias: false } } or
			ResolvedVarExpressionNode { Symbol: ParameterSymbol { Mode: ParameterMode.Value } } => true,
		_ when IsDestructorSelf(place) => true,
		ResolvedAccessExpressionNode { Member: FieldSymbol } node => IsOwnedOutright(node.Target) &&
		                                                             (IsConsumedSelf(node.Target) ||
		                                                              node.Target.Type is not RecordSymbol
		                                                              {
			                                                              HasDestructor: true
		                                                              }),
		ResolvedIndexerExpressionNode { Target.Type: ArrayType } node =>
			_evaluator.Evaluate(node.Index) is IntegerConstant && IsOwnedOutright(node.Target),
		ResolvedAssignmentExpressionNode node => IsOwnedOutright(node.Left),
		_ => false
	};
	
	private static bool IsConsumedSelf(IResolvedExpressionNode node) => IsDestructorSelf(node) ||
	                                                                    node is ResolvedVarExpressionNode
	                                                                    {
		                                                                    Symbol: ParameterSymbol
		                                                                    {
			                                                                    Mode: ParameterMode.Value,
			                                                                    IsReceiver: true
		                                                                    }
	                                                                    };
	
	private static bool IsDestructorSelf(IResolvedExpressionNode node) => node is
		ResolvedVarExpressionNode { Symbol: ParameterSymbol { IsDestructorSelf: true } } or
		ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar,
			Operand: ResolvedVarExpressionNode { Symbol: ParameterSymbol { IsDestructorSelf: true } }
		};
	
	private IResolvedExpressionNode TakeOwnership(IResolvedExpressionNode value, IExpressionNode syntax, bool isMut,
		IEnumerable<PatternNode?> patterns)
	{
		if (isMut)
			return MakeWritable(value);
		
		return !IsDestructurable(value.Type) || !IsOwnedOutright(value) ||
		       !patterns.Any(pattern => MovesPayload(pattern, value.Type))
			? value
			: new ResolvedOwnExpressionNode(value, syntax);
	}
	
	private bool MovesPayload(PatternNode? pattern, TypeSymbol type)
	{
		if (pattern is null)
			return false;
		
		if (pattern.Binding is { } binding && MovesValue(binding, type))
			return true;
		
		if (type is not EnumSymbol enumType)
			return type is not RecordSymbol { HasDestructor: true } && pattern.IsDestructuring &&
			       pattern.Elements.Any(element => GetFieldName(element) is { } name &&
			                                       FindMember(type, name.Text) is FieldSymbol field &&
			                                       MovesSlot(element, GetMemberType(field)));
		
		if (pattern.Kind != PatternKind.Case ||
		    FindNamedCase(enumType, pattern.CaseName.Text) is not { } enumCase)
			return false;
		
		var payloadTypes = _typePool.GetPayloadTypes(enumType, enumCase);
		for (var i = 0; i < pattern.Elements.Length && i < payloadTypes.Length; i++)
		{
			if (MovesSlot(pattern.Elements[i], payloadTypes[i]))
				return true;
		}
		
		return false;
	}
	
	private bool MovesSlot(PatternNode element, TypeSymbol type) =>
		element.Kind == PatternKind.Binding ? MovesValue(element, type) : MovesPayload(element, type);
	
	private bool MovesValue(PatternNode binding, TypeSymbol type) =>
		binding.Mode?.Type is TokenType.KeywordVal or TokenType.KeywordVar && !_typePool.IsCopy(type);
	
	private static Token? GetFieldName(PatternNode element) =>
		element.Field ?? (element.Kind == PatternKind.Binding ? element.CaseName : null);
	
	private bool OwnsValue(IResolvedExpressionNode value) =>
		IsDestructurable(value.Type) && !_typePool.IsCopy(value.Type) && !IsStored(value);
	
	private static bool IsStored(IResolvedExpressionNode value) => value switch
	{
		ResolvedVarExpressionNode or ResolvedGlobalExpressionNode or ResolvedTemporaryExpressionNode => true,
		ResolvedAccessExpressionNode { Member: FieldSymbol } e => IsStored(e.Target),
		ResolvedIndexerExpressionNode e => IsStored(e.Target),
		ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar } => true,
		ResolvedAssignmentExpressionNode e => IsStored(e.Left),
		_ => false
	};
}