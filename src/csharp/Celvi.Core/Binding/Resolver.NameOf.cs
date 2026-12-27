using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedExpressionNode Visit(NameOfExpressionNode node)
	{
		var named = new List<Symbol>();
		var parts = new List<IResolvedExpressionNode>();
		var defined = IsDefinedName(node.Name, named, parts);
		if (FindNamedToken(node.Name) is { } token)
		{
			foreach (var symbol in named.SelectMany(static symbol =>
				         symbol is AmbiguousSymbol ambiguous ? ambiguous.Candidates : [symbol]))
				Record(token, symbol);
		}
		
		if (!defined)
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType) { Parts = [..parts] };
		
		var name = FindNamedToken(node.Name) ?? throw new InvalidOperationException();
		return new ResolvedLiteralExpressionNode(NativeSymbols.UntypedString, name.Text, node) { Parts = [..parts] };
	}
	
	private static Token? FindNamedToken(IExpressionNode name) => name switch
	{
		AccessExpressionNode access => access.Member,
		VarExpressionNode variable => variable.Identifier,
		IndexerExpressionNode indexer => FindNamedToken(indexer.Target),
		_ => null
	};
	
	private static IndexerExpressionNode? FindIndexer(IExpressionNode name) => name switch
	{
		AccessExpressionNode access => FindIndexer(access.Target),
		IndexerExpressionNode indexer => indexer,
		_ => null
	};
	
	private bool IsDefinedName(IExpressionNode name, List<Symbol> named, List<IResolvedExpressionNode> parts)
	{
		var context = CurrentResolutionContext;
		switch (name)
		{
			case VarExpressionNode variable when context.Resolve(variable.Identifier.Text, FindNamedMember) is
				{ } resolved:
				if (resolved is LocalVariableSymbol local)
					MarkUsed(local);
				else
					MarkUsed(resolved);
				
				named.Add(resolved);
				return true;
			
			case VarExpressionNode variable when CurrentScope.ResolveLabel(variable.Identifier.Text) is not null:
				return true;
			
			case VarExpressionNode variable:
				Diagnostics.Add(ReportUndefinedName(variable, variable.Identifier.Text));
				return false;
			
			case IndexerExpressionNode indexer when context.TryResolveExpressionAsType(indexer) is { } type:
				return type is not InvalidType;
			
			case IndexerExpressionNode indexer when ResolveExplicitFunctionValue(indexer) is { } function:
				parts.Add(function);
				return !IsInvalid(function);
			
			case IndexerExpressionNode indexer:
				return RejectIndexer(indexer, parts);
			
			case AccessExpressionNode access when context.ResolveModule(access.Target) is { } module:
				if (context.ResolveMember(module, access.Member.Text) is { } member)
				{
					MarkUsed(member);
					named.Add(member);
					return true;
				}
				
				Diagnostics.Add(context.ReportUndefinedMember(access.Member.SourceLocation, module,
					access.Member.Text));
				
				return false;
			
			case AccessExpressionNode access when context.TryResolveExpressionAsType(access.Target) is { } type:
				if (type is InvalidType)
					return false;
				
				if (type is not EnumSymbol enumType || GetStaticField(enumType, access.Member.Text) is not null ||
				    GetPropertyMember(enumType, access.Member.Text) is not null ||
				    GetMethods(enumType, access.Member.Text).Any())
					return HasMember(type, access.Member, named);
				
				if (FindCase(enumType, access.Member) is not { } enumCase)
					return false;
				
				named.Add(enumCase);
				return true;
			
			case AccessExpressionNode access when TypeOverloads.FindFamily(context.FindNamed(access.Target)) is
				{ } family:
				List<Symbol> found =
				[
					..family.Select(member => member switch
					{
						TypeSymbol type => FindNamedMember(type, access.Member.Text),
						TraitSymbol trait => trait.GetFunctions(access.Member.Text).FirstOrDefault()?.Function,
						_ => null
					}).OfType<Symbol>()
				];
				
				if (found.Count == 0)
				{
					Diagnostics.Error(access.Member.SourceLocation,
						$"No '{access.Target.SourceLocation.GetText()}' has a member '{access.Member.Text}'");
					
					return false;
				}
				
				found.ForEach(MarkUsed);
				named.AddRange(found);
				return true;
			
			case AccessExpressionNode access when FindIndexer(access.Target) is { } indexer:
				return RejectIndexer(indexer, parts);
			
			case AccessExpressionNode access:
				var target = AsPlace(VisitNode(access.Target, null));
				parts.Add(target);
				return !IsInvalid(target) &&
				       HasMember(GetMemberOwner(target.Type, access.Member.Text), access.Member, named);
			
			default:
				return false;
		}
	}
	
	private bool RejectIndexer(IndexerExpressionNode indexer, List<IResolvedExpressionNode> parts)
	{
		if (IsDefinedName(indexer.Target, [], parts))
			Diagnostics.Error(indexer.SourceLocation, "Expected a name");
		
		return false;
	}
	
	private Symbol? FindNamedMember(TypeSymbol type, string name)
	{
		if (FindNamedCase(type, name) is { } enumCase)
			return enumCase;
		
		if (GetPropertyMember(type, name) is { } property)
			return property;
		
		List<Symbol> functions = [..GetMethods(type, name).Select(static method => method.Function)];
		return functions switch
		{
			[var function] => function,
			[_, ..] => new AmbiguousSymbol(name, functions),
			_ => FindMember(type, name)
		};
	}
	
	private bool HasMember(TypeSymbol type, Token member, List<Symbol> named)
	{
		if (GetStaticField(type, member.Text) is { } global)
		{
			MarkUsed(global);
			named.Add(global);
			return IsAccessibleMember(type, member, global.Visibility);
		}
		
		if (GetPropertyMember(type, member.Text) is { } property)
		{
			named.Add(property);
			return IsAccessibleMember(type, member, property.Visibility);
		}
		
		if (GetMethods(type, member.Text).Select(static method => method.Function).ToList() is [_, ..] functions)
		{
			functions.ForEach(MarkUsed);
			named.AddRange(functions);
			if (functions.Any(function => CanAccess(type, function)))
				return true;
			
			Diagnostics.Add(ReportHiddenMember(member.SourceLocation, member.Text, functions));
			return false;
		}
		
		var resolved = FindMember(type, member.Text);
		if (resolved is not null)
			named.Add(resolved);
		
		switch (resolved)
		{
			case FieldSymbol field when !CanAccess(type, field.Visibility):
				Diagnostics.Add(DiagnosticReporter.ReportHidden(member.SourceLocation, member.Text, field.Visibility,
					true));
				
				return false;
			
			case not null:
				return true;
		}
		
		Diagnostics.Add(DescribeAbsentMember(type, member.Text).At(member.SourceLocation));
		return false;
	}
	
	private bool IsAccessibleMember(TypeSymbol type, Token member, Visibility visibility)
	{
		if (CanAccess(type, visibility))
			return true;
		
		Diagnostics.Add(DiagnosticReporter.ReportHidden(member.SourceLocation, member.Text, visibility, true));
		return false;
	}
}