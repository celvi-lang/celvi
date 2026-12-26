using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public interface IBodies
{
	TemplateTable Templates { get; }
	
	bool Declares(IDeclarationNode declaration);
	
	ConstantBody? ResolveBody(FunctionSymbol function);
	
	IResolvedExpressionNode ResolveInitializer(IExpressionNode initializer, TypeSymbol? type,
		ResolutionContext context);
	
	Constant? EvaluateConstant(IExpressionNode expression, ResolutionContext context, TypeSymbol? targetType);
	
	ValueParameterUse? FindValueParameterUse(IExpressionNode expression, ResolutionContext context);
	
	ResolutionContext WithTemplate(ResolutionContext context, object member);
	
	void RegisterLocalMembers(IEnumerable<IDeclarationNode> declarations);
	
	IReadOnlyList<InstanceCopy> ExpandInstance(RecordSymbol instance);
	
	IReadOnlyList<CaseCopy> ExpandEnumInstance(EnumSymbol instance);
	
	IReadOnlyList<TraitType> ExpandRequirements(TraitType trait);
	
	MemberCopies ExpandTrait(TraitType trait);
	
	MemberCopies ExpandImpl(ImplSymbol impl, NamedTypeSymbol type);
	
	T Detach<T>(Func<T> resolve, IDeclarationNode? owner = null, List<Diagnostic>? errors = null);
}