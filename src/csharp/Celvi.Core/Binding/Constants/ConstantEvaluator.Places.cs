using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding.Constants;

public sealed partial class ConstantEvaluator
{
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
	
	internal ReferenceConstant? MovePointer(Constant pointer, Constant offset, bool isBackward) =>
		pointer is ReferenceConstant reference && offset is IntegerConstant { Value: var distance } &&
		Offset(reference.Place, isBackward ? -distance : distance) is { } moved
			? new ReferenceConstant(reference.Type, moved)
			: null;
	
	internal static IntegerConstant? MeasureDistance(Constant left, Constant right, TypeSymbol type) =>
		left is ReferenceConstant { Place: { Path: [.. var leftArray, ElementStep { Position: var end }] } last } &&
		right is ReferenceConstant
		{
			Place: { Path: [.. var rightArray, ElementStep { Position: var start }] } first
		} &&
		last.SharesRoot(first) && leftArray.SequenceEqual(rightArray)
			? new IntegerConstant(type, end - start)
			: null;
	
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
	
	private Constant? Dereference(Constant value) =>
		value is ReferenceConstant reference ? Read(reference.Place) : value;
	
	internal Constant? Index(Constant target, Constant index)
	{
		if (target is ReferenceConstant { Type: PointerType { BaseType: not ArrayType } } pointer)
			return index is IntegerConstant { Value: var offset } && Offset(pointer.Place, offset) is { } element
				? Read(element)
				: null;
		
		if (target is ReferenceConstant reference && Read(reference.Place) is { } pointee)
			target = pointee;
		
		if (index is not IntegerConstant { Value: var position } || position.Sign < 0)
			return null;
		
		if (target is StringConstant { Value: var text })
			return GetBytes(text) is { } bytes && position < bytes.Length
				? new IntegerConstant(NativeSymbols.UInt8, bytes[(int)position])
				: null;
		
		return target.Type is ArrayType array && position < array.Length ? GetElement(target, position) : null;
	}
	
	private static Constant? GetElement(Constant target, BigInteger index) => target switch
	{
		ArrayConstant array when index.Sign >= 0 && index < array.ArrayType.Length => array[index],
		ZeroConstant { Type: ArrayType array } => Constant.Zero(array.ElementType),
		_ => null
	};
	
	public static byte[]? GetBytes(object text) => text switch
	{
		StrValue str => str.Bytes,
		byte[] bytes => bytes,
		_ => null
	};
	
	private Constant? GetField(Constant value, FieldSymbol field) => value switch
	{
		RecordConstant record => record.Fields[typePool.GetFieldIndex(value.Type, field)],
		UnionConstant union => ReadUnion(union, typePool.GetFieldType(value.Type, field)),
		ZeroConstant => Constant.Zero(typePool.GetFieldType(value.Type, field)),
		_ => null
	};
	
	private Constant GetPayload(Constant value, EnumCaseSymbol enumCase, int index) => value is EnumConstant constant
		? constant.Payload[index]
		: Constant.Zero(typePool.GetPayloadTypes((EnumSymbol)value.Type, enumCase)[index]);
	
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
				return WriteUnion(current, typePool.GetFieldType(current.Type, field), path[(depth + 1)..], value);
			
			case FieldStep { Field: var field } when current is RecordConstant or ZeroConstant:
				return ReplacePart(GetFields(current), typePool.GetFieldIndex(current.Type, field), path, depth,
						value) is
					{ } fields
					? new RecordConstant(current.Type, fields)
					: null;
			
			case ElementStep { Position: var index } when ToArray(current) is { } array:
				return Replace(array[index], path, depth + 1, value) is { } element ? array.With(index, element) : null;
			
			case PayloadStep { Case: var enumCase, Position: var index } when current is not null:
				var parts = current is EnumConstant { Case: var stored } enumValue && stored == enumCase
					? enumValue.Payload
					: [..typePool.GetPayloadTypes((EnumSymbol)current.Type, enumCase).Select(Constant.Zero)];
				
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
				.Select(member => Constant.Zero(typePool.GetTypeOfMember(member)))
		];
	
	private static ArrayConstant? ToArray(Constant? value) => value switch
	{
		ArrayConstant array => array,
		ZeroConstant { Type: ArrayType type } => new ArrayConstant(type, Constant.Zero(type.ElementType)),
		_ => null
	};
}