using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<EnumCaseSymbol, BigInteger> _caseValues = [];
	private readonly Dictionary<EnumCaseSymbol, ImmutableArray<BigInteger>> _matchValues = [];
	
	public void RegisterCaseValue(EnumCaseSymbol enumCase, BigInteger value) => _caseValues[enumCase] = value;
	
	public void RegisterMatchValues(EnumCaseSymbol enumCase, ImmutableArray<BigInteger> values) =>
		_matchValues[enumCase] = values;
	
	public IntegerType GetTagType(EnumSymbol enumType)
	{
		if (enumType.IsMatch)
			return enumType.Cases.Length <= byte.MaxValue + 1 ? NativeSymbols.UInt8 : NativeSymbols.UInt32;
		
		return IsExpanding(enumType) ? NativeSymbols.UInt8 : _tagTypes.Ask(enumType);
	}
	
	public void CheckCaseValues(EnumSymbol enumType) => _tagTypes.Ask(enumType);
	
	public BigInteger GetCaseValue(EnumSymbol enumType, EnumCaseSymbol enumCase)
	{
		if (!_caseValues.ContainsKey(enumCase) && !IsExpanding(enumType))
			_tagTypes.Ask(enumType);
		
		return _caseValues.GetValueOrDefault(enumCase, enumCase.Index);
	}
	
	public ImmutableArray<BigInteger> GetMatchValues(EnumSymbol enumType, EnumCaseSymbol enumCase)
	{
		if (!IsExpanding(enumType))
			_tagTypes.Ask(enumType);
		
		return _matchValues.GetValueOrDefault(enumCase, []);
	}
	
	public TypeSymbol GetMatchedType(EnumSymbol enumType) =>
		enumType.IsMatch ? _matchedTypes.Ask(enumType) : NativeSymbols.Invalid;
	
	public EnumCaseSymbol? FindCase(EnumSymbol enumType, BigInteger value) => enumType.IsMatch
		? enumType.Cases.FirstOrDefault(enumCase => GetMatchValues(enumType, enumCase).Contains(value)) ??
		  GetElseCase(enumType)
		: enumType.Cases.FirstOrDefault(enumCase => GetCaseValue(enumType, enumCase) == value);
	
	public static EnumCaseSymbol? GetElseCase(EnumSymbol enumType) =>
		enumType.Cases.FirstOrDefault(static enumCase => enumCase.Node.Else is not null);
	
	public ImmutableArray<TypeSymbol> GetPayloadTypes(EnumSymbol enumType, EnumCaseSymbol enumCase)
	{
		if (!enumCase.Fields.All(_memberTypes.ContainsKey))
			GetFields(enumType);
		
		if (openView is not null && enumType.IsGenericInstance && !enumCase.Fields.All(_memberTypes.ContainsKey))
			RegisterSubstitutedFields(enumType);
		
		return [..enumCase.Fields.Select(GetPayloadType)];
	}
	
	public IReadOnlyList<EnumCaseSymbol> GetCases(EnumSymbol enumType) => openView is { } view
		? [..enumType.Cases.Where(enumCase => !view.Hides(enumCase.Node))]
		: enumType.Cases;
	
	public IEnumerable<FieldSymbol> GetPayloadFields(EnumSymbol enumType)
	{
		GetFields(enumType);
		return enumType.Cases.SelectMany(static enumCase => enumCase.Fields);
	}
	
	private TypeSymbol GetPayloadType(FieldSymbol field) =>
		_memberTypes.GetValueOrDefault(field) ?? NativeSymbols.Invalid;
	
	private TypeSymbol FindMatchedType(EnumSymbol enumType)
	{
		var matchedType = enumType.IsGenericInstance
			? Substitute(GetMatchedType((EnumSymbol)enumType.Definition),
				CreateMap(enumType.Definition.TypeParameters, enumType.TypeArguments))
			: Declarations!.ResolveMatchedType(enumType);
		
		ConversionTable.Add(new MatchConversion(matchedType, enumType));
		if (matchedType is IntegerStorageType or PointerType || matchedType == NativeSymbols.Bool ||
		    matchedType == NativeSymbols.CStr)
			ConversionTable.Add(new MatchConversion(enumType, matchedType));
		
		return matchedType;
	}
	
	private IntegerType FindTagType(EnumSymbol enumType)
	{
		if (!enumType.IsGenericInstance)
			return Declarations!.ResolveCaseValues(enumType);
		
		var definition = (EnumSymbol)enumType.Definition;
		var copies = ExpandEnumInstance(enumType);
		if (definition.IsMatch)
		{
			for (var i = 0; i < enumType.Cases.Length; i++)
				RegisterMatchValues(enumType.Cases[i], i < definition.Cases.Length
					? GetMatchValues(definition, definition.Cases[i])
					: copies[i - definition.Cases.Length].Values);
			
			return GetTagType(enumType);
		}
		
		List<BigInteger> values = [..definition.Cases.Select(enumCase => GetCaseValue(definition, enumCase))];
		var next = values.Count == 0 ? BigInteger.Zero : values.Max() + 1;
		foreach (var _ in copies)
			values.Add(next++);
		
		for (var i = 0; i < values.Count; i++)
			RegisterCaseValue(enumType.Cases[i], values[i]);
		
		return GetInstanceTag(enumType, definition, copies, values);
	}
	
	public void AddEnumOperations(EnumSymbol enumType)
	{
		if (enumType.HasPayload)
			return;
		
		OperatorRegistry.Create(new NativeImpl(TokenType.OpEqualEqual, NativeSymbols.Bool, enumType, enumType));
		OperatorRegistry.Create(new NativeImpl(TokenType.OpBangEqual, NativeSymbols.Bool, enumType, enumType));
		if (enumType.IsMatch)
			return;
		
		foreach (var integerType in NativeSymbols.PureIntegerTypes)
		{
			ConversionTable.Add(new EnumConversion(enumType, integerType));
			ConversionTable.Add(new EnumConversion(integerType, enumType));
		}
	}
	
	public void RegisterConversions(TypeSymbol type)
	{
		if (type is not EnumSymbol enumType)
			return;
		
		_ = enumType.Listed;
		if (enumType.IsMatch)
			GetMatchedType(enumType);
		
		if (enumType.IsGenericInstance)
			GetFields(enumType);
	}
	
	private IntegerType GetInstanceTag(EnumSymbol instance, EnumSymbol definition, IReadOnlyList<CaseCopy> copies,
		List<BigInteger> values)
	{
		if (copies.Count == 0)
			return GetTagType(definition);
		
		if (definition.Node.TagType is null)
			return FindSmallestTag(values);
		
		var tagType = GetTagType(definition);
		foreach (var (copy, value) in copies.Zip(values.Skip(definition.Cases.Length)))
		{
			if (Declarations!.Evaluator.Arithmetic.Fits(value, tagType))
				continue;
			
			AddInstanceError(instance, copy.Case.Node.Identifier.SourceLocation,
				$"'{copy.Case.Name}' is {value}, which doesn't fit in '{tagType.Name}'");
		}
		
		return tagType;
	}
	
	public IntegerType FindSmallestTag(IReadOnlyList<BigInteger> values)
	{
		IntegerType[] candidates = values.Any(static value => value.Sign < 0)
			? [NativeSymbols.Int8, NativeSymbols.Int16, NativeSymbols.Int32, NativeSymbols.Int64]
			: [NativeSymbols.UInt8, NativeSymbols.UInt16, NativeSymbols.UInt32, NativeSymbols.UInt64];
		
		return candidates.FirstOrDefault(type =>
			       values.All(value => Declarations!.Evaluator.Arithmetic.Fits(value, type)))
		       ?? NativeSymbols.Int128;
	}
}