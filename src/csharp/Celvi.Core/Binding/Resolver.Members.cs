using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(AccessExpressionNode node)
	{
		if (RejectOverloadedType(node) is { } overloaded)
			return overloaded;
		
		if (FindTraitView(node.Target) is var (trait, view))
			return VisitTraitMember(node, trait, view);
		
		if (ResolveEnumType(node.Target) is { } enumType)
		{
			ProbeMember(node, () => GetStaticCandidates(enumType));
			return DeclaresNonCaseMember(enumType, node.Member.Text)
				? VisitStaticMember(node, RequireTypeArguments(enumType, node.Target))
				: VisitEnumCase(node, enumType, null);
		}
		
		if (CurrentResolutionContext.ResolveModule(node.Target) is { } module)
		{
			ProbeMember(node, () => GetModuleCandidates(module));
			return VisitModuleMember(node, module);
		}
		
		if (CurrentResolutionContext.TryResolveExpressionAsType(node.Target) is { } type)
		{
			ProbeMember(node, () => GetStaticCandidates(type));
			return VisitStaticMember(node, RequireTypeArguments(type, node.Target));
		}
		
		return ResolveAccess(node, VisitNode(node.Target));
	}
	
	private IResolvedExpressionNode VisitModuleMember(AccessExpressionNode node, ModulePathSymbol module)
	{
		var context = CurrentResolutionContext;
		if (context.ResolveMember(module, node.Member.Text) is { } member)
			return ResolveSymbolValue(node, member);
		
		var diagnostic = context.ReportUndefinedMember(node.Member.SourceLocation, module, node.Member.Text);
		return Error(node, diagnostic);
	}
	
	private IResolvedExpressionNode ResolveAccess(AccessExpressionNode node, IResolvedExpressionNode target)
	{
		if (IsInvalid(target))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (target is ResolvedLiteralExpressionNode { Type: UntypedType } or ResolvedInterpolatedStringExpressionNode)
			target = MaterializeAsDefault(target);
		
		if (IsInvalid(target))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (TypePool.IsMetadataType(target.Type))
		{
			var metadataType = target.Type;
			ProbeMember(node, () => GetValueMemberCandidates(metadataType));
			return ResolveMetadataMember(node, target);
		}
		
		target = AsPlace(target);
		var valueType = target.Type;
		ProbeMember(node, () => GetValueMemberCandidates(valueType));
		target = DereferenceTo(GetMemberOwner(target.Type, node.Member.Text), target, node.Target);
		
		var memberName = node.Member.Text;
		var resolutionContext = CurrentResolutionContext;
		if (FindLocal(target.Type, memberName) is FieldSymbol local)
		{
			Record(node.Member, local);
			return new ResolvedAccessExpressionNode(target, local, resolutionContext.Narrow(GetMemberType(local)),
				node);
		}
		
		if (GetPropertyMember(target.Type, memberName) is { } property)
			return IsAmbiguousProperty(target.Type, memberName)
				? Error(node, $"Reference to '{memberName}' is ambiguous", node.Member.SourceLocation)
				: ResolvePropertyUse(node, node.Member.SourceLocation, property, target.Type, target);
		
		if (resolutionContext.TypePool.ResolveMember(target.Type, memberName) is not { } member)
		{
			var functions = FindFunctions(target.Type, memberName);
			foreach (var function in functions)
				Record(node.Member, function.Function);
			
			return Retain(target, Error(node, functions switch
			{
				[] => DescribeMissingMember(target.Type, memberName),
				_ when functions.Any(static function => function.HasReceiver) => "Cannot use methods as values",
				_ => "Cannot use static functions through values"
			}, node.Member.SourceLocation));
		}
		
		if (member is FieldSymbol field && !CanAccess(target.Type, field.Visibility))
			return Error(node,
				DiagnosticReporter.ReportHidden(node.Member.SourceLocation, memberName, field.Visibility, true));
		
		var memberType = GetMemberType(member);
		return new ResolvedAccessExpressionNode(target, member, memberType, node);
	}
	
	private static SourceLocation GetMemberLocation(IExpressionNode syntax) =>
		syntax is AccessExpressionNode access ? access.Member.SourceLocation : syntax.SourceLocation;
	
	private DiagnosticText DescribeMissingMember(TypeSymbol type, string name) =>
		GetStaticField(type, name) is not null ? "Cannot use static fields through values"
		: FindFunctions(type, name).Length > 0 ? "Cannot use static functions through values"
		: DescribeAbsentMember(type, name);
	
	private DiagnosticText DescribeAbsentMember(TypeSymbol type, string name) =>
		_typePool.FindBlockViolation(type, name) ?? DescribeHiddenTraitMember(type, name) ??
		DescribeSuggested($"Type '{type.Name}' has no member '{name}'",
				DiagnosticReporter.FindBestMatch(name, GetMemberNames(type))) with
			{
				MissingName = name
			};
	
	private static DiagnosticText DescribeSuggested(string message, string? match) =>
		new(message, match is null ? null : DiagnosticReporter.DescribeSuggestion(match), match);
	
	private DiagnosticText? DescribeHiddenTraitMember(TypeSymbol type, string name) => _typePool.FindConformances(type)
		.Select(static conformance => conformance.Trait)
		.Where(trait => !CurrentResolutionContext.IsVisible(trait) &&
		                (trait.GetFunctions(name).Any() || trait.GetProperty(name) is not null ||
		                 trait.GetConstant(name) is not null))
		.Select(trait => new DiagnosticText(
			$"'{name}' is private to its {DiagnosticReporter.DescribeScope(ModuleIndex.GetVisibility(trait), false)}",
			$"Declared in '{trait.Name}'"))
		.FirstOrDefault();
	
	private IEnumerable<string> GetMemberNames(TypeSymbol type) =>
		(type is RecordSymbol record ? record.Members.Select(static member => member.Name) : [])
		.Concat(type is EnumSymbol enumType ? enumType.Functions.Select(static method => method.Name) : [])
		.Concat(type is FStrType fstr ? fstr.Parts.Select(static part => part.Name) : [])
		.Concat(_typePool.GetMembers(type).Select(static member => member.Name))
		.Concat(type.OriginalDefinition is NamedTypeSymbol named
			? named.Properties.Select(static property => property.Name)
			: [])
		.Concat(_typePool.GetMemberBlocks(type.OriginalDefinition).SelectMany(GetBlockMemberNames))
		.Concat(GetTraitMemberNames(type))
		.ToOrderedSet();
	
	private IEnumerable<string> GetTraitMemberNames(TypeSymbol type)
	{
		var (traits, impls) = type switch
		{
			DynType dyn => (GetDynTraits(dyn).Select(static trait => trait.Trait), []),
			TypeParameterSymbol parameter => (_typePool.GetBounds(parameter).Select(static trait => trait.Trait),
				GetActiveMemberBlocks(parameter)),
			_ => (GetVisibleConformances(type).Select(static conformance => conformance.Trait),
				GetImpls(GetVisibleConformances(type), type))
		};
		
		return traits.SelectMany(static trait => trait.Functions.Select(static method => method.Name)
				.Concat(trait.Properties.Select(static property => property.Name)))
			.Concat(impls.SelectMany(GetBlockMemberNames));
	}
	
	private static IEnumerable<string> GetBlockMemberNames(ImplSymbol block) => block.Functions
		.Select(static method => method.Name)
		.Concat(block.Properties.Select(static property => property.Name));
	
	private MethodSymbol[] FindFunctions(TypeSymbol type, string name)
	{
		MethodSymbol[] methods = [..GetMethods(type, name).Where(static method => !method.Function.IsConversion)];
		foreach (var method in methods)
			MarkUsed(method);
		
		return methods;
	}
	
	private FieldSymbol? FindField(TypeSymbol type, string name) =>
		FindMember(GetMemberOwner(type, name), name) as FieldSymbol;
	
	private Symbol? FindMember(TypeSymbol type, string name) =>
		FindLocal(type, name) as FieldSymbol ?? (Symbol?)_typePool.ResolveMember(type, name);
	
	private TypeSymbol GetMemberOwner(TypeSymbol type, string name)
	{
		if (type is PointerType { BaseType: var baseType } && baseType != NativeSymbols.Void)
			return baseType is PointerType ? baseType : GetMemberOwner(baseType, name);
		
		if (type is DynType && (DeclaresMember(type, name) || GetDereferenceTarget(type) is not { } dynTarget ||
		                        !DeclaresMember(dynTarget, name)))
			return type;
		
		if (DeclaresAccessibleMember(type, name))
			return type;
		
		return GetDereferenceTarget(type) is { } target && (!DeclaresMember(type, name) || DeclaresMember(target, name))
			? target
			: type;
	}
	
	private IResolvedExpressionNode DereferenceTo(TypeSymbol owner, IResolvedExpressionNode target,
		IExpressionNode syntax)
	{
		while (target.Type != owner && !IsInvalid(target))
		{
			var next = ResolveDereference(TokenType.OpStar, target, syntax);
			if (next.Type == target.Type)
				break;
			
			target = next;
		}
		
		return target;
	}
	
	private bool DeclaresMember(TypeSymbol type, string name) =>
		FindMember(type, name) is not null || DeclaresNonCaseMember(type, name);
	
	private bool DeclaresAccessibleMember(TypeSymbol type, string name) => FindMember(type, name) switch
	{
		FieldSymbol field => CanAccess(type, field.Visibility),
		null when GetStaticField(type, name) is { } global => CanAccess(type, global.Visibility),
		null when GetPropertyMember(type, name) is { } property => CanAccess(type, property),
		null => FindFunctions(type, name).Any(function => CanAccess(type, function.Function)),
		_ => true
	};
}