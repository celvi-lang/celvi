using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private (TraitType? Trait, IExpressionNode Argument)? FindTraitView(IExpressionNode node)
	{
		if (node is not CallExpressionNode { Arguments: [var argument] } call)
			return null;
		
		var context = CurrentResolutionContext;
		var symbol = (call.Target is IndexerExpressionNode indexer ? indexer.Target : call.Target) switch
		{
			VarExpressionNode name => context.Resolve(name.Identifier.Text),
			AccessExpressionNode access when context.ResolveModule(access.Target) is { } module =>
				context.ResolveMember(module, access.Member.Text),
			_ => null
		};
		
		return symbol is TraitSymbol ? (context.ResolveTraitArgument(call.Target) as TraitType, argument) : null;
	}
	
	private (TypeSymbol Self, IResolvedExpressionNode? Receiver) ResolveTraitSubject(IExpressionNode argument)
	{
		if (CurrentResolutionContext.TryResolveExpressionAsType(argument) is { } type)
			return (RequireTypeArguments(type, argument), null);
		
		var receiver = AsPlace(VisitNode(argument, null));
		return (receiver.Type, receiver);
	}
	
	private IResolvedExpressionNode VisitTraitCall(CallExpressionNode node, AccessExpressionNode access,
		TraitType? trait, IExpressionNode argument, IndexerExpressionNode? indexer)
	{
		if (trait is null)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var name = access.Member.Text;
		var member = access.Member.SourceLocation;
		var (self, receiver) = ResolveTraitSubject(argument);
		if (self is InvalidType)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (receiver is not null && self is DynType dyn && GetDynTraits(dyn).Any(reached =>
			    reached.Trait == trait.Trait && reached.Arguments.SequenceEqual(trait.Arguments)))
			return VisitDynCall(node, access, receiver, dyn, indexer, trait);
		
		if (!_typePool.Conforms(self, trait))
			return Error(node, $"'{self.Name}' doesn't implement '{trait.Name}'", argument);
		
		if (trait.Trait.GetProperty(name) is not null)
			return VisitIndirectCall(node, Index(indexer, VisitTraitMember(access, trait, argument)));
		
		var functions = GetPickedMethods(trait, self, name).ToArray();
		var matching = functions.Where(method => method.HasReceiver == receiver is not null).ToArray();
		if (matching.Length == 0)
			return Error(node, DescribeMissingTraitMember(trait, name, functions, receiver is not null), member);
		
		var accessible = matching.Where(method => CanAccess(self, method.Function)).ToArray();
		if (accessible.Length == 0)
			return Error(node, ReportHiddenMember(member, name, matching));
		
		return ResolveMethodCall(node, name, accessible, self, receiver, indexer);
	}
	
	private IResolvedExpressionNode VisitTraitMember(AccessExpressionNode node, TraitType? trait,
		IExpressionNode argument)
	{
		if (trait is null)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		var name = node.Member.Text;
		var member = node.Member.SourceLocation;
		var (self, receiver) = ResolveTraitSubject(argument);
		if (self is InvalidType)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (!_typePool.Conforms(self, trait))
			return Error(node, $"'{self.Name}' doesn't implement '{trait.Name}'", argument);
		
		if (GetInstanceProperty(trait, name) is { } property)
			return ResolvePropertyUse(node, member, property, self, receiver);
		
		var functions = GetPickedMethods(trait, self, name).ToArray();
		if (receiver is not null)
			return Error(node, functions.Any(static method => method.HasReceiver)
				? "Cannot use methods as values"
				: DescribeMissingTraitMember(trait, name, functions, true), member);
		
		var statics = functions.Where(static method => !method.HasReceiver).ToArray();
		if (statics.Length == 0)
			return Error(node, DescribeMissingTraitMember(trait, name, functions, false), member);
		
		var accessible = FindAccessible(self, statics);
		return accessible.Length > 0
			? ResolveFunctionValue(node, accessible, self)
			: Error(node, ReportHiddenMember(member, name, statics));
	}
	
	private static string DescribeMissingTraitMember(TraitType trait, string name, MethodSymbol[] functions,
		bool throughValue) => functions.Length == 0 ? $"Trait '{trait.Name}' has no member '{name}'"
		: throughValue ? "Cannot use static functions through values"
		: "Cannot use methods through types";
}