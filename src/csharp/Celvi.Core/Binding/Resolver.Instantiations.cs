using System.Collections.Immutable;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly record struct Instantiation
	(
		(Symbol Owner, TypeParameterSymbol Parameter) From,
		(Symbol Owner, TypeParameterSymbol Parameter) To,
		bool IsExpansive,
		SourceLocation Location
	)
	{
		public ErrorContainment.Owner ErrorOwner { get; init; }
	}
	
	private sealed record GenericUse
	(
		FunctionSymbol? Caller,
		FunctionSymbol Callee,
		ImmutableArray<TypeSymbol> TypeArguments,
		SourceLocation Location
	)
	{
		public ErrorContainment.Owner ErrorOwner { get; init; }
	}
	
	private readonly List<GenericUse> _genericUses = [];
	private readonly List<Instantiation> _instantiations = [];
	
	public HashSet<LocalVariableSymbol> UsedLocals { get; } = [];
	
	private void MarkUsed(LocalVariableSymbol local)
	{
		while (local.Captured is LocalVariableSymbol captured)
			local = captured;
		
		Note(local);
	}
	
	private void TrackFunctionUse(FunctionInfo info, IExpressionNode syntax)
	{
		MarkUsed(info.Symbol);
		if (!_signatures.IsLocal(info.Symbol) || info.File?.Module != CurrentResolutionContext.File.Module)
			Note(info);
		
		if (info.TypeArguments.IsDefaultOrEmpty)
			return;
		
		var caller = FindGenericCaller(CurrentResolutionContext);
		Note(new GenericUse(caller, info.Symbol, info.TypeArguments, syntax.SourceLocation)
			{ ErrorOwner = CurrentOwner });
		
		for (var i = 0; i < info.TypeArguments.Length && caller is not null; i++)
			AddInstantiations(caller, caller.TypeParameters, info.TypeArguments[i], info.Symbol,
				info.Symbol.TypeParameters[i], syntax.SourceLocation);
	}
	
	private void AddInstantiations(Symbol owner, ImmutableArray<TypeParameterSymbol> parameters, TypeSymbol argument,
		Symbol target, TypeParameterSymbol targetParameter, SourceLocation location)
	{
		foreach (var parameter in parameters.Where(parameter => Mentions(argument, parameter)))
			AddInstantiation(new((owner, parameter), (target, targetParameter), argument != parameter, location));
	}
	
	private static FunctionSymbol? FindGenericCaller(ResolutionContext context)
	{
		if (context.ContainingFunction is not { Symbol: { TypeParameters.IsEmpty: false } caller })
			return null;
		
		while (caller is { Syntax: LambdaDeclarationNode, ContainingFunction.Symbol: var enclosing })
			caller = enclosing;
		
		return caller;
	}
	
	private void TrackTypeInstance(ResolutionContext context, TypeSymbol type, SourceLocation location)
	{
		ExpandImpls(type);
		CheckInstanceRequirements(type);
		ReportInstanceErrors(type, location);
		if (FindGenericCaller(context) is { } caller)
			RecordInstantiations(caller, caller.TypeParameters, type, location);
	}
	
	private void RecordInstantiations(Symbol owner, ImmutableArray<TypeParameterSymbol> parameters, TypeSymbol type,
		SourceLocation location)
	{
		switch (type)
		{
			case NamedTypeSymbol { Definition.IsGenericDefinition: true } named:
				for (var i = 0; i < named.TypeArguments.Length; i++)
				{
					AddInstantiations(owner, parameters, named.TypeArguments[i], named.Definition,
						named.Definition.TypeParameters[i], location);
					
					RecordInstantiations(owner, parameters, named.TypeArguments[i], location);
				}
				
				break;
			
			case PointerType pointer:
				RecordInstantiations(owner, parameters, pointer.BaseType, location);
				break;
			
			case ArrayType array:
				RecordInstantiations(owner, parameters, array.ElementType, location);
				break;
			
			case FunctionType function:
				foreach (var part in function.ParameterTypes.Append(function.ReturnType))
					RecordInstantiations(owner, parameters, part, location);
				
				break;
		}
	}
	
	private void RecordDeclarationInstantiations()
	{
		foreach (var symbol in _symbolTable.DeclarationSymbols.Values)
		{
			using var frame = Own(symbol);
			switch (symbol)
			{
				case NamedTypeSymbol { IsGenericDefinition: true } definition:
					RecordFieldInstantiations(definition);
					break;
				
				case FunctionSymbol { TypeParameters.IsEmpty: false, Syntax: FunctionNode node } function:
					RecordSignatureInstantiations(function, node);
					break;
			}
		}
	}
	
	private void RecordFieldInstantiations(NamedTypeSymbol definition)
	{
		IEnumerable<FieldSymbol> fields = definition switch
		{
			RecordSymbol record => _typePool.GetMembers(record).OfType<FieldSymbol>().Concat(record.FieldForms),
			EnumSymbol enumType => _typePool.GetPayloadFields(enumType)
				.Concat(enumType.CaseForms.SelectMany(static form => form.Fields)),
			_ => []
		};
		
		foreach (var field in fields)
		{
			if (field.Node is { } node && _typePool.TryGetTypeOfMember(field, out var type))
				RecordInstantiations(definition, definition.TypeParameters, type, node.Type.SourceLocation);
		}
		
		if (_typePool.GetDestructor(definition) is not { Symbol: var destructor })
			return;
		
		foreach (var parameter in definition.TypeParameters.Where(destructor.TypeParameters.Contains))
			AddInstantiation(new((definition, parameter), (destructor, parameter), false, destructor.Definition));
	}
	
	private void RecordSignatureInstantiations(FunctionSymbol function, FunctionNode node)
	{
		var signature = _typePool.GetSignature(function).Signature;
		var offset = signature.ParameterTypes.Length - node.Parameters.Length;
		for (var i = 0; i < node.Parameters.Length && offset >= 0; i++)
			RecordInstantiations(function, function.TypeParameters, signature.GetDeclaredType(i + offset),
				node.Parameters[i].Type.SourceLocation);
		
		if (node.ReturnType is { } returnType)
			RecordInstantiations(function, function.TypeParameters, signature.ReturnType, returnType.SourceLocation);
	}
	
	private void AddInstantiation(Instantiation instantiation) =>
		Note(instantiation with { ErrorOwner = CurrentOwner });
	
	private static bool Mentions(TypeSymbol type, TypeParameterSymbol parameter) => type switch
	{
		TypeParameterSymbol other => other == parameter,
		NamedTypeSymbol named => named.TypeArguments.Any(argument => Mentions(argument, parameter)),
		PointerType pointer => Mentions(pointer.BaseType, parameter),
		ArrayType array => Mentions(array.ElementType, parameter),
		FunctionType or ClosureType => TypePool.FindTypeParameters(type).Contains(parameter),
		_ => false
	};
	
	public void ReportInfiniteInstantiations()
	{
		RecordDeclarationInstantiations();
		var edges = _instantiations.ToLookup(static instantiation => instantiation.From);
		var components = new Dictionary<(Symbol, TypeParameterSymbol), int>();
		var indices = new Dictionary<(Symbol, TypeParameterSymbol), (int Index, int Low)>();
		var stack = new Stack<(Symbol, TypeParameterSymbol)>();
		var count = 0;
		
		foreach (var node in _instantiations.Select(static instantiation => instantiation.From))
		{
			if (!indices.ContainsKey(node))
				Connect(node);
		}
		
		var locations = _instantiations
			.Where(instantiation => instantiation.IsExpansive &&
			                        components.GetValueOrDefault(instantiation.From, -1) ==
			                        components.GetValueOrDefault(instantiation.To, -2))
			.FirstOfEach(static instantiation => instantiation.Location);
		
		foreach (var instantiation in locations)
		{
			using var frame = Own(instantiation.ErrorOwner);
			Diagnostics.Error(instantiation.Location,
				$"Instantiating '{DescribeInstantiated(instantiation.To.Owner)}' never ends");
		}
		
		return;
		
		void Connect((Symbol, TypeParameterSymbol) node)
		{
			var index = indices.Count;
			indices[node] = (index, index);
			stack.Push(node);
			foreach (var next in edges[node].Select(static instantiation => instantiation.To))
			{
				if (!indices.ContainsKey(next))
				{
					Connect(next);
					indices[node] = (index, Math.Min(indices[node].Low, indices[next].Low));
				}
				else if (stack.Contains(next))
				{
					indices[node] = (index, Math.Min(indices[node].Low, indices[next].Index));
				}
			}
			
			if (indices[node].Low != index)
				return;
			
			var component = count++;
			(Symbol, TypeParameterSymbol) member;
			do
			{
				member = stack.Pop();
				components[member] = component;
			} while (member != node);
		}
	}
	
	private static string DescribeInstantiated(Symbol owner) => owner switch
	{
		FunctionSymbol { Property: { ContainingType: { } type } property } => $"{type.Name}.{property.Name}",
		FunctionSymbol { Property: { } property } => property.Name,
		_ => owner.Name
	};
	
	private void RecordGenericUses(IReadOnlyList<IResolvedExpressionNode> args, ICallable instantiated)
	{
		if (survey is null)
			return;
		
		for (var i = 0; i < args.Count && i < instantiated.ParameterTypes.Length; i++)
			RecordMaterialization(args[i], instantiated.ParameterTypes[i]);
	}
}