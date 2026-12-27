using System.Collections.Immutable;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private bool CanErase(TypeSymbol type, DynType dyn) => type switch
	{
		DynType { Instance: { } from } => dyn.Instance is { } to &&
		                                  _typePool.FindDynPath(from, to) is { IsEmpty: false },
		DynType or InvalidType => false,
		_ => _typePool.Conforms(type, dyn) ||
		     dyn.Parameter is { } trait && CurrentResolutionContext.KnowsConformance(type, trait)
	};
	
	private bool CanConvertToDyn(TypeSymbol source, TypeSymbol target) => target switch
	{
		DynType dyn => source == dyn || CanErase(source, dyn),
		PointerType { BaseType: DynType dyn } pointer => source is PointerType { BaseType: var baseType } origin &&
		                                                 (pointer.IsReadOnly || !origin.IsReadOnly) &&
		                                                 (baseType == dyn || CanErase(baseType, dyn)),
		_ => false
	};
	
	private IResolvedExpressionNode ConvertToDyn(IResolvedExpressionNode source, TypeSymbol target) => target switch
	{
		_ when source.Type == target => source,
		DynType dyn => ReadThrough(Erase(TakeImplicitAddress(source), _typePool.GetPointerType(dyn, true))),
		_ => Erase(source, target)
	};
	
	private IResolvedExpressionNode TakeErasedAddress(IResolvedExpressionNode value) =>
		value is ResolvedUnaryOpExpressionNode
		{
			Operation.Op: TokenType.OpStar, Operand: ResolvedConversionExpressionNode erased
		}
			? erased
			: TakeImplicitAddress(value);
	
	private IResolvedExpressionNode Erase(IResolvedExpressionNode pointer, TypeSymbol target)
	{
		var objectType = ((PointerType)pointer.Type).BaseType;
		var dyn = (DynType)((PointerType)target).BaseType;
		if (objectType is DynType)
			return new ResolvedConversionExpressionNode(pointer, new DynUpcastConversion(pointer.Type, target),
				pointer.Syntax);
		
		ImmutableArray<FunctionInfo> members = dyn.Instance is { } trait
			? [..GetDynMembers(trait).Select(member => GetFunctionInfo(member.Symbol, objectType, trait.Arguments))]
			: [];
		
		return new ResolvedConversionExpressionNode(pointer,
			new DynConversion(pointer.Type, target, objectType, members), pointer.Syntax);
	}
	
	private ImmutableArray<FunctionInfo> GetDynMembers(TraitType trait)
	{
		RegisterDynMembers(trait.Trait);
		return _typePool.GetDynMembers(trait);
	}
	
	private void RegisterDynMembers(TraitSymbol trait) => _typePool.RegisterDynMembers(trait, () =>
	[
		..trait.Functions
			.Select(static method => method.Function)
			.Concat(trait.Properties.SelectMany(TypePool.GetAccessorFunctions))
			.Select(GetFunctionInfo)
	]);
	
	private bool IsDynMember(FunctionSymbol function) =>
		function.Trait is not null && _typePool.IsDynCallable(GetFunctionInfo(function));
	
	private IEnumerable<TraitType> GetDynTraits(DynType dyn) =>
		dyn.Instance is { } trait ? _typePool.GetDynTraits(trait) : [];
	
	private IResolvedExpressionNode VisitDynCall(CallExpressionNode node, AccessExpressionNode access,
		IResolvedExpressionNode target, DynType dyn, IndexerExpressionNode? indexer, TraitType? picked = null)
	{
		var name = access.Member.Text;
		var member = access.Member.SourceLocation;
		if (picked is null && GetPropertyMember(dyn, name) is not null)
			return VisitIndirectCall(node, Index(indexer, ResolveAccess(access, target)));
		
		IEnumerable<TraitType> traits = picked is null ? GetDynTraits(dyn) : [picked];
		var functions = (picked is null
			? traits.SelectMany(trait => GetInstanceMethods(trait, name))
			: GetPickedMethods(picked, dyn, name)).ToArray();
		
		if (functions.Length == 0)
			return Error(node, $"Type '{dyn.PointerName}' has no member '{name}'", member);
		
		var accessible = functions.Where(method => CanAccess(dyn, method.Function)).ToArray();
		if (accessible.Length == 0)
			return Error(node, ReportHiddenMember(member, name, functions));
		
		var callable = accessible.Where(method => IsDynMember(method.Function)).ToArray();
		if (callable.Length == 0)
			return Error(node, accessible.Any(static method => method.HasReceiver)
				? $"Cannot call '{name}' through '{dyn.PointerName}'"
				: "Cannot use static functions through values", member);
		
		return ResolveMethodCall(node, name, callable, dyn, target, indexer);
	}
}