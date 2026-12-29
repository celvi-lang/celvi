using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private IResolvedExpressionNode ResolvePropertyUse(IExpressionNode node, SourceLocation member,
		PropertySymbol property, TypeSymbol owner, IResolvedExpressionNode? receiver)
	{
		if (FindReceiverError(property.IsStatic, receiver) is { } receiverError)
			return Error(node, receiverError, member);
		
		if (!CanAccess(owner, property))
			return Error(node, ReportHidden(member, property.Name, property.Visibility, property.Trait, property.Impl));
		
		if (node == storeTarget)
			return new ResolvedPropertyExpressionNode(property, owner, receiver, GetPropertyType(property, owner),
				node);
		
		property = WithDefaultAccessor(property, owner, false);
		if (property is { Getter: null, Setter: null })
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (property.Getter is not FunctionAccessor { Function: var getter })
			return Error(node, "Cannot read write-only properties", member);
		
		if (owner is DynType dyn && !IsDynMember(getter))
			return Error(node, $"Cannot use '{property.Name}' through '{dyn.PointerName}'", member);
		
		return CanAccess(owner, getter)
			? CallAccessor(getter, owner, property.TraitArguments, receiver, [], node)
			: Error(node, DiagnosticReporter.ReportWriteOnly(member, property.Name, DescribeAccessorScope(getter)));
	}
	
	private static string? FindReceiverError(bool isStatic,
		IResolvedExpressionNode? receiver) => (isStatic, receiver) switch
	{
		(true, not null) => "Cannot use static properties through values",
		(false, null) => "Cannot use properties through types",
		_ => null
	};
	
	private TypeSymbol GetPropertyType(PropertySymbol property, TypeSymbol owner)
	{
		if (property.Getter is FunctionAccessor { Function: var getter })
			return GetFunctionInfo(getter, owner, property.TraitArguments).Signature.ReturnType;
		
		if (property.Setter is not FunctionAccessor { Function: var setter })
			return NativeSymbols.Invalid;
		
		var signature = GetFunctionInfo(setter, owner, property.TraitArguments).Signature;
		return signature.GetDeclaredType(signature.ParameterTypes.Length - 1);
	}
	
	private ResolvedFunctionCallExpressionNode CallAccessor(FunctionSymbol accessor, TypeSymbol owner,
		ImmutableArray<TypeSymbol> traitArguments, IResolvedExpressionNode? receiver,
		IEnumerable<IResolvedExpressionNode> arguments, IExpressionNode syntax)
	{
		var info = GetFunctionInfo(accessor, owner, traitArguments);
		TrackFunctionUse(info, syntax);
		IEnumerable<IResolvedExpressionNode> receivers = receiver is null ? [] : [CreateReceiver(receiver, info)];
		return new ResolvedFunctionCallExpressionNode(info, [..receivers, ..arguments], syntax);
	}
	
	private static bool TakesMutSelf(FunctionInfo accessor) => accessor.Signature.GetMode(0) == ParameterMode.Mut;
	
	private PropertySymbol? GetInstanceProperty(TraitType trait, string name)
	{
		var property = trait.Trait.GetProperty(name) ??
		               _typePool.ExpandTrait(trait).Properties.FirstOrDefault(copy => copy.Name == name);
		
		if (property is null || trait.Arguments.IsEmpty)
			return property;
		
		return new PropertySymbol(property.Name)
		{
			BackingField = property.BackingField,
			Getter = property.Getter,
			Setter = property.Setter,
			Node = property.Node,
			Visibility = property.Visibility,
			ContainingType = property.ContainingType,
			Trait = property.Trait,
			Impl = property.Impl,
			TraitArguments = trait.Arguments
		};
	}
	
	private PropertySymbol WithDefaultAccessor(PropertySymbol property, TypeSymbol owner, bool isSetter)
	{
		if ((isSetter ? property.Setter : property.Getter) is FunctionAccessor || property.Trait is not null)
			return property;
		
		return GetVisibleConformances(owner)
			.Select(conformance => conformance.Trait.GetProperty(property.Name) is { } traitProperty &&
			                       (isSetter ? traitProperty.Setter : traitProperty.Getter) is FunctionAccessor
			                       {
				                       Function: var accessor
			                       } && IsDefaultWitness(conformance, accessor)
				? GetInstanceProperty(_typePool.GetConformanceTrait(conformance, owner), property.Name)
				: null)
			.OfType<PropertySymbol>()
			.FirstOrDefault() ?? property;
	}
	
	private bool IsDefaultWitness(Conformance conformance, FunctionSymbol requirement) =>
		_typePool.GetWitnesses(conformance).TryGetValue(requirement, out var found)
			? found is FunctionWitness { Function: var witness } &&
			  (witness == requirement || witness.Refines == requirement)
			: requirement.Copy is not null && TypePool.IsTraitDefault(requirement);
	
	private PropertySymbol? GetPropertyMember(TypeSymbol type, string name) =>
		FindPropertyCandidates(type, name).FirstOrDefault();
	
	private bool IsAmbiguousProperty(TypeSymbol type, string name) =>
		FindPropertyCandidates(type, name).Skip(1).Any();
	
	private IEnumerable<PropertySymbol> FindPropertyCandidates(TypeSymbol type, string name)
	{
		if ((FindLocal(type, name) as PropertySymbol ?? type.GetProperty(name)) is { } property)
			return [property];
		
		RequireMember(type, new(name, null));
		if (type is DynType dyn)
			return GetDynTraits(dyn)
				.Select(trait => GetInstanceProperty(trait, name))
				.OfType<PropertySymbol>();
		
		if (type is TypeParameterSymbol parameter)
			return GetNarrowedBounds(parameter)
				.Select(trait => GetInstanceProperty(trait, name))
				.OfType<PropertySymbol>()
				.Concat(GetActiveMemberBlocks(parameter).Select(impl => impl.Properties.FirstOrDefault(p =>
					p.Name == name && IsVisibleExtensionMember(impl, p.Visibility))).OfType<PropertySymbol>());
		
		var conformances = GetVisibleConformances(type).ToList();
		return GetImpls(conformances, type)
			.Select(impl => impl.Properties.Concat(_typePool.ExpandImpl(impl, type).Properties)
				.FirstOrDefault(p => p.Name == name && IsVisibleExtensionMember(impl, p.Visibility)))
			.OfType<PropertySymbol>()
			.Concat(conformances
				.Select(conformance =>
					GetInstanceProperty(_typePool.GetConformanceTrait(conformance, type), name) is { } traitProperty &&
					(traitProperty.Visibility == Visibility.Private || TypePool.GetAccessorFunctions(traitProperty)
						.Any(accessor =>
							IsDefaultWitness(conformance, accessor) &&
							_typePool.FindCopyWitness(type, accessor, conformance) is null))
						? traitProperty
						: null)
				.OfType<PropertySymbol>());
	}
	
	private static string DescribeAccessorScope(FunctionSymbol accessor) =>
		accessor is { Visibility: Visibility.Private, Impl.IsExtension: true }
			? "file"
			: DiagnosticReporter.DescribeScope(accessor.Visibility, true);
	
	private IResolvedExpressionNode ResolvePropertyAssignment(BinaryOpExpressionNode node,
		ResolvedPropertyExpressionNode target, bool isOwnStore)
	{
		var member = GetMemberLocation(target.Syntax);
		if (isOwnStore)
			return RejectAssignment(node, node.Left.SourceLocation, "Cannot assign with 'own' except through pointers");
		
		var reader = WithDefaultAccessor(target.Property, target.Owner, false);
		var property = WithDefaultAccessor(target.Property, target.Owner, true);
		if (property.Setter is not FunctionAccessor { Function: var setter })
			return RejectAssignment(node, target.Syntax.SourceLocation, "Cannot reassign read-only properties");
		
		var read = node.Op.Type == TokenType.OpEqual ? null : (reader.Getter as FunctionAccessor)?.Function;
		if (target.Owner is DynType dyn && (!IsDynMember(setter) || read is not null && !IsDynMember(read)))
			return RejectAssignment(node, member, $"Cannot use '{property.Name}' through '{dyn.PointerName}'");
		
		if (FindReceiverError(setter.Kind == FunctionKind.Free, target.Receiver) is { } setterError)
			return RejectAssignment(node, member, setterError);
		
		if (!CanAccess(target.Owner, setter))
			return RejectAssignment(node,
				DiagnosticReporter.ReportReadOnly(member, property.Name, DescribeAccessorScope(setter)));
		
		var setterInfo = GetFunctionInfo(setter, target.Owner, property.TraitArguments);
		var valueType = setterInfo.Signature.GetDeclaredType(setterInfo.Signature.ParameterTypes.Length - 1);
		if (node.Op.Type == TokenType.OpEqual)
			return CallAccessor(setter, target.Owner, property.TraitArguments, target.Receiver,
				[VisitNode(node.Right, valueType)], node);
		
		if (reader.Getter is not FunctionAccessor { Function: var getter })
			return RejectAssignment(node, member, "Cannot read write-only properties");
		
		if (FindReceiverError(getter.Kind == FunctionKind.Free, target.Receiver) is { } getterError)
			return RejectAssignment(node, member, getterError);
		
		if (!CanAccess(target.Owner, getter))
			return RejectAssignment(node,
				DiagnosticReporter.ReportWriteOnly(member, property.Name, DescribeAccessorScope(getter)));
		
		var getterInfo = GetFunctionInfo(getter, target.Owner, reader.TraitArguments);
		var receiver = target.Receiver is { } place && (TakesMutSelf(getterInfo) || TakesMutSelf(setterInfo))
			? MakeWritable(place)
			: target.Receiver;
		
		var current = CallAccessor(getter, target.Owner, reader.TraitArguments, receiver, [], target.Syntax);
		if (current.Type == valueType && ResolveDeclaredCompound(node, current) is { } declared)
		{
			if (declared is not ResolvedFunctionCallExpressionNode { Arguments: [_, var value] } call)
				return declared;
			
			TrackFunctionUse(setterInfo, node);
			return new ResolvedPropertyAssignmentExpressionNode(getterInfo, setterInfo, receiver, node.Op, value, null,
				node)
			{
				Compound = call.Function
			};
		}
		
		if (current.Type != valueType || ResolveCompoundOperation(node, current) is not var (right, operation))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		TrackFunctionUse(setterInfo, node);
		return new ResolvedPropertyAssignmentExpressionNode(getterInfo, setterInfo, receiver, node.Op, right,
			operation, node);
	}
}