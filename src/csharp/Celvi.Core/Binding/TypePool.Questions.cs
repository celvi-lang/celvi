using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Question<TypeSymbol, ISize?> _sizes;
	private readonly Question<TypeSymbol, ISize?> _smallestSizes;
	private readonly Question<TypeSymbol, TypeFacts> _facts;
	private readonly Question<(Conformance Written, TypeSymbol Type), ImmutableArray<Conformance>> _implementations;
	private readonly Question<Conformance, ImmutableArray<Conformance>> _implied;
	private readonly Question<Conformance, Conformance> _witnesses;
	private readonly Question<TypeParameterSymbol, ImmutableArray<TraitType>> _blanketBounds;
	private readonly Question<ParameterGroup, Dictionary<TypeParameterSymbol, ParameterConstraints>> _groupConstraints;
	private readonly Question<TypeParameterSymbol, ParameterConstraints> _constraints;
	private readonly Question<TypeSymbol, ImmutableArray<ImplSymbol>> _blocksOfTypes;
	private readonly Question<NamedTypeSymbol, TypeMembers> _instanceMembers;
	private readonly Question<NamedTypeSymbol, IReadOnlyList<FieldSymbol>> _writtenFields;
	private readonly Question<NamedTypeSymbol, IReadOnlyList<FieldSymbol>> _fields;
	private readonly Question<EnumSymbol, TypeSymbol> _matchedTypes;
	private readonly Question<EnumSymbol, IntegerType> _tagTypes;
	private readonly Question<FunctionSymbol, FunctionInfo?> _signatures;
	private readonly Question<GlobalSymbol, TypeSymbol> _globalTypes;
	private readonly Question<GlobalSymbol, GlobalInfo?> _globals;
	private readonly Question<TypeConstantUse, InstanceValue> _typeConstants;
	private readonly Question<TypeParameterSymbol, TypeSymbol?> _defaultTypeArguments;
	private readonly Question<object, DeclaredAttributes> _attributes;
	private readonly Question<AttributeCopy, ImmutableArray<AttributeValue>> _copyAttributes;
	private readonly Question<TraitType, IReadOnlyList<TraitType>> _requirementCopies;
	private readonly Question<TraitType, MemberCopies> _traitCopies;
	private readonly Question<(ImplSymbol Impl, NamedTypeSymbol Type), MemberCopies> _implCopies;
	private readonly Question<FunctionSymbol, ConstantBody?> _constantBodies;
	private readonly Question<FunctionSymbol, LoweredFunction?> _loweredBodies;
	private readonly Question<FunctionInfo, LoweredFunction?> _constantSteps;
	private readonly Question<FunctionSymbol, Constant?> _foldedFunctions;
	private readonly Question<(FunctionInfo Function, int Index), InstanceValue> _defaultArguments;
	
	public OpenQuestions Open { get; } = new();
	public IDeclarations? Declarations => Open.Declarations;
	
	public TypePool()
	{
		ConversionTable = ConversionTable.CreateNative(this);
		_sizes = new(Open, AnswerKind.Size, type => MeasureSize(type, false), static _ => null, true);
		_smallestSizes = new(Open, AnswerKind.SmallestSize, type => MeasureSize(type, true), static _ => null, true);
		_facts = new(Open, AnswerKind.Facts, FindFacts, static _ => TypeFacts.Plain);
		_implementations = new(Open, AnswerKind.Implementation, FindInstances, static _ => []);
		_implied = new(Open, AnswerKind.Implied, conformance => Declarations!.FindImplied(conformance),
			static _ => []);
		
		_witnesses = new(Open, AnswerKind.Witnesses, FindWitnesses, static conformance => conformance);
		_blanketBounds = new(Open, AnswerKind.BlanketBounds, FindBlanketBounds, static _ => []);
		_groupConstraints = new(Open, AnswerKind.GroupConstraints, FindGroupConstraints, ListWrittenConstraints);
		_constraints = new(Open, AnswerKind.Constraints, FindConstraints, GetDeclaredConstraints);
		_blocksOfTypes = new(Open, AnswerKind.MemberBlocks, ComputeMemberBlocks, static _ => []);
		_instanceMembers = new(Open, AnswerKind.Members, CreateInstanceMembers, static instance => instance.Written,
			true);
		
		_writtenFields = new(Open, AnswerKind.WrittenFields, FindWrittenFields, ListCyclicFields, true);
		_fields = new(Open, AnswerKind.Fields, FindFields, ListCyclicFields, true);
		_matchedTypes = new(Open, AnswerKind.MatchedType, FindMatchedType, static _ => NativeSymbols.Invalid, true);
		
		_tagTypes = new(Open, AnswerKind.CaseValues, FindTagType, static _ => NativeSymbols.UInt8, true);
		_signatures = new(Open, AnswerKind.Signature, function => Declarations!.ResolveSignature(function),
			static function => FunctionInfo.CreateInvalid(function), true);
		
		_globalTypes = new(Open, AnswerKind.GlobalType, FindGlobalType, static _ => NativeSymbols.Invalid, true);
		_globals = new(Open, AnswerKind.Global, FindGlobalInfo, static _ => null, true);
		_typeConstants = new(Open, AnswerKind.TypeConstant, FindTypeConstant,
			static _ => new(InvalidConstant.Instance), true);
		
		_defaultTypeArguments = new(Open, AnswerKind.DefaultTypeArgument,
			parameter => Declarations!.ResolveDefaultArgument(parameter), static _ => NativeSymbols.Invalid, true);
		
		_attributes = new(Open, AnswerKind.Attributes, node => Declarations!.ResolveAttributes(node),
			static _ => DeclaredAttributes.None, true);
		
		_copyAttributes = new(Open, AnswerKind.CopyAttributes, FoldCopyAttributes, ReportAttributeCycle, true);
		_requirementCopies = new(Open, AnswerKind.RequirementCopies, CopyRequirements, static _ => [], true);
		_traitCopies = new(Open, AnswerKind.TraitCopies, CopyMembers, static _ => MemberCopies.Empty, true);
		_implCopies = new(Open, AnswerKind.ImplCopies, CopyMembers, static _ => MemberCopies.Empty, true);
		_constantBodies = new(Open, AnswerKind.ConstantBody, function => Open.Bodies!.ResolveBody(function),
			static function => ConstantBody.CreateInvalid(function), true);
		
		_loweredBodies = new(Open, AnswerKind.LoweredBody, LowerBody, static _ => null, true);
		_constantSteps = new(Open, AnswerKind.ConstantSteps, CopySteps, static _ => null, true);
		_foldedFunctions = new(Open, AnswerKind.FoldedFunction,
			function => Declarations!.Evaluator.RunFunction(function), static _ => InvalidConstant.Instance, true);
		
		_defaultArguments = new(Open, AnswerKind.DefaultArgument, FindDefault, CreateCyclicDefault, true);
		
		CreateNativeMembers();
	}
}