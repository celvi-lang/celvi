using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Symbols;

namespace Celvi.Core.Binding;

public interface IDeclarations
{
	ModuleIndex Modules { get; }
	
	ConstantEvaluator Evaluator { get; }
	
	void FinishImpls(TypeSymbol definition);
	
	ImmutableArray<Conformance> FindImplied(Conformance conformance);
	
	void FindWitnesses(Conformance conformance);
	
	void ResolveFields(NamedTypeSymbol type, bool isGenerated);
	
	TypeSymbol ResolveMatchedType(EnumSymbol enumType);
	
	IntegerType ResolveCaseValues(EnumSymbol enumType);
	
	FunctionInfo? ResolveSignature(FunctionSymbol function);
	
	TypeSymbol ResolveGlobalType(GlobalSymbol global);
	
	GlobalInfo? ResolveGlobal(GlobalSymbol global);
	
	TypeSymbol? ResolveDefaultArgument(TypeParameterSymbol parameter);
	
	DeclaredAttributes ResolveAttributes(object node);
	
	void ReportCycle(IReadOnlyList<(AnswerKind Kind, object Key)> cycle);
}