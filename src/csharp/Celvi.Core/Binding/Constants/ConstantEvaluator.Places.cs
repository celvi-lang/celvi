using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
	private ReferenceConstant? FoldAddress(ResolvedUnaryOpExpressionNode node)
	{
		if (bindings.Count > 0 || FindPlace(node.Operand) is not { } place)
			return null;
		
		place.Root.IsStatic = true;
		return new ReferenceConstant(node.Type, place);
	}
	
	private Place? FindPlace(IResolvedExpressionNode node)
	{
		switch (node)
		{
			case ResolvedAccessExpressionNode { Member: FieldSymbol field } access:
				return FindTarget(access.Target)?.Then(field is LoopFieldSymbol loopField
					? FindLoopStep(loopField)
					: new FieldStep(field));
			
			case ResolvedIndexerExpressionNode indexer when indexer.Target.Type is not StringType:
				return FindElement(indexer);
			
			case ResolvedUnaryOpExpressionNode { Operation.Op: TokenType.OpStar } dereference:
				return Evaluate(dereference.Operand) is ReferenceConstant pointer ? pointer.Place : null;
			
			case ResolvedOwnExpressionNode owned:
				return FindPlace(owned.Value);
			
			default:
				return Evaluate(node) is { } value and not InvalidConstant ? new Place(new Cell(value), []) : null;
		}
	}
	
	private Place? FindTarget(IResolvedExpressionNode node)
	{
		var place = FindPlace(node);
		return place is not null && node.Type is PointerType && Read(place) is ReferenceConstant pointer
			? pointer.Place
			: place;
	}
	
	private Place? FindElement(ResolvedIndexerExpressionNode node)
	{
		if (Evaluate(node.Index) is not IntegerConstant { Value: var index })
			return null;
		
		if (node.Target.Type is PointerType { BaseType: not ArrayType })
			return Evaluate(node.Target) is ReferenceConstant pointer ? Offset(pointer.Place, index) : null;
		
		var type = node.Target.Type is PointerType { BaseType: var pointee } ? pointee : node.Target.Type;
		return SubstituteType(type) is ArrayType { Length: var length } && index.Sign >= 0 && index < length
			? FindTarget(node.Target)?.Then(new ElementStep(index))
			: null;
	}
	
	private Place? Offset(Place place, BigInteger offset)
	{
		if (offset.IsZero)
			return place;
		
		if (place.Path is not [.., ElementStep { Position: var position }] path ||
		    Read(place with { Path = path[..^1] })?.Type is not ArrayType { Length: var length } ||
		    position + offset < 0 || position + offset > length)
			return null;
		
		return place with
		{
			Path = path.SetItem(path.Length - 1, new ElementStep(position + offset)),
			IsPastEnd = position + offset == length
		};
	}
	
	internal Constant? Read(Place place)
	{
		var value = place.Root.Value;
		foreach (var step in place.Path)
		{
			value = (value, step) switch
			{
				(null, _) => null,
				(_, FieldStep { Field: var field }) => GetField(value, field),
				(_, ElementStep { Position: var index }) => GetElement(value, index),
				(_, PayloadStep { Case: var enumCase, Position: var index }) => GetPayload(value, enumCase, index),
				_ => null
			};
		}
		
		return value;
	}
	
	internal bool Write(Place place, Constant value)
	{
		if (Replace(place.Root.Value, place.Path, 0, value) is not { } written)
			return false;
		
		place.Root.Value = written;
		return true;
	}
	
	private Constant? Replace(Constant? current, ImmutableArray<PlaceStep> path, int depth, Constant value)
	{
		if (depth == path.Length)
			return value;
		
		switch (path[depth])
		{
			case FieldStep { Field: var field } when current is { Type: RecordSymbol { IsUnion: true } }:
				var member = typePool.GetTypeOfMember(FindField(current.Type, field));
				var existing = current is UnionConstant union ? ReadUnion(union, member) ?? Zero(member) : Zero(member);
				return Replace(existing, path, depth + 1, value) is { } changed ? WriteUnion(current, changed) : null;
			
			case FieldStep { Field: var field } when current is RecordConstant or ZeroConstant:
				return ReplacePart(GetFields(current), GetFieldIndex(current.Type, field), path, depth, value) is
					{ } fields
					? new RecordConstant(current.Type, fields)
					: null;
			
			case ElementStep { Position: var index } when ToArray(current) is { } array:
				return Replace(array[index], path, depth + 1, value) is { } element ? array.With(index, element) : null;
			
			case PayloadStep { Case: var enumCase, Position: var index } when current is not null:
				var parts = current is EnumConstant { Case: var stored } enumValue && stored == enumCase
					? enumValue.Payload
					: [..typePool.GetPayloadTypes((EnumSymbol)current.Type, enumCase).Select(Zero)];
				
				return ReplacePart(parts, index, path, depth, value) is { } payload
					? new EnumConstant(current.Type, enumCase, payload)
					: null;
			
			default:
				return null;
		}
	}
	
	private ImmutableArray<Constant>? ReplacePart(ImmutableArray<Constant> parts, int index,
		ImmutableArray<PlaceStep> path, int depth, Constant value) =>
		Replace(parts[index], path, depth + 1, value) is { } part ? parts.SetItem(index, part) : null;
	
	private ImmutableArray<Constant> GetFields(Constant value) => value is RecordConstant { Fields: var fields }
		? fields
		:
		[
			..typePool.GetMembers(value.Type).OfType<TypedMemberSymbol>()
				.Select(member => Zero(typePool.GetTypeOfMember(member)))
		];
	
	private static ArrayConstant? ToArray(Constant? value) => value switch
	{
		ArrayConstant array => array,
		ZeroConstant { Type: ArrayType type } => new ArrayConstant(type, Zero(type.ElementType)),
		_ => null
	};
	
	private UnionConstant? WriteUnion(Constant current, Constant member)
	{
		if (ToBytes(member) is not { } written)
			return null;
		
		if (current is not UnionConstant union || union.Bytes.Length <= written.Length)
			return new UnionConstant(current.Type, written);
		
		Interpreter.StepOver(union.Bytes.Length);
		return new UnionConstant(current.Type, [..written, ..union.Bytes[written.Length..]]);
	}
}