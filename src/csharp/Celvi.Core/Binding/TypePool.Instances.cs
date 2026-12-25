using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private void Complete(TypeSymbol type)
	{
		if (type is NamedTypeSymbol { IsGenericInstance: true } instance)
			CompleteInstance(instance);
		else if (type is NamedTypeSymbol)
		{
			TypeCompleter?.Invoke(type);
			Reads?.Recall((AnswerKind.Completion, type));
		}
	}
	
	public void CompleteGenericInstance(TypeSymbol type)
	{
		if (type is not NamedTypeSymbol { IsGenericInstance: true } instance)
			return;
		
		InvalidateConformanceCache();
		CompleteInstance(instance);
	}
	
	public TypeSymbol Instantiate(NamedTypeSymbol definition, ImmutableArray<TypeSymbol> typeArguments)
	{
		if (typeArguments.Any(static argument => argument is InvalidType))
			return NativeSymbols.Invalid;
		
		if (typeArguments.SequenceEqual(definition.TypeParameters))
			return definition;
		
		var instances = _instances.GetOrAdd(definition);
		if (instances.Find(instance => instance.TypeArguments.SequenceEqual(typeArguments)) is { } existing)
			return existing;
		
		var statics = definition.StaticFields
			.Select(static field => new GlobalSymbol(field.Syntax, field.Visibility) { Definition = field })
			.ToImmutableArray();
		
		var shown = CountShownArguments(definition.TypeParameters, typeArguments);
		NamedTypeSymbol created = definition switch
		{
			RecordSymbol record => new RecordSymbol(record, typeArguments, record.Members.Select(CopyMember), shown)
			{
				StaticFields = statics,
				Expand = record.Node.Forms.IsEmpty ? null : FindInstanceMembers
			},
			EnumSymbol enumType => new EnumSymbol(enumType, typeArguments, enumType.Cases.Select(CopyCase), shown)
			{
				StaticFields = statics,
				Expand = enumType.CaseForms.IsEmpty ? null : FindInstanceMembers
			},
			_ => throw new InvalidOperationException()
		};
		
		foreach (var field in statics)
			field.ContainingType = created;
		
		instances.Add(created);
		return created;
	}
	
	private InstanceMembers? FindInstanceMembers(NamedTypeSymbol instance)
	{
		if (_instanceMembers.TryGetValue(instance, out var members))
		{
			Reads?.Recall((AnswerKind.Completion, (TypeSymbol)instance));
			return members;
		}
		
		if (_expandingInstances.Contains(instance))
			return null;
		
		_expandingInstances.Add(instance);
		try
		{
			RegisterWrittenTypes(instance);
			return _instanceMembers[instance] = Track((AnswerKind.Completion, (TypeSymbol)instance),
				() => CreateInstanceMembers(instance));
		}
		finally
		{
			_expandingInstances.Remove(instance);
		}
	}
	
	private InstanceMembers CreateInstanceMembers(NamedTypeSymbol instance)
	{
		if (instance is EnumSymbol enumType)
			return new([], [..enumType.Cases, ..CreateCopies(enumType).Select(static copy => copy.Case)],
				instance.StaticFields, instance.Properties);
		
		var record = (RecordSymbol)instance;
		var copies = CreateCopies(record);
		foreach (var global in copies.Select(static copy => copy.Member).OfType<GlobalSymbol>())
			global.ContainingType = record;
		
		var nodes = record.Node.Members;
		return new(PlaceCopies(record.Members, nodes, copies), [], PlaceCopies(record.StaticFields, nodes, copies),
			PlaceCopies(record.Properties, nodes, copies));
	}
	
	private void RegisterWrittenTypes(NamedTypeSymbol instance)
	{
		var map = CreateMap(instance.Definition.TypeParameters, instance.TypeArguments);
		if (instance is EnumSymbol { Definition: EnumSymbol definition } enumType)
		{
			for (var i = 0; i < definition.Cases.Length; i++)
			{
				var payloadTypes = GetPayloadTypes(definition, definition.Cases[i]);
				for (var j = 0; j < payloadTypes.Length; j++)
					RegisterPayloadField(enumType.Cases[i].Fields[j], Substitute(payloadTypes[j], map));
			}
			
			return;
		}
		
		var fields = ((RecordSymbol)instance).Members
			.OfType<FieldSymbol>()
			.Where(static field => field.Copy is null)
			.FirstOfEach(static field => field.Name)
			.ToDictionary(static field => field.Name);
		
		foreach (var field in GetMembers(instance.Definition).OfType<FieldSymbol>())
			RegisterFieldType(fields[field.Name], Substitute(GetTypeOfMember(field), map));
	}
	
	private static ImmutableArray<TMember> PlaceCopies<TMember>(ImmutableArray<TMember> written,
		ImmutableArray<IDeclarationNode> nodes, IReadOnlyList<InstanceCopy> copies) where TMember : Symbol
	{
		var pending = new Queue<InstanceCopy>(copies.Where(static copy => copy.Member is TMember));
		var placed = ImmutableArray.CreateBuilder<TMember>(written.Length + pending.Count);
		foreach (var member in written)
		{
			var position = GetMemberNode(member) is { } node ? nodes.IndexOf(node) : -1;
			while (pending.TryPeek(out var copy) && copy.Slot <= position)
				placed.Add((TMember)pending.Dequeue().Member);
			
			placed.Add(member);
		}
		
		placed.AddRange(pending.Select(static copy => (TMember)copy.Member));
		return placed.ToImmutable();
	}
	
	private static IDeclarationNode? GetMemberNode(Symbol member) => member switch
	{
		FieldSymbol field => field.Node,
		MethodSymbol method => method.Function.Syntax,
		GlobalSymbol global => global.Syntax,
		PropertySymbol property => property.Node,
		_ => null
	};
	
	public Symbol? FindFormCopy(TypeSymbol instance, Symbol form,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active) => instance is RecordSymbol record
		? FindFormCopy(GetInstanceCopies(record), form, active)
		: null;
	
	public static Symbol? FindFormCopy(IEnumerable<Symbol> copies, Symbol form,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> active) => copies.FirstOrDefault(copy => copy switch
	{
		FunctionSymbol function => function.Form == form && function.Copy?.Binding?.Matches(active) == true,
		GlobalSymbol global => global.Definition == form && global.Copy?.Matches(active) == true,
		FieldSymbol field => form is FieldSymbol { Copy: null } && field.Node == ((FieldSymbol)form).Node &&
		                     field.Copy?.Matches(active) == true,
		_ => false
	});
	
	public IEnumerable<Symbol> GetInstanceCopies(RecordSymbol instance) =>
		ExpandInstance(instance).SelectMany(static copy => GetCopies(copy.Member));
	
	public static IEnumerable<Symbol> GetCopies(MemberCopies copies) =>
	[
		..copies.Functions.SelectMany(GetCopies),
		..copies.Properties.SelectMany(GetCopies),
		..copies.Constants,
		..copies.Constructors
	];
	
	private static IEnumerable<Symbol> GetCopies(Symbol member) => member switch
	{
		MethodSymbol method => [method.Function],
		PropertySymbol property => GetAccessorFunctions(property),
		_ => [member]
	};
	
	private static MemberSymbol CopyMember(MemberSymbol member) =>
		member is FieldSymbol field ? CopyField(field) : member;
	
	private static EnumCaseSymbol CopyCase(EnumCaseSymbol enumCase) =>
		new(enumCase.Node, enumCase.Index, enumCase.Fields.Select(CopyField));
	
	private static FieldSymbol CopyField(FieldSymbol field) => new(field.Name, field.Node, field.IsMutable);
	
	private void CompleteInstance(NamedTypeSymbol instance)
	{
		if (_completedInstances.Contains(instance) || _expandingInstances.Contains(instance))
			return;
		
		instance.Expand?.Invoke(instance);
		if (!_completedInstances.Add(instance))
			return;
		
		Track((AnswerKind.Completion, (TypeSymbol)instance), () => RegisterInstance(instance));
	}
	
	private bool RegisterInstance(NamedTypeSymbol instance)
	{
		RegisterWrittenTypes(instance);
		var map = CreateMap(instance.Definition.TypeParameters, instance.TypeArguments);
		switch (instance)
		{
			case RecordSymbol record:
				CompleteRecordInstance(record, (RecordSymbol)record.Definition);
				break;
			
			case EnumSymbol enumType:
				CompleteEnumInstance(enumType, (EnumSymbol)enumType.Definition, map);
				break;
		}
		
		return true;
	}
	
	private void CompleteRecordInstance(RecordSymbol instance, RecordSymbol definition)
	{
		foreach (var copy in ExpandInstance(instance))
		{
			if (copy.Member is FieldSymbol field)
				RegisterFieldType(field, copy.Type!);
		}
		
		foreach (var field in instance.Members.OfType<FieldSymbol>())
		{
			if (FindTypeOfMember(field) is { } type)
				RegisterMember(instance, field, type);
		}
		
		RegisterRecord(instance);
		foreach (var constructor in GetBodyConstructors(definition))
			AddConstructor(instance, InstantiateFunction(constructor, instance.TypeArguments));
		
		foreach (var copy in ExpandInstance(instance))
		{
			if (copy.Member is FunctionSymbol { Kind: FunctionKind.Constructor } constructor &&
			    FunctionInfos?.Invoke(constructor) is { } info)
				AddConstructor(instance, InstantiateFunction(info, instance.TypeArguments));
		}
		
		AddBlockConstructorCopies(instance);
		if (GetDestructor(definition) is { } destructor)
			SetDestructor(instance, InstantiateFunction(destructor, instance.TypeArguments));
	}
	
	private void AddBlockConstructorCopies(RecordSymbol instance)
	{
		var blocks = _memberBlocks.Select(static block => block.Impl)
			.Where(impl => impl.Node.Forms.Any(static form => form is ConstructorNode) && IsBlockOf(impl, instance))
			.Distinct()
			.ToList();
		
		foreach (var block in blocks)
		{
			if (BindBlock(block, GetShapeArguments(instance)) is not { } bound ||
			    !Satisfies(block.TypeParameters, bound))
				continue;
			
			foreach (var constructor in ExpandImpl(block, instance).Constructors)
			{
				if (FunctionInfos?.Invoke(constructor) is { } info)
					AddConstructor(instance, InstantiateFunction(info, bound));
			}
		}
	}
	
	private void CompleteEnumInstance(EnumSymbol instance, EnumSymbol definition,
		Dictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var copies = ExpandEnumInstance(instance);
		foreach (var (copy, payload, _, _) in copies)
		{
			for (var j = 0; j < payload.Length; j++)
				RegisterPayloadField(copy.Fields[j], payload[j]);
		}
		
		if (definition.IsMatch)
		{
			RegisterMatchEnum(instance, Substitute(GetMatchedType(definition), map),
			[
				..definition.Cases.Select(enumCase => GetMatchValues(definition, enumCase)),
				..copies.Select(static copy => copy.Values)
			]);
			
			return;
		}
		
		List<BigInteger> values = [..definition.Cases.Select(enumCase => GetCaseValue(definition, enumCase))];
		var next = values.Count == 0 ? BigInteger.Zero : values.Max() + 1;
		foreach (var _ in copies)
			values.Add(next++);
		
		RegisterEnum(instance, GetInstanceTag(instance, definition, copies, values), values);
		
		if (!instance.HasPayload)
			RegisterEnumConversions(instance);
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
			if (IntegerFits!(value, tagType))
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
		
		return candidates.FirstOrDefault(type => values.All(value => IntegerFits!(value, type)))
		       ?? NativeSymbols.Int128;
	}
	
	public TypeSymbol? GetDefaultArgument(TypeParameterSymbol parameter) =>
		parameter.DefaultArgument ?? (parameter.DeclaresDefault ? DefaultResolver?.Invoke(parameter) : null);
	
	public int CountShownArguments(ImmutableArray<TypeParameterSymbol> parameters,
		ImmutableArray<TypeSymbol> arguments)
	{
		var map = CreateMap(parameters, arguments);
		var shown = arguments.Length;
		while (shown > 0 && shown <= parameters.Length && IsHiddenArgument(parameters, arguments, shown - 1, map))
			shown--;
		
		return shown;
	}
	
	private bool IsHiddenArgument(ImmutableArray<TypeParameterSymbol> parameters, ImmutableArray<TypeSymbol> arguments,
		int index, Dictionary<TypeParameterSymbol, TypeSymbol> map) =>
		GetDefaultArgument(parameters[index]) is { } fallback
			? Substitute(fallback, map) == arguments[index]
			: InferDerived(parameters, [..arguments.Take(index)]) == arguments[index];
	
	private TypeSymbol? InferDerived(ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> known)
	{
		if (!parameters[known.Count].IsDerived)
			return null;
		
		var inferred = new TypeSymbol?[parameters.Length];
		for (var i = 0; i < known.Count; i++)
			inferred[i] = known[i];
		
		new TypeInference(this).InferFromBounds(parameters, inferred);
		var isOwnInstance = known.Select((argument, i) => argument == parameters[i]).All(static same => same);
		return inferred[known.Count] ?? (isOwnInstance ? parameters[known.Count] : null);
	}
	
	public static int CountRequiredArguments(ImmutableArray<TypeParameterSymbol> parameters) =>
		parameters.Count(static parameter => parameter is { DeclaresDefault: false, IsDerived: false });
	
	public ImmutableArray<TypeSymbol>? CompleteArguments(ImmutableArray<TypeParameterSymbol> parameters,
		IReadOnlyList<TypeSymbol> arguments, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? outer = null) =>
		CompleteArguments(parameters, arguments, outer, out _);
	
	public ImmutableArray<TypeSymbol>? CompleteArguments(ImmutableArray<TypeParameterSymbol> parameters,
		IReadOnlyList<TypeSymbol> arguments, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>? outer,
		out TypeParameterSymbol? uninferred)
	{
		uninferred = null;
		if (arguments.Count > parameters.Length)
			return null;
		
		var completed = arguments.ToList();
		while (completed.Count < parameters.Length)
		{
			if ((FindPinnedArgument(parameters[completed.Count], outer) ?? InferDerived(parameters, completed)) is
			    { } inferred)
			{
				completed.Add(inferred);
				continue;
			}
			
			if (GetDefaultArgument(parameters[completed.Count]) is not { } fallback)
			{
				uninferred = parameters[completed.Count] is { IsDerived: true } derived &&
				             arguments.Count >= CountRequiredArguments(parameters)
					? derived
					: null;
				
				return null;
			}
			
			var map = MapKnownArguments(parameters, completed);
			foreach (var (parameter, argument) in outer ?? new Dictionary<TypeParameterSymbol, TypeSymbol>())
				map[parameter] = argument;
			
			completed.Add(Substitute(fallback, map));
		}
		
		return [..completed];
	}
	
	public Dictionary<TypeParameterSymbol, TypeSymbol> MapKnownArguments(
		ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> known)
	{
		var map = CreateMap(parameters, known);
		if (!parameters.Skip(known.Count).Any(static parameter => parameter.IsDerived))
			return map;
		
		var inferred = new TypeSymbol?[parameters.Length];
		for (var i = 0; i < known.Count; i++)
			inferred[i] = known[i];
		
		new TypeInference(this).InferFromBounds(parameters, inferred);
		for (var i = known.Count; i < parameters.Length; i++)
		{
			if (parameters[i].IsDerived && inferred[i] is { } argument)
				map[parameters[i]] = argument;
		}
		
		return map;
	}
	
	public TypeSymbol? FindDefaultArgument(ImmutableArray<TypeParameterSymbol> parameters,
		IReadOnlyList<TypeSymbol?> arguments, int index)
	{
		if (GetDefaultArgument(parameters[index]) is not { } fallback)
			return null;
		
		var map = parameters
			.Select((parameter, i) => (parameter, Argument: arguments[i] ?? NativeSymbols.Invalid, IsKnown: i < index ||
				parameter.IsDerived))
			.Where(static entry => entry.IsKnown)
			.ToDictionary(static entry => entry.parameter, static entry => entry.Argument);
		
		var argument = Substitute(fallback, map);
		return ContainsInvalid(argument) ? null : argument;
	}
	
	public static Dictionary<TypeParameterSymbol, TypeSymbol> CreateMap(
		IReadOnlyList<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> arguments) =>
		parameters.Zip(arguments).ToDictionary(static pair => pair.First, static pair => pair.Second);
	
	public static bool ContainsInvalid(TypeSymbol type) => type switch
	{
		InvalidType => true,
		NamedTypeSymbol named => named.TypeArguments.Any(ContainsInvalid),
		PointerType pointer => ContainsInvalid(pointer.BaseType),
		ArrayType array => ContainsInvalid(array.ElementType),
		FStrType fstr => ContainsInvalid(fstr.Value),
		FunctionType function => function.ParameterTypes.Append(function.ReturnType).Any(ContainsInvalid),
		_ => false
	};
	
	public static IEnumerable<TypeParameterSymbol> FindTypeParameters(TypeSymbol type) => type switch
	{
		TypeParameterSymbol parameter => [parameter],
		DynType { Parameter: { } parameter } => [parameter],
		DynType { Instance: { } trait } => FindTypeParameters(trait),
		DynType { Function: { } function } => FindTypeParameters(function),
		TraitType trait => trait.Arguments.SelectMany(FindTypeParameters),
		FStrType fstr => FindTypeParameters(fstr.Value),
		NamedTypeSymbol named => named.TypeArguments.SelectMany(FindTypeParameters),
		PointerType pointer => FindTypeParameters(pointer.BaseType),
		ArrayType { LengthParameter: { } length } array => FindTypeParameters(array.ElementType).Append(length),
		ArrayType array => FindTypeParameters(array.ElementType),
		FunctionType { Lambda: { } lambda } function => function.ParameterTypes.Append(function.ReturnType)
			.Concat(GetLambdaArguments(lambda))
			.SelectMany(FindTypeParameters)
			.ToOrderedSet(),
		FunctionType function => function.ParameterTypes.Append(function.ReturnType).SelectMany(FindTypeParameters),
		ClosureType closure => closure.CaptureTypes
			.SelectMany(FindTypeParameters)
			.Concat(FindTypeParameters(closure.Signature))
			.Concat(GetLambdaArguments(closure.Function).SelectMany(FindTypeParameters))
			.ToOrderedSet(),
		_ => []
	};
	
	private static IEnumerable<TypeSymbol> GetLambdaArguments(FunctionInfo function) =>
		function.TypeArguments.IsDefaultOrEmpty ? function.Symbol.TypeParameters : function.TypeArguments;
	
	public static bool ContainsTypeParameters(TypeSymbol type) => type switch
	{
		TypeParameterSymbol or DynType { Parameter: not null } => true,
		DynType { Instance: { } trait } => ContainsTypeParameters(trait),
		DynType { Function: { } function } => ContainsTypeParameters(function),
		TraitType trait => trait.Arguments.Any(ContainsTypeParameters),
		FStrType fstr => ContainsTypeParameters(fstr.Value),
		NamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameters),
		PointerType pointer => ContainsTypeParameters(pointer.BaseType),
		ArrayType array => array.LengthParameter is not null || ContainsTypeParameters(array.ElementType),
		GeneratedFieldsType generated => ContainsTypeParameters(generated.Owner),
		FunctionType { Lambda: { } lambda } function => function.ParameterTypes.Append(function.ReturnType)
			.Concat(GetLambdaArguments(lambda))
			.Any(ContainsTypeParameters),
		FunctionType function => function.ParameterTypes.Append(function.ReturnType).Any(ContainsTypeParameters),
		ClosureType closure => closure.CaptureTypes.Any(ContainsTypeParameters) ||
		                       ContainsTypeParameters(closure.Signature) ||
		                       GetLambdaArguments(closure.Function).Any(ContainsTypeParameters),
		_ => false
	};
	
	public TypeSymbol RemoveNarrowing(TypeSymbol type)
	{
		var origins = FindTypeParameters(type)
			.Where(static parameter => parameter.Origin is not null)
			.Distinct()
			.ToDictionary(static parameter => parameter, static TypeSymbol (parameter) => parameter.Origin!);
		
		return Substitute(type, origins);
	}
	
	public TypeSymbol Substitute(TypeSymbol type, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) =>
		map.Count == 0 && !ContainsDerived(type) || !ContainsTypeParameters(type)
			? type
			: type switch
			{
				TypeParameterSymbol parameter => SubstituteParameter(parameter, map),
				DynType { Parameter: { } parameter } => map.GetValueOrDefault(parameter) switch
				{
					TraitType argument => GetDynType(argument),
					TypeParameterSymbol argument => GetDynType(argument),
					FunctionType argument => GetDynType(argument),
					InvalidType argument => argument,
					_ => type
				},
				DynType { Instance: { } trait } => GetDynType(SubstituteTrait(trait, map)),
				DynType { Function: { } function } => GetDynType(SubstituteFunctionType(function, map)),
				TraitType trait => SubstituteTrait(trait, map),
				FStrType fstr => Substitute(fstr.Value, map) switch
				{
					DynType dyn => GetFStrType(dyn),
					var substituted => substituted
				},
				NamedTypeSymbol named => Instantiate(named.Definition,
					[..named.TypeArguments.Select(argument => Substitute(argument, map))]),
				PointerType pointer => GetPointerType(Substitute(pointer.BaseType, map), pointer.IsReadOnly),
				ArrayType { LengthParameter: { } length } array =>
					GetArrayType(Substitute(array.ElementType, map), SubstituteParameter(length, map)),
				ArrayType array => GetArrayType(Substitute(array.ElementType, map), array.Length),
				FunctionType { Lambda: { } lambda, Shared: { } shared, LambdaName: { } name } => GetLambdaType(
					SubstituteFunctionType(shared, map), SubstituteLambda(lambda, map), name),
				FunctionType function => SubstituteFunctionType(function, map),
				ClosureType closure => SubstituteClosure(closure, map),
				GeneratedFieldsType generated =>
					GetGeneratedFieldsType((RecordSymbol)Substitute(generated.Owner, map), generated.Fields),
				_ => type
			};
	
	private ClosureType SubstituteClosure(ClosureType closure, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		return GetClosureType(SubstituteLambda(closure.Function, map),
			[..closure.CaptureTypes.Select(type => Substitute(type, map))],
			SubstituteFunctionType(closure.Signature, map), closure.DefinitionName);
	}
	
	private FunctionInfo SubstituteLambda(FunctionInfo function,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) =>
		function.Symbol.TypeParameters.IsEmpty
			? function
			: InstantiateFunction(function,
				[..GetLambdaArguments(function).Select(argument => Substitute(argument, map))]);
	
	public bool TryUnify(TypeSymbol first, TypeSymbol second, OrderedSet<TypeParameterSymbol> variables,
		Dictionary<TypeParameterSymbol, TypeSymbol> bindings)
	{
		first = Substitute(first, bindings);
		second = Substitute(second, bindings);
		if (first == second)
			return true;
		
		if (first is TypeParameterSymbol variable && variables.Contains(variable))
			return second is TypeParameterSymbol later && variables.IndexOf(later) > variables.IndexOf(variable)
				? Bind(later, first, bindings)
				: Bind(variable, second, bindings);
		
		if (second is TypeParameterSymbol other && variables.Contains(other))
			return Bind(other, first, bindings);
		
		return (first, second) switch
		{
			(NamedTypeSymbol a, NamedTypeSymbol b) => a.Definition == b.Definition &&
			                                          TryUnify(a.TypeArguments, b.TypeArguments, variables, bindings),
			(PointerType a, PointerType b) => a.IsReadOnly == b.IsReadOnly &&
			                                  TryUnify(a.BaseType, b.BaseType, variables, bindings),
			(ArrayType a, ArrayType b) => TryUnify(GetLengthArgument(a), GetLengthArgument(b), variables, bindings) &&
			                              TryUnify(a.ElementType, b.ElementType, variables, bindings),
			(FunctionType a, FunctionType b) => a.IsExternal == b.IsExternal &&
			                                    a.IsVariadic == b.IsVariadic &&
			                                    a.HasVariadicParameter == b.HasVariadicParameter &&
			                                    ReturnsAlike(a, b) &&
			                                    TryUnify([..a.ParameterTypes, a.ReturnType],
				                                    [..b.ParameterTypes, b.ReturnType], variables, bindings),
			(TraitType a, TraitType b) => a.Trait == b.Trait && TryUnify(a.Arguments, b.Arguments, variables, bindings),
			(DynType { Instance: { } a }, DynType { Instance: { } b }) => TryUnify(a, b, variables, bindings),
			(DynType { Function: { } a }, DynType { Function: { } b }) => TryUnify(a, b, variables, bindings),
			(FStrType a, FStrType b) => TryUnify(a.Value, b.Value, variables, bindings),
			_ => false
		};
	}
	
	private static bool ReturnsAlike(FunctionType first, FunctionType second) =>
		first.ReturnType == NativeSymbols.Void == (second.ReturnType == NativeSymbols.Void);
	
	private FunctionType SubstituteFunctionType(FunctionType function,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) => GetFunctionType(function.IsExternal,
		function.ParameterTypes.Select(type => Substitute(type, map)), Substitute(function.ReturnType, map),
		function.IsVariadic, function.HasVariadicParameter);
	
	private (TypeSymbol[] Types, ParameterMode[] Modes) SubstituteParameters(ImmutableArray<TypeSymbol> types,
		IReadOnlyList<ParameterMode> modes, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var substitutedTypes = new TypeSymbol[types.Length];
		var substitutedModes = new ParameterMode[types.Length];
		for (var i = 0; i < types.Length; i++)
		{
			var mode = i < modes.Count ? modes[i] : ParameterMode.Value;
			var type = Substitute(types[i], map);
			if (mode == ParameterMode.Imm && types[i] is TypeParameterSymbol)
				type = GetPassedType(type, mode);
			
			substitutedTypes[i] = type;
			substitutedModes[i] = mode;
		}
		
		return (substitutedTypes, substitutedModes);
	}
	
	private bool TryUnify(ImmutableArray<TypeSymbol> first, ImmutableArray<TypeSymbol> second,
		OrderedSet<TypeParameterSymbol> variables, Dictionary<TypeParameterSymbol, TypeSymbol> bindings) =>
		first.Length == second.Length &&
		first.Zip(second).All(pair => TryUnify(pair.First, pair.Second, variables, bindings));
	
	private bool Bind(TypeParameterSymbol variable, TypeSymbol type,
		Dictionary<TypeParameterSymbol, TypeSymbol> bindings)
	{
		if (FindTypeParameters(type).Contains(variable))
			return false;
		
		var binding = new Dictionary<TypeParameterSymbol, TypeSymbol> { [variable] = type };
		foreach (var key in bindings.Keys.ToList())
			bindings[key] = Substitute(bindings[key], binding);
		
		bindings[variable] = type;
		return true;
	}
	
	public FunctionSignature SubstituteSignature(FunctionSignature signature,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		var (types, modes) = SubstituteParameters(signature.ParameterTypes, signature.ParameterModes, map);
		return new(types, Substitute(signature.ReturnType, map), signature.IsVariadic, modes,
			signature.HasVariadicParameter, signature.Defaults);
	}
	
	public FunctionInfo InstantiateFunction(FunctionInfo function, ImmutableArray<TypeSymbol> typeArguments)
	{
		var parameters = function.Symbol.TypeParameters;
		if (parameters.IsEmpty || typeArguments.SequenceEqual(parameters))
			return function.TypeArguments.IsDefaultOrEmpty ? function : GetGenericDefinition(function.Symbol);
		
		var definition = function.TypeArguments.IsDefaultOrEmpty ? function : GetGenericDefinition(function.Symbol);
		_genericFunctions[definition.Symbol] = definition;
		var instances = _functionInstances.GetOrAdd(definition.Symbol);
		var index = instances.FindIndex(instance => instance.TypeArguments.SequenceEqual(typeArguments));
		if (index >= 0)
			return instances[index];
		
		var map = CreateMap(parameters, typeArguments);
		var signature = definition.Signature;
		var instantiated = definition with
		{
			MangledName = null,
			MangledBase = null,
			Signature = SubstituteSignature(signature, map),
			TypeArguments = typeArguments,
			Declared = signature
		};
		
		instances.Add(instantiated);
		return instantiated;
	}
	
	public FunctionInfo GetGenericDefinition(FunctionSymbol function) => _genericFunctions[function];
	
	public FunctionInfo SubstituteFunction(FunctionInfo function,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
	{
		if (function.Symbol.TypeParameters.IsEmpty)
			return function;
		
		IEnumerable<TypeSymbol> arguments = function.TypeArguments.IsDefaultOrEmpty
			? function.Symbol.TypeParameters
			: function.TypeArguments;
		
		return InstantiateFunction(function, [..arguments.Select(argument => Substitute(argument, map))]);
	}
	
	public Constant SubstituteConstant(Constant constant, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map) =>
		map.Count == 0
			? constant
			: MapConstant(constant, type => Substitute(type, map), function => SubstituteFunction(function, map));
	
	public static Constant MapConstant(Constant constant, Func<TypeSymbol, TypeSymbol> mapType,
		Func<FunctionInfo, FunctionInfo> mapFunction)
	{
		var type = mapType(constant.Type);
		var parts = constant is ReferenceConstant { IsStatic: false } ? [] : constant.Children;
		ImmutableArray<Constant> mapped = [..parts.Select(part => MapConstant(part, mapType, mapFunction))];
		if (constant is FunctionConstant function)
			return new FunctionConstant(mapFunction(function.Function), type);
		
		if (type == constant.Type && mapped.SequenceEqual(parts))
			return constant;
		
		return constant switch
		{
			RecordConstant => new RecordConstant(type, mapped),
			ArrayConstant => new ArrayConstant((ArrayType)type, mapped),
			EnumConstant c => new EnumConstant(type, c.Case, mapped),
			ReferenceConstant { Place: var place } when mapped is [var root] => new ReferenceConstant(type,
				place with { Root = new Cell(root) { IsStatic = true } }),
			IntegerConstant c => new IntegerConstant(type, c.Value),
			FloatConstant c => new FloatConstant(type, c.Value) { Bits = c.Bits },
			NullConstant => new NullConstant(type),
			StringConstant c => new StringConstant(type, c.Value),
			EnumTagConstant c => new EnumTagConstant(type, c.Tag),
			UnionConstant c => new UnionConstant(type, c.Bytes),
			ZeroConstant => new ZeroConstant(type),
			_ => constant
		};
	}
	
	public Func<IResolvedExpressionNode, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>, TemplateBinding?,
		Constant?>? FoldParametric { get; set; }
	
	public Func<IResolvedExpressionNode, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol>, TemplateBinding?,
		StaticFault?>? FindParametricFault { get; set; }
	
	public void RegisterGenericGlobal(GlobalInfo definition) => _genericGlobals[definition.Symbol] = definition;
	
	public GlobalInfo InstantiateGlobal(GlobalSymbol global, ModuleIndex? modules)
	{
		if (_globalInstances.TryGetValue(global, out var existing))
		{
			Reads?.Recall((AnswerKind.Global, global));
			return existing;
		}
		
		return Track((AnswerKind.Global, global), () => CreateGlobalInstance(global, modules));
	}
	
	private GlobalInfo CreateGlobalInstance(GlobalSymbol global, ModuleIndex? modules)
	{
		var instance = (NamedTypeSymbol)global.ContainingType!;
		var definition = _genericGlobals[global.Definition!];
		var map = global.Copy?.Substitution ?? CreateMap(instance.Definition.TypeParameters, instance.TypeArguments);
		var type = Substitute(definition.Type, map);
		var (value, fault) = FindInstanceValue(definition.Value, type, map, global.Copy, definition.File,
			ContainsTypeParameters(instance));
		
		var mangledBase = global.Copy is null ? definition.MangledName : $"{definition.MangledName}.{global.Name}";
		var instantiated = definition with
		{
			MangledName = Mangling.MangleInstantiation(mangledBase, instance.TypeArguments, modules),
			Symbol = global,
			Type = type,
			Value = value,
			Fault = fault
		};
		
		_globalInstances[global] = instantiated;
		return instantiated;
	}
	
	public InstanceValue FindInstanceValue(Constant? value, TypeSymbol type,
		IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map, TemplateBinding? copy, FileSymbol? file, bool isOpen)
	{
		if (value is not ParametricConstant { Value: var expression })
			return new(value is null ? null : SubstituteConstant(value, map));
		
		if (FoldParametric?.Invoke(expression, map, copy) is { } folded and not InvalidConstant)
			return new(folded);
		
		var fault = FindParametricFault?.Invoke(expression, map, copy);
		if (fault is null && isOpen)
			return new(value);
		
		fault ??= new StaticFault(PanicMessages.ConstantOverflow, expression.Syntax.SourceLocation);
		return new(new ZeroConstant(type), fault.Value with { File = file });
	}
	
	public GlobalSymbol SubstituteStatic(GlobalSymbol global, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map,
		IReadOnlyDictionary<MetadataLoop, MetadataItem> items)
	{
		if (global.ContainingType is not NamedTypeSymbol owner || !ContainsTypeParameters(owner) ||
		    Substitute(owner, map) is not NamedTypeSymbol instance || instance == owner)
			return global;
		
		var declared = global.Definition ?? global;
		return FindFormCopy(instance, declared, items) as GlobalSymbol ??
		       instance.StaticFields.First(field => field.Definition == declared);
	}
	
	public bool TryGetTypeOfMember(MemberSymbol member, [NotNullWhen(true)] out TypeSymbol? type)
	{
		if (member is TypedMemberSymbol m)
			return _memberTypes.TryGetValue(m, out type);
		
		type = null;
		return false;
	}
	
	public TypeSymbol GetTypeOfMember(TypedMemberSymbol member) => _memberTypes[member];
}