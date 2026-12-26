using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	public ConversionTable ConversionTable { get; }
	public OperatorRegistry OperatorRegistry { get; } = new();
	
	public List<(TypeSymbol Type, SourceLocation Location, FunctionSymbol? Owner, ErrorContainment.Owner ErrorOwner)>
		SizeChecks { get; } = [];
	
	public Dictionary<FunctionSymbol, List<(TypeSymbol Type, SourceLocation Location)>> GenericSizeChecks { get; } = [];
	
	private readonly Dictionary<(TypeSymbol, BigInteger), ArrayType> _arrayTypes = [];
	private readonly Dictionary<(TypeSymbol, TypeParameterSymbol), ArrayType> _parametricArrayTypes = [];
	private readonly Dictionary<BigInteger, ValueArgumentType> _valueArguments = [];
	private readonly Dictionary<(TypeSymbol, bool), PointerType> _pointerTypes = [];
	private readonly Dictionary<TraitType, DynType> _dynTypes = [];
	private readonly Dictionary<TypeParameterSymbol, DynType> _parameterDynTypes = [];
	private readonly Dictionary<TraitSymbol, List<TraitType>> _traitTypes = [];
	private readonly Dictionary<DynType, FStrType> _fstrTypes = [];
	private readonly Dictionary<TraitSymbol, ImmutableArray<FunctionInfo>> _dynMembers = [];
	private readonly List<FunctionType> _functionTypes = [];
	private readonly List<ClosureType> _closureTypes = [];
	private readonly Dictionary<(FunctionType Shared, FunctionInfo Lambda), FunctionType> _lambdaTypes = [];
	private readonly Dictionary<FunctionType, DynType> _functionDynTypes = [];
	private readonly Dictionary<TypeParameterSymbol, ImmutableArray<FunctionType>> _functionBounds = [];
	private readonly Dictionary<TypeParameterSymbol, TypeParameterSymbol> _packInstances = [];
	private readonly Dictionary<NamedTypeSymbol, List<NamedTypeSymbol>> _instances = [];
	private readonly Dictionary<FunctionSymbol, List<FunctionInfo>> _functionInstances = [];
	private readonly Dictionary<FunctionSymbol, FunctionInfo> _genericFunctions = [];
	private readonly List<Conformance> _allConformances = [];
	private readonly List<Conformance> _conformances = [];
	private readonly Dictionary<TypeSymbol, List<Conformance>> _conformancesByTarget = [];
	private readonly List<Conformance> _arrayConformances = [];
	private readonly List<Conformance> _pointerConformances = [];
	private readonly List<Conformance> _blanketConformances = [];
	
	private readonly Dictionary<TypeConstantUse, TypeParameterSymbol> _constantProjections = [];
	
	private readonly Dictionary<TypeParameterSymbol, ImmutableArray<TraitType>> _bounds = [];
	private readonly Dictionary<TypeParameterSymbol, ImmutableArray<TypeParameterSymbol>> _parameterBounds = [];
	private readonly Dictionary<TypeParameterSymbol, ImmutableArray<FunctionInfo>> _constructorBounds = [];
	private readonly Dictionary<TraitSymbol, ImmutableArray<TraitType>> _requiredTraits = [];
	private readonly List<(ImplSymbol Impl, TypeSymbol Target)> _allMemberBlocks = [];
	private readonly List<(ImplSymbol Impl, TypeSymbol Target)> _memberBlocks = [];
	
	public void CreateNativeMembers()
	{
		_fields.Keep(NativeSymbols.VisibilityType, []);
		_tagTypes.Keep(NativeSymbols.VisibilityType, NativeSymbols.UInt8);
		AddEnumOperations(NativeSymbols.VisibilityType);
		
		foreach (var ptr in new[] { NativeSymbols.VoidPtr, NativeSymbols.ReadOnlyVoidPtr })
		{
			ConversionTable.Add(new NativeConversion(ptr, NativeSymbols.UIntSize, ConversionKind.Explicit, 0));
			ConversionTable.Add(new NativeConversion(NativeSymbols.UIntSize, ptr, ConversionKind.Explicit, 0));
			ConversionTable.Add(new NativeConversion(ptr, NativeSymbols.IntSize, ConversionKind.Explicit, 0));
			ConversionTable.Add(new NativeConversion(NativeSymbols.IntSize, ptr, ConversionKind.Explicit, 0));
		}
		
		ConversionTable.Add(new FreeConversion(NativeSymbols.VoidPtr, NativeSymbols.ReadOnlyVoidPtr,
			ConversionKind.Implicit));
		
		ConversionTable.Add(new FreeConversion(NativeSymbols.ReadOnlyVoidPtr, NativeSymbols.VoidPtr,
			ConversionKind.Explicit));
		
		// cstr <-> ptr[i8]/ptr[u8]/usize/isize
		var cstr = NativeSymbols.CStr;
		foreach (var element in new[] { NativeSymbols.Int8, NativeSymbols.UInt8 })
		{
			var writable = GetPointerType(element);
			ConversionTable.Add(new FreeConversion(cstr, writable, ConversionKind.Explicit));
			ConversionTable.Add(new FreeConversion(writable, cstr, ConversionKind.Explicit));
			var readOnly = GetPointerType(element, true);
			ConversionTable.Add(new FreeConversion(cstr, readOnly, ConversionKind.Implicit));
			ConversionTable.Add(new FreeConversion(readOnly, cstr, ConversionKind.Explicit));
		}
		
		ConversionTable.Add(new NativeConversion(cstr, NativeSymbols.UIntSize, ConversionKind.Explicit, 0));
		ConversionTable.Add(new NativeConversion(NativeSymbols.UIntSize, cstr, ConversionKind.Explicit, 0));
		ConversionTable.Add(new NativeConversion(cstr, NativeSymbols.IntSize, ConversionKind.Explicit, 0));
		ConversionTable.Add(new NativeConversion(NativeSymbols.IntSize, cstr, ConversionKind.Explicit, 0));
		
		CreateStrMembers();
		
		// Operations
		CreatePointerArithmetic(NativeSymbols.VoidPtr);
		CreatePointerArithmetic(NativeSymbols.ReadOnlyVoidPtr);
		OperatorRegistry.CreatePointerComparisons(cstr);
	}
	
	private void CreateStrMembers()
	{
		var lengthType = NativeSymbols.UIntSize;
		var length = new PropertySymbol("byteLength")
		{
			Getter = new NativeAccessor(NativeMemberIntrinsic.StrByteLength)
		};
		
		RegisterMember(NativeSymbols.Str, length, lengthType);
		
		var ptrType = GetPointerType(NativeSymbols.UInt8, true);
		var data = new PropertySymbol("data")
		{
			Getter = new NativeAccessor(NativeMemberIntrinsic.StrData)
		};
		
		RegisterMember(NativeSymbols.Str, data, ptrType);
		
		ParameterSymbol[] parameters =
		[
			new("self", SourceLocation.None) { Mode = ParameterMode.Mut, IsReceiver = true },
			new("data", SourceLocation.None),
			new("byteLength", SourceLocation.None)
		];
		
		var constructor = new FunctionSymbol("str.new", new NativeConstructorNode(NativeMemberIntrinsic.StrNew),
			Visibility.Public, null, parameters, FunctionKind.Constructor) { KeptParameters = [parameters[1]] };
		
		var signature = new FunctionSignature([GetPointerType(NativeSymbols.Str), ptrType, lengthType],
			NativeSymbols.Void, false, [ParameterMode.Mut, ParameterMode.Value, ParameterMode.Value]);
		
		var info = new FunctionInfo("str.new", constructor, signature, null, null, null);
		_nativeConstructors[NativeSymbols.Str] = info;
		KeepSignature(info);
	}
	
	public void CreateArrayMembers(ArrayType type)
	{
		var lengthType = NativeSymbols.UIntSize;
		var length = new PropertySymbol("length")
		{
			Getter = new NativeAccessor(NativeMemberIntrinsic.ArrayLength)
		};
		
		RegisterMember(type, length, lengthType);
	}
	
	private readonly record struct TypeFacts(bool NeedsDrop, bool IsCopy, bool HasDefault)
	{
		public static TypeFacts Plain => new(false, true, true);
	}
}