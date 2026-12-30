using System.Collections.Immutable;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed class DescriptionWriter
{
	private readonly List<IDescriptionPart> _parts = [];
	
	public int WrittenLength => _parts.OfType<WrittenPart>().Sum(static part => part.Text.Length);
	
	public Description ToDescription() => new(_parts);
	
	public DescriptionWriter Write(string text, Symbol? symbol = null)
	{
		_parts.Add(new WrittenPart(text, symbol));
		return this;
	}
	
	public DescriptionWriter Write(Description description)
	{
		_parts.AddRange(description.Parts);
		return this;
	}
	
	public DescriptionWriter WriteSource(SourceLocation location)
	{
		_parts.Add(new SourcePart(location));
		return this;
	}
	
	public DescriptionWriter WriteHeader(SourceLocation name, Token? visibility = null)
	{
		_parts.Add(new HeaderPart(name, visibility));
		return this;
	}
	
	public DescriptionWriter WriteType(TypeSymbol type)
	{
		switch (type)
		{
			case NamedTypeSymbol named:
				return Write(named.Definition.Name, named)
					.WriteArguments(named.TypeArguments.Take(named.ShownArguments));
			
			case TraitType trait:
				return Write(trait.Trait.Name, trait).WriteArguments(trait.Arguments.Take(trait.ShownArguments));
			
			case PointerType { BaseType: DynType dyn } pointer:
				return Write(pointer.IsReadOnly ? "dyn[" : "dyn[mut ").WriteDynTarget(dyn).Write("]");
			
			case PointerType pointer when pointer.BaseType != NativeSymbols.Void:
				return Write(pointer.IsReadOnly ? "imm" : "ptr").WriteArguments([pointer.BaseType]);
			
			case DynType dyn:
				return Write("*dyn[").WriteDynTarget(dyn).Write("]");
			
			case FStrType fstr:
				return Write("fstr[").WriteDynTarget(fstr.Value).Write("]");
			
			case ArrayType { LengthParameter: { } length } array:
				return Write("array").WriteArguments([array.ElementType, length]);
			
			case ArrayType array:
				return Write("array[").WriteType(array.ElementType).Write($", {array.Length}]");
			
			case ClosureType closure:
				return WriteType(closure.Signature);
			
			case FunctionType function:
				return WriteFunctionType(function);
			
			default:
				return Write(type.Name, type is TypeParameterSymbol ? type : null);
		}
	}
	
	private DescriptionWriter WriteDynTarget(DynType dyn) =>
		(dyn.Instance ?? (TypeSymbol?)dyn.Parameter ?? dyn.Function) is { } target ? WriteType(target) : this;
	
	private DescriptionWriter WriteFunctionType(FunctionType function)
	{
		Write(function.IsExternal ? "ext fun[" : "fun[");
		for (var i = 0; i < function.ParameterTypes.Length; i++)
		{
			if (i > 0)
				Write(", ");
			
			if (function.HasVariadicParameter && i == function.ParameterTypes.Length - 1)
				Write("...");
			
			WriteType(function.ParameterTypes[i]);
		}
		
		var isEmpty = function.ParameterTypes.IsEmpty && !function.IsVariadic;
		if (function.IsVariadic)
			Write(function.ParameterTypes.IsEmpty ? "..." : ", ...");
		
		if (function.ReturnType != NativeSymbols.Void)
			Write(isEmpty ? "-> " : " -> ").WriteType(function.ReturnType);
		
		return Write("]");
	}
	
	private DescriptionWriter WriteArguments(IEnumerable<TypeSymbol> arguments)
	{
		var separator = "[";
		foreach (var argument in arguments)
		{
			Write(separator).WriteType(argument);
			separator = ", ";
		}
		
		return separator == "[" ? this : Write("]");
	}
	
	public DescriptionWriter WriteInstance(ImmutableArray<TypeParameterSymbol> parameters,
		ImmutableArray<TypeSymbol> arguments)
	{
		foreach (var (parameter, argument) in parameters.Zip(arguments))
		{
			if (parameter != argument && parameter is { IsSelf: false, IsImplicit: false })
				Write("\n").Write(parameter.Name, parameter).Write(" = ").WriteType(argument);
		}
		
		return this;
	}
}