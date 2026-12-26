using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	public bool IsExtCompatible(TypeSymbol type) => FindForeign(type) is null &&
	                                                ExtSignatureTypes.FindUnconstrained(type) is null &&
	                                                FindDestructor(type) is null && FindPlainEnum(type) is null;
	
	public TypeSymbol? FindForeign(TypeSymbol type) => FindForeign(type, []);
	
	private TypeSymbol? FindForeign(TypeSymbol type, HashSet<TypeSymbol> visited) => type switch
	{
		DynType or FStrType or FunctionType { IsExternal: false } or PointerType { BaseType: DynType } => type,
		StringType when type == NativeSymbols.Str => type,
		PointerType pointer => FindFatTarget(pointer.BaseType),
		FunctionType function => function.ParameterTypes.Append(function.ReturnType)
			.Select(part => FindForeign(part, visited))
			.FirstOrDefault(static foreign => foreign is not null),
		ArrayType or RecordSymbol or EnumSymbol or GeneratedFieldsType when visited.Add(type) => GetParts(type)
			.Select(part => FindForeign(part, visited))
			.FirstOrDefault(static foreign => foreign is not null),
		_ => null
	};
	
	private static TypeSymbol? FindFatTarget(TypeSymbol type) => type switch
	{
		DynType or FStrType or PointerType { BaseType: DynType } => type,
		PointerType pointer => FindFatTarget(pointer.BaseType),
		ArrayType array => FindFatTarget(array.ElementType),
		_ => null
	};
	
	public EnumSymbol? FindPlainEnum(TypeSymbol type) => FindPlainEnum(type, []);
	
	private EnumSymbol? FindPlainEnum(TypeSymbol type, HashSet<TypeSymbol> visited)
	{
		if (type is EnumSymbol { IsExternal: false, IsMatch: false } plainEnum)
			return plainEnum;
		
		if (!visited.Add(type))
			return null;
		
		IEnumerable<TypeSymbol> parts = type switch
		{
			EnumSymbol enumType => enumType.Cases.SelectMany(c => GetPayloadTypes(enumType, c)),
			RecordSymbol record => GetMembers(record).OfType<FieldSymbol>().Select(GetTypeOfMember),
			ArrayType array => [array.ElementType],
			FunctionType { IsExternal: true } function =>
				[..function.ParameterTypes, function.ReturnType],
			_ => []
		};
		
		return parts.Select(part => FindPlainEnum(part, visited)).FirstOrDefault(static found => found is not null);
	}
	
	public static bool TakesNullLiteral(TypeSymbol type) =>
		type is PointerType or FunctionType { IsExternal: true, Lambda: null } || type == NativeSymbols.CStr;
	
	public static bool HasNull(TypeSymbol type) =>
		TakesNullLiteral(type) || type is TypeParameterSymbol { HasNull: true };
}