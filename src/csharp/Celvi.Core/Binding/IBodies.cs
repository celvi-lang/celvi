using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public interface IBodies
{
	TemplateTable Templates { get; }
	bool IsGenerating { get; }
	
	bool Declares(IDeclarationNode declaration);
	
	bool IsWaiting(IDeclarationNode owner);
	
	void Await(IDeclarationNode container, IEnumerable<IDeclarationNode> declarations);
	
	void Generate();
	
	void RequireName(string name, IEnumerable<FileSymbol> files);
	
	void RequireModule(IEnumerable<FileSymbol> files, FieldView view);
	
	void RequireImplementations(TypeSymbol type, TraitSymbol trait);
	
	void RequireBlocks(TypeSymbol type, Func<ImplSymbol, bool> isRelevant);
	
	T Search<T>(string name, Func<T> find);
	
	void RequireRequirements(TraitSymbol trait);
	
	void RequireConstraints(TypeParameterSymbol parameter);
	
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
	
	void Report(IReadOnlyCollection<Diagnostic> errors);
	
	T Detach<T>(Func<T> resolve, IDeclarationNode? owner = null, List<Diagnostic>? errors = null);
}