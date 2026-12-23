using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	private readonly Dictionary<object, ImmutableArray<AttributeValue>> _attributes =
		new(ReferenceEqualityComparer.Instance);
	
	private readonly Dictionary<object, ImmutableArray<IResolvedExpressionNode>> _attributeForms =
		new(ReferenceEqualityComparer.Instance);
	
	private readonly Dictionary<(object Node, TemplateBinding Copy), ImmutableArray<AttributeValue>?> _copyAttributes =
		[];
	
	public Action<object>? ResolveAttributes { get; set; }
	public Func<IResolvedExpressionNode, TemplateBinding, (Constant? Value, bool Faults)>? FoldAttribute { get; set; }
	
	public void SetAttributes(object node, ImmutableArray<AttributeValue> attributes) => _attributes[node] = attributes;
	
	public void SetAttributeForms(object node, ImmutableArray<IResolvedExpressionNode> forms) =>
		_attributeForms[node] = forms;
	
	public ImmutableArray<AttributeValue> GetAttributes(FieldSymbol field) =>
		GetAttributes(field.Node, field.Name, field.Copy);
	
	public ImmutableArray<AttributeValue> GetAttributes(EnumCaseSymbol enumCase) =>
		GetAttributes(enumCase.Node, enumCase.Name, enumCase.Copy);
	
	public ImmutableArray<AttributeValue> GetAttributes(TypeSymbol type) => type switch
	{
		RecordSymbol record => GetAttributes(record.Node, record.Name, null),
		EnumSymbol enumType => GetAttributes(enumType.Node, enumType.Name, null),
		TraitType trait => GetAttributes(trait.Trait.Node, trait.Name, null),
		_ => []
	};
	
	public void CheckCopyAttributes()
	{
		foreach (var type in _instanceCopies.Keys.Concat<TypeSymbol>(_caseCopies.Keys).ToList())
			CheckCopyAttributes(type);
	}
	
	public void CheckCopyAttributes(TypeSymbol type)
	{
		if (type is RecordSymbol record)
			foreach (var copy in ExpandInstance(record))
				CheckCopyAttributes(copy.Member);
		
		if (type is EnumSymbol enumType)
			foreach (var copy in ExpandEnumInstance(enumType))
				GetAttributes(copy.Case);
	}
	
	private void CheckCopyAttributes(Symbol member)
	{
		switch (member)
		{
			case FieldSymbol field:
				GetAttributes(field);
				break;
			
			case PropertySymbol property:
				GetAttributes(property.Node, property.Name, property.Copy);
				break;
			
			case GlobalSymbol global:
				GetAttributes(global.Syntax, global.Name, global.Copy);
				break;
			
			case MethodSymbol { Function: { Syntax: FunctionNode node } function }:
				GetAttributes(node, function.DeclaredName, function.Copy?.Binding);
				foreach (var parameter in node.Parameters)
					GetAttributes(parameter, parameter.Identifier.Text, function.Copy?.Binding);
				
				break;
		}
	}
	
	private ImmutableArray<AttributeValue> GetAttributes(object? node, string name, TemplateBinding? copy)
	{
		if (node is null)
			return [];
		
		Reads?.Recall((AnswerKind.Attributes, node));
		if (!_attributes.ContainsKey(node))
			ResolveAttributes?.Invoke(node);
		
		return copy is { Instance: { } instance } && _attributeForms.TryGetValue(node, out var forms)
			? Track((AnswerKind.Attributes, node, copy), () => GetCopyAttributes((node, copy), name, instance, forms))
			: _attributes.GetValueOrDefault(node, []);
	}
	
	private ImmutableArray<AttributeValue> GetCopyAttributes((object Node, TemplateBinding Copy) key, string name,
		TypeSymbol instance, ImmutableArray<IResolvedExpressionNode> forms)
	{
		if (_copyAttributes.TryGetValue(key, out var existing))
		{
			if (existing is null)
				AddInstanceError(instance, forms[0].Syntax.SourceLocation, "Attributes cannot depend on themselves");
			
			return existing ?? [];
		}
		
		_copyAttributes[key] = null;
		var attributes = new List<AttributeValue>();
		foreach (var form in forms)
		{
			var location = form.Syntax.SourceLocation;
			var type = Substitute(form.Type, key.Copy.Substitution);
			switch (FoldAttribute!(form, key.Copy))
			{
				case (InvalidConstant, _):
					break;
				
				case ({ } value, _) when attributes.Any(attribute => attribute.Type == value.Type):
					AddInstanceError(instance, location, $"'{value.Type.Name}' is given more than once to '{name}'");
					break;
				
				case ({ } value, _):
					attributes.Add(new(value.Type, value, location));
					break;
				
				case var (_, faults):
					AddInstanceError(instance, location,
						$"The '{type.Name}' attribute of '{name}' {(faults ? "overflows" : "must be a constant")}");
					
					break;
			}
		}
		
		_copyAttributes[key] = [..attributes];
		return [..attributes];
	}
}