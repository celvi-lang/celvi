using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class SignatureCollector
{
	private readonly OrderedDictionary<object, (IDeclarationNode Owner, ImmutableArray<AttributeNode> Written,
		Func<ResolutionContext> Context)> _attributeOwners = [];
	
	private void RegisterAttributes(FileNode file)
	{
		RegisterMemberAttributes(file.Declarations);
		foreach (var declaration in file.Declarations)
		{
			var symbol = _symbolTable.DeclarationSymbols[declaration];
			switch (declaration)
			{
				case RecordNode record:
					AddAttributeOwner(record, record, record.Attributes, () => _declarations[symbol].Context);
					RegisterMemberAttributes(record.Members.Concat(record.Forms));
					break;
				
				case EnumNode enumNode:
					AddAttributeOwner(enumNode, enumNode, enumNode.Attributes, () => _declarations[symbol].Context);
					foreach (var enumCase in enumNode.Cases.Concat(enumNode.CaseForms))
						AddAttributeOwner(enumCase, enumNode, enumCase.Attributes, () => WithTemplate(
							_declarations[symbol].Context with { ContainingType = (EnumSymbol)symbol }, enumCase));
					
					RegisterMemberAttributes(enumNode.Members);
					break;
				
				case TraitNode trait:
					AddAttributeOwner(trait, trait, trait.Attributes, () => _declarations[symbol].Context);
					break;
			}
		}
	}
	
	private void AddAttributeOwner(object node, IDeclarationNode owner, ImmutableArray<AttributeNode> attributes,
		Func<ResolutionContext> context)
	{
		if (!attributes.IsEmpty)
			_attributeOwners[node] = (owner, attributes, context);
	}
	
	private void RegisterMemberAttributes(IEnumerable<IDeclarationNode> members)
	{
		foreach (var member in members)
		{
			var symbol = _symbolTable.DeclarationSymbols[member];
			var attributes = member switch
			{
				FieldNode field => field.Attributes,
				FunctionNode function => function.Attributes,
				PropertyNode property => property.Attributes,
				GlobalNode global => global.Attributes,
				_ => []
			};
			
			AddAttributeOwner(member, member, attributes, () => _declarations[symbol].Context);
			if (member is not FunctionNode owner)
				continue;
			
			foreach (var parameter in owner.Parameters)
				AddAttributeOwner(parameter, owner, parameter.Attributes, () => _declarations[symbol].Context);
		}
	}
	
	private void ReportUnreadAttributes()
	{
		foreach (var (_, declaration) in _declarations)
		{
			var node = declaration.Node;
			var attributes = node switch
			{
				FunctionNode written => written.Attributes,
				PropertyNode property => property.Attributes,
				GlobalNode constant => constant.Attributes,
				_ => []
			};
			
			if (!attributes.IsEmpty && !_attributeOwners.ContainsKey(node))
				Diagnostics.Add(new(DiagnosticSeverity.Error, attributes[0].Hash.SourceLocation,
					"Cannot give attributes to members of traits and 'impl' blocks"));
			
			if (node is not IFunctionNode function)
				continue;
			
			foreach (var parameter in function.Parameters.Where(parameter =>
				         !parameter.Attributes.IsEmpty && !_attributeOwners.ContainsKey(parameter)))
				Diagnostics.Add(new(DiagnosticSeverity.Error, parameter.Attributes[0].Hash.SourceLocation,
					"Cannot give attributes to these parameters"));
		}
	}
	
	DeclaredAttributes IDeclarations.ResolveAttributes(object node)
	{
		if (!_attributeOwners.TryGetValue(node, out var declared))
			return DeclaredAttributes.None;
		
		var (owner, written, getContext) = declared;
		var context = getContext();
		using var frame = Own(owner);
		var templates = bodies!.Templates;
		var isForm = templates.IsForm(node) || templates.IsForm(owner) || templates.IsStandIn(owner) ||
		             context.Template?.Binding is { HasOpenLoops: true };
		
		var attributes = written
			.Select(attribute => EvaluateAttribute(attribute, context, isForm))
			.OfType<(IResolvedExpressionNode Form, AttributeValue Value)>()
			.ToList();
		
		foreach (var repeated in attributes.Select(static attribute => attribute.Value)
			         .GroupBy(static attribute => attribute.Type)
			         .Where(static g => g.Count() > 1)
			         .SelectMany(static g => g))
			Diagnostics.Add(new(DiagnosticSeverity.Error, repeated.Location,
				$"'{repeated.Type.Name}' is given more than once"));
		
		return new([..attributes.Select(static attribute => attribute.Value)],
			attributes.Any(static attribute => attribute.Value.Value is ParametricConstant)
				? [..attributes.Select(static attribute => attribute.Form)]
				: []);
	}
	
	private (IResolvedExpressionNode Form, AttributeValue Value)? EvaluateAttribute(AttributeNode attribute,
		ResolutionContext context, bool isForm)
	{
		var value = attribute.Value;
		if (value is CallExpressionNode { Arguments.IsEmpty: true, CloseParen: { } close } call &&
		    context.TryResolveExpressionAsType(call.Target) is not null)
		{
			var (source, range) = call.OpenParen.SourceLocation;
			var parentheses = new SourceLocation(source, range.Join(close.SourceLocation.Range));
			Diagnostics.Add(new(DiagnosticSeverity.Hint, parentheses, "Redundant '()'")
			{
				Lint = Lints.Redundant,
				Fixes = [DiagnosticFix.RemoveExactly("Remove redundant '()'", parentheses)]
			});
		}
		else if (context.TryResolveExpressionAsType(value) is not null)
			value = new CallExpressionNode(value, [], value.SourceLocation)
			{
				OpenParen = new Token(TokenType.OpOpenParen, value.SourceLocation, "(")
			};
		
		var errors = Diagnostics.ErrorCount;
		var resolved = bodies!.ResolveInitializer(value, null, context);
		var constant = InCopy(context, () => EvaluateChecked(resolved));
		if (isForm && (constant is null
			    ? IsParametric(resolved)
			    : constant is not InvalidConstant && TypePool.ContainsTypeParameters(constant.Type)))
			constant = new ParametricConstant(resolved);
		
		if (constant is null or InvalidConstant)
		{
			if (Diagnostics.ErrorCount == errors)
				Diagnostics.Add(new(DiagnosticSeverity.Error, attribute.Value.SourceLocation,
					"Attributes must be constants"));
			
			return null;
		}
		
		if (DescribeInvalidAttribute(constant.Type) is { } message)
		{
			Diagnostics.Add(new(DiagnosticSeverity.Error, attribute.Value.SourceLocation, message));
			return null;
		}
		
		return (resolved, new(constant.Type, constant, attribute.Value.SourceLocation));
	}
	
	private static string? DescribeInvalidAttribute(TypeSymbol type) => type switch
	{
		RecordSymbol { IsUnion: true } => "Cannot use unions as attributes",
		NamedTypeSymbol { IsOwn: true } => "Cannot use 'own' types as attributes",
		RecordSymbol or EnumSymbol => null,
		_ => $"Cannot use '{type.Name}' as an attribute"
	};
}