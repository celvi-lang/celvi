using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private TypeSymbol ResolveStaticOwner(CallExpressionNode node, AccessExpressionNode access, TypeSymbol type) =>
		type is NamedTypeSymbol { IsGenericDefinition: true } definition && access.Target is not IndexerExpressionNode
			? InferStaticOwner(node, access, definition) ?? NativeSymbols.Invalid
			: RequireTypeArguments(type, access.Target);
	
	private TypeSymbol? InferStaticOwner(CallExpressionNode node, AccessExpressionNode access,
		NamedTypeSymbol definition)
	{
		var name = access.Member.Text;
		var statics = FindAccessible(definition, FindStatics(definition, name));
		if (statics.Length == 0 || node.Arguments.Any(static argument => argument is SpreadExpressionNode))
			return RequireTypeArguments(definition, access.Target);
		
		var failures = new List<Diagnostic>();
		var location = access.Target.SourceLocation;
		var owners = Ask(() => FindStaticOwners(node, definition, statics, location, failures)).Value;
		if (owners is [var only])
			return only;
		
		Diagnostics.Add(owners is []
			? failures.FirstOrDefault() ?? ResolutionContext.ReportGenericArgumentCount(location, definition)
			: new(DiagnosticSeverity.Error, access.Member.SourceLocation, $"Call to '{GetName(access)}' is ambiguous"));
		
		foreach (var argument in node.Arguments)
			VisitNode(argument, NativeSymbols.Invalid);
		
		return null;
	}
	
	private List<NamedTypeSymbol> FindStaticOwners(CallExpressionNode node, NamedTypeSymbol definition,
		IEnumerable<MethodSymbol> statics, SourceLocation location, List<Diagnostic> failures)
	{
		var args = node.Arguments.Select(argument => VisitNode(argument, null)).ToArray();
		var owners = new List<NamedTypeSymbol>();
		foreach (var method in statics)
		{
			var signature = GetFunctionInfo(method, definition).Signature;
			if (signature.ParameterTypes.Length < args.Length)
				continue;
			
			var inputs = args.Select((arg, i) =>
				CreateInferenceInput(signature.ParameterTypes[i], signature.GetMode(i), arg));
			
			var result = _inference.Infer(definition.TypeParameters, inputs.OfType<InferenceInput>(),
				signature.ReturnType, ExpectedType);
			
			if (InstantiateInferred(result, definition, definition.Name, location, failures) is { } owner &&
			    !owners.Contains(owner))
				owners.Add(owner);
		}
		
		return owners;
	}
	
	private IResolvedExpressionNode VisitStaticCall(CallExpressionNode node, AccessExpressionNode access,
		TypeSymbol type, IndexerExpressionNode? indexer = null)
	{
		if (type is InvalidType)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (GetStaticField(type, access.Member.Text) is not null ||
		    GetPropertyMember(type, access.Member.Text) is not null)
			return VisitIndirectCall(node, Index(indexer, VisitStaticMember(access, type)));
		
		var statics = access.Member.Type == TokenType.Identifier
			? FindStatics(type, access.Member.Text)
			: FindFunctions(type, access.Member.Text);
		
		if (statics.Length == 0)
			return VisitBuiltInPick(node, access.Member, type) ??
			       Error(node, DescribeMissingStatic(type, access.Member.Text), access.Member.SourceLocation);
		
		var accessible = FindAccessible(type, statics);
		if (accessible.Length == 0)
			return Error(node, ReportHiddenMember(access.Member.SourceLocation, access.Member.Text, statics));
		
		return ResolveMethodCall(node, GetName(access), accessible, type, null, indexer);
	}
	
	private IResolvedExpressionNode VisitStaticMember(AccessExpressionNode node, TypeSymbol type)
	{
		if (type is InvalidType)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (FindLocal(type, node.Member.Text) is GlobalSymbol local)
			return ResolveSymbolValue(node, local);
		
		if (type.GetStaticField(node.Member.Text) is null &&
		    FindTypeConstants(type, node.Member.Text) is [_, ..] constants)
			return constants is [var use]
				? ResolveTypeConstant(node, use)
				: Error(node, $"Reference to '{node.Member.Text}' is ambiguous", node.Member.SourceLocation);
		
		if (type.GetStaticField(node.Member.Text) is { } field)
			return CanAccess(type, field.Visibility)
				? _typePool.FindGlobal(field) is { Fault: not null }
					? Error(node, $"'{type.Name}.{field.Name}' has no constant value")
					: ResolveSymbolValue(node, field)
				: Error(node,
					DiagnosticReporter.ReportHidden(node.Member.SourceLocation, field.Name, field.Visibility, true));
		
		if (GetExtensionConstants(type).FirstOrDefault(constant => constant.Name == node.Member.Text) is { } hidden)
			return Error(node,
				ReportHidden(node.Member.SourceLocation, hidden.Name, hidden.Visibility, null, hidden.Impl));
		
		if (GetPropertyMember(type, node.Member.Text) is { } property)
			return IsAmbiguousProperty(type, node.Member.Text)
				? Error(node, $"Reference to '{property.Name}' is ambiguous", node.Member.SourceLocation)
				: ResolvePropertyUse(node, node.Member.SourceLocation, property, type, null);
		
		var statics = FindStatics(type, node.Member.Text);
		if (statics.Length == 0)
			return Error(node, DescribeMissingStatic(type, node.Member.Text), node.Member.SourceLocation);
		
		var accessible = FindAccessible(type, statics);
		return accessible.Length > 0
			? ResolveFunctionValue(node, accessible, type)
			: Error(node, ReportHiddenMember(node.Member.SourceLocation, node.Member.Text, statics));
	}
	
	private bool DeclaresNonCaseMember(TypeSymbol type, string name) => FindFunctions(type, name).Length > 0 ||
	                                                                    GetStaticField(type, name) is not null ||
	                                                                    GetPropertyMember(type, name) is not null;
	
	private GlobalSymbol? GetStaticField(TypeSymbol type, string name) =>
		FindLocal(type, name) as GlobalSymbol ?? type.GetStaticField(name);
	
	private MethodSymbol[] FindStatics(TypeSymbol type, string name) =>
		[..FindFunctions(type, name).Where(static function => !function.HasReceiver)];
	
	private Diagnostic? ReportHiddenStatic(string name, SourceLocation location)
	{
		for (var type = CurrentResolutionContext.ContainingType; type is not null; type = type.ContainingType)
		{
			var hidden = FindStatics(type, name)
				.Where(method => !CanAccess(type, method.Function))
				.ToList();
			
			if (hidden.Count > 0)
				return ReportHiddenMember(location, name, hidden);
		}
		
		return null;
	}
	
	private DiagnosticText DescribeMissingStatic(TypeSymbol type, string name) =>
		FindFunctions(type, name).Length > 0 ? "Cannot use methods through types"
		: FindField(type, name) is not null ? "Cannot use fields through types"
		: DescribeAbsentMember(type, name);
}