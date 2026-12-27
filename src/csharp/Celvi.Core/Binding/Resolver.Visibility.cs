using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private MethodSymbol[] FindAccessible(TypeSymbol owner, IEnumerable<MethodSymbol> methods) =>
		[..methods.Where(method => CanAccess(owner, method.Function))];
	
	private bool CanAccess(TypeSymbol owner, Visibility visibility) =>
		CurrentResolutionContext.CanAccess(owner, visibility);
	
	private bool CanAccess(TypeSymbol owner, FunctionSymbol function) =>
		CanAccess(owner, function.Visibility, function.Trait, function.Impl);
	
	private bool CanAccess(TypeSymbol owner, PropertySymbol property) =>
		CanAccess(owner, property.Visibility, property.Trait, property.Impl);
	
	private bool CanAccess(TypeSymbol owner, Visibility visibility, TraitSymbol? trait, ImplSymbol? impl)
	{
		if (trait is null && impl is null)
			return CanAccess(owner, visibility);
		
		if (impl is { IsExtension: true })
			return IsVisibleExtensionMember(impl, visibility);
		
		var context = CurrentResolutionContext;
		if (visibility == Visibility.Private)
			return trait is null ? context.ImplBlock == impl : context.Trait == trait;
		
		if (visibility == Visibility.Module && trait is not null)
			return context.IsInModuleOf(trait);
		
		return impl is not { Node.Traits.IsEmpty: true } || CanAccess(owner, visibility);
	}
	
	private static Diagnostic ReportHiddenMember(SourceLocation location, string name,
		IEnumerable<MethodSymbol> methods) =>
		ReportHiddenMember(location, name, methods.Select(static method => method.Function));
	
	private static Diagnostic ReportHiddenMember(SourceLocation location, string name,
		IEnumerable<FunctionSymbol> functions)
	{
		var widest = functions.MaxBy(static function => function.Visibility)!;
		return ReportHidden(location, name, widest.Visibility, widest.Trait, widest.Impl);
	}
	
	private static Diagnostic ReportHidden(SourceLocation location, string name, Visibility visibility,
		TraitSymbol? trait, ImplSymbol? impl) => (trait, impl) switch
	{
		(not null, _) when visibility == Visibility.Private => DiagnosticReporter.ReportHidden(location, name, "trait"),
		(_, { IsExtension: true }) when visibility == Visibility.Private =>
			DiagnosticReporter.ReportHidden(location, name, "file"),
		(_, not null) when visibility == Visibility.Private =>
			DiagnosticReporter.ReportHidden(location, name, "impl block"),
		_ => DiagnosticReporter.ReportHidden(location, name, visibility, true)
	};
}