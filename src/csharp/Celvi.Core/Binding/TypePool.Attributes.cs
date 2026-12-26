using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed record DeclaredAttributes
(
	ImmutableArray<AttributeValue> Values,
	ImmutableArray<IResolvedExpressionNode> Forms
)
{
	public static DeclaredAttributes None { get; } = new([], []);
}

public sealed record AttributeCopy(object Node, TemplateBinding Binding, string Name);

public sealed partial class TypePool
{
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
	
	public void CheckInstances()
	{
		foreach (var type in _instanceMembers.Keys.ToList())
		{
			FindSize(type);
			CheckCopyAttributes(type);
		}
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
	
	public DeclaredAttributes GetDeclaredAttributes(object node) => _attributes.Ask(node);
	
	private ImmutableArray<AttributeValue> GetAttributes(object? node, string name, TemplateBinding? copy)
	{
		if (node is null)
			return [];
		
		var declared = GetDeclaredAttributes(node);
		return copy is { Instance: not null } && !declared.Forms.IsEmpty
			? _copyAttributes.Ask(new(node, copy, name))
			: declared.Values;
	}
	
	private ImmutableArray<AttributeValue> ReportAttributeCycle(AttributeCopy copy)
	{
		AddInstanceError(copy.Binding.Instance!, GetDeclaredAttributes(copy.Node).Forms[0].Syntax.SourceLocation,
			"Attributes cannot depend on themselves");
		
		return [];
	}
	
	private ImmutableArray<AttributeValue> FoldCopyAttributes(AttributeCopy copy)
	{
		var instance = copy.Binding.Instance!;
		var map = copy.Binding.Substitution;
		var attributes = new List<AttributeValue>();
		foreach (var form in GetDeclaredAttributes(copy.Node).Forms)
		{
			var location = form.Syntax.SourceLocation;
			switch (Fold(copy.Binding, evaluator => evaluator.EvaluateInstance(form, map)))
			{
				case InvalidConstant:
					break;
				
				case { } value when attributes.Any(attribute => attribute.Type == value.Type):
					AddInstanceError(instance, location,
						$"'{value.Type.Name}' is given more than once to '{copy.Name}'");
					
					break;
				
				case { } value:
					attributes.Add(new(value.Type, value, location));
					break;
				
				default:
					var faults = Fold(copy.Binding, evaluator => evaluator.FindInstanceFault(form, map)) is not null;
					AddInstanceError(instance, location,
						$"The '{Substitute(form.Type, map).Name}' attribute of '{copy.Name}' {(faults ? "overflows" : "must be a constant")}");
					
					break;
			}
		}
		
		return [..attributes];
	}
}