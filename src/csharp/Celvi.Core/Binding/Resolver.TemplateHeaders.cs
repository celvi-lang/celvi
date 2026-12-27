using System.Collections.Immutable;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private readonly Dictionary<(IExpressionNode, IDeclarationNode?), IResolvedExpressionNode> _templateConditions = [];
	private readonly Dictionary<MetadataLoop, LocalVariableSymbol?> _templateIndexes = [];
	
	private bool isRereadingHeaders;
	
	private void ResolveTemplateHeaders(ImmutableArray<IDeclarationNode> written)
	{
		if (checkedCopy is not null)
			return;
		
		isRereadingHeaders = true;
		var headers = Gather(() =>
		{
			foreach (var template in written.OfType<TemplateNode>())
				ResolveTemplateHeader(template);
			
			return true;
		});
		
		UseOnly(headers, static finding => finding is not FoundDiagnostic);
		isRereadingHeaders = false;
	}
	
	private void ResolveTemplateHeader(TemplateNode template)
	{
		var context = CurrentResolutionContext;
		if (template.Condition is { } condition)
			VisitNode(condition, NativeSymbols.Bool);
		else if (VisitNode(template.Source!, null) is ResolvedTypeOfExpressionNode { Type: MetadataListType list })
		{
			var loop = new MetadataLoop(list, template.Binding!.Value.Text)
			{
				View = ViewFields(list.Described)
			};
			
			if (loop.BindsType)
			{
				Record(template.Binding.Value, loop.ItemType);
				context = context with { ScopedTypes = Append(context.ScopedTypes, loop.ItemType) };
			}
			else
			{
				_fieldTypeLoops[loop.ItemType] = loop;
				var variable = new LocalVariableSymbol(template.Binding.Value, _typePool.CreateLoopVariableType(loop),
					false) { IsLoopBinding = true };
				
				context = context with { LocalScope = CurrentScope.With(variable) };
			}
		}
		
		_resolutionContexts.Push(context);
		foreach (var nested in template.Members.OfType<TemplateNode>())
			ResolveTemplateHeader(nested);
		
		_resolutionContexts.Pop();
	}
	
	private ResolutionContext WithHeader(ResolutionContext context, TemplateBinding outer) =>
		context with { Template = TemplateScope.Of(outer.Generic), Diagnostics = Diagnostics };
	
	private readonly List<(TemplateNode Template, IDeclarationNode? Owner, Diagnostic Error)> _headerErrors = [];
	
	private void ReportHeader(TemplateNode template)
	{
		var owner = FindGeneratedOwner(template);
		Diagnostics.AddRange(_headerErrors.Where(IsReported).Select(static entry => entry.Error));
		_headerErrors.RemoveAll(IsReported);
		return;
		
		bool IsReported((TemplateNode Template, IDeclarationNode? Owner, Diagnostic Error) entry) =>
			entry.Template == template && entry.Owner == owner;
	}
	
	public IEnumerable<Diagnostic> FindUnreportedHeaders(IReadOnlyCollection<Diagnostic> reported) =>
		_headerErrors.Select(static entry => entry.Error).Where(error => !reported.Any(error.IsSameAs));
	
	private IDeclarationNode? FindGeneratedOwner(TemplateNode template) =>
		expandingOwner is { } owner && Templates.Choices.TryGetValue(owner, out var choices) &&
		choices.All(choice => choice.Template != template)
			? owner
			: null;
	
	private MetadataLoop? GetTemplateLoop(TemplateNode template, ResolutionContext context, TemplateBinding outer)
	{
		var key = (template, Owner: FindGeneratedOwner(template));
		if (_templateLoops.TryGetValue(key, out var cached))
			return cached;
		
		return _templateLoops[key] = ResolveHeader(template, key.Owner, WithHeader(context, outer), () =>
		{
			var source = CheckHeader(template, () => VisitNode(template.Source!, null),
				new ResolvedInvalidExpressionNode(template.Source!, NativeSymbols.Invalid));
			
			if (source is not ResolvedTypeOfExpressionNode { Type: MetadataListType list })
			{
				if (!IsInvalid(source))
					Diagnostics.Error(template.Source!.SourceLocation,
						$"Cannot generate {DescribeGenerated(template)} from type '{source.Type.Name}'");
				
				return null;
			}
			
			if (DependsOnSelf(template, source))
				return null;
			
			var loop = new MetadataLoop(list, template.Binding!.Value.Text) { View = ViewFields(list.Described) };
			_fieldTypeLoops[loop.ItemType] = loop;
			return loop;
		});
	}
	
	private T ResolveHeader<T>(TemplateNode template, IDeclarationNode? owner, ResolutionContext context,
		Func<T> resolve)
	{
		var errors = new List<Diagnostic>();
		var result = Separate(errors, () => ResolveIn(context, resolve));
		_headerErrors.AddRange(errors.Select(error => (template, owner, error)));
		return result;
	}
	
	private IResolvedExpressionNode GetTemplateCondition(TemplateNode template, ResolutionContext context,
		TemplateBinding outer)
	{
		var syntax = template.Condition!;
		var key = (syntax, Owner: FindGeneratedOwner(template));
		if (_templateConditions.TryGetValue(key, out var condition))
			return condition;
		
		return _templateConditions[key] = ResolveHeader(template, key.Owner, WithHeader(context, outer), () =>
		{
			var invalid = new ResolvedInvalidExpressionNode(syntax, NativeSymbols.Bool);
			var resolved = CheckHeader(template, () => VisitNode(syntax, NativeSymbols.Bool), invalid);
			return DependsOnSelf(template, resolved) ? invalid : resolved;
		});
	}
	
	private bool DependsOnSelf(TemplateNode template, IResolvedExpressionNode header)
	{
		if (CurrentResolutionContext.Trait is not { } trait || !DependsOn(header, trait.Self))
			return false;
		
		Diagnostics.Error(header.Syntax.SourceLocation, $"Cannot generate {DescribeGenerated(template)} from 'Self'");
		return true;
	}
	
	private static bool DependsOn(IResolvedExpressionNode node, TypeParameterSymbol parameter) =>
		GetMentionedTypes(node).Any(type => type is not null && Mentions(GetDescribed(type), parameter)) ||
		ConstantEvaluator.GetOperands(node).Any(operand => DependsOn(operand, parameter));
	
	private static IEnumerable<TypeSymbol?> GetMentionedTypes(IResolvedExpressionNode node) => node switch
	{
		ResolvedMetadataExpressionNode metadata => [metadata.Type, metadata.Described, metadata.Tested],
		ResolvedIsExpressionNode test =>
		[
			test.Pattern.TestedType, test.Pattern.AttributeOwner, test.Pattern.PairLoop?.Described,
			test.Pattern.PairLoop?.Pairing!.Source.Described
		],
		ResolvedSizeOfExpressionNode size => [size.Target],
		ResolvedAlignOfExpressionNode alignment => [alignment.Target],
		_ => [node.Type]
	};
	
	private static TypeSymbol GetDescribed(TypeSymbol type) => type switch
	{
		TypeInfoType info => info.Described,
		MetadataListType list => list.Described,
		LoopItemType item => item.Loop.Described,
		_ => type
	};
	
	private bool? EvaluateCondition(TemplateNode template, ResolutionContext context, TemplateBinding outer,
		bool isOpen = false)
	{
		var condition = GetTemplateCondition(template, context, outer);
		if (IsInvalid(condition))
			return null;
		
		var (holds, error) = _typePool.Open.Enter(AnswerKind.Template, template, () => _evaluator.InCopy(outer, () =>
			_evaluator.FindConstantError(condition) is { } found
				? (null, found)
				: _evaluator.EvaluateRequired(condition) switch
				{
					BoolConstant { Value: var value } => (value, null),
					null when !isOpen && !outer.IsOpenInstance => (null, new(DiagnosticSeverity.Error,
						condition.Syntax.SourceLocation, "The condition must be a constant")),
					_ => ((bool?)null, (Diagnostic?)null)
				}), out var isFinal);
		
		if (!isFinal)
			return RejectSelfReading<bool?>(template, null);
		
		if (error is not null)
			Diagnostics.Add(error);
		else if (holds is null && !isOpen && !outer.IsOpenInstance)
			_typePool.Open.Report(() => _signatures.Containment!.FirstFailure ??= condition.Syntax.SourceLocation);
		
		return holds;
	}
	
	private T CheckHeader<T>(TemplateNode template, Func<T> find, T rejected)
	{
		var found = _typePool.Open.Enter(AnswerKind.Template, template, find, out var isFinal);
		return isFinal ? found : RejectSelfReading(template, rejected);
	}
	
	private T RejectSelfReading<T>(TemplateNode template, T result)
	{
		Diagnostics.Error(template.Keyword.SourceLocation, DependsOnThemselves);
		return result;
	}
	
	private TemplateBinding BindCondition(IResolvedExpressionNode condition, TemplateBinding outer, bool holds)
	{
		var tests = FindHeldTests(condition, holds).ToList();
		return outer.With(condition, holds,
			holds ? [..GetTrueBindings(condition), ..tests.SelectMany(static test => GetDeclaredTypes(test))] : [],
			tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(static test => test.Kind == MetadataKind.ArgumentIsValue)
				.Select(static test => test.Loop!.ItemType),
			tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(static test => test.Kind == MetadataKind.FunctionHasResult)
				.Select(static test => test.Loop!.ResultType),
			tests.OfType<ResolvedMetadataExpressionNode>()
				.Where(NarrowsType)
				.Select(static test => (NarrowedOrigin(test), test.Tested!))
				.Concat(FindSameTypes(tests)),
			FindLengthFacts(condition, holds), FindConformances(tests),
			FindPairLoops(tests).Select(loop =>
				(loop, _typePool.FindPairedItem(loop, outer.Items, outer.Substitution)?.Item)));
	}
	
	private LocalVariableSymbol? GetTemplateIndex(MetadataLoop loop, TemplateNode template, ResolutionContext context)
	{
		if (template.Index is not { } index)
			return null;
		
		if (_templateIndexes.TryGetValue(loop, out var existing))
			return existing;
		
		_resolutionContexts.Push(context);
		try
		{
			return _templateIndexes[loop] = ResolveLoopIndex(index, loop);
		}
		finally
		{
			_resolutionContexts.Pop();
		}
	}
	
	private List<MetadataItem> FindTemplateItems(TemplateNode template, MetadataLoop loop, TemplateBinding outer)
	{
		var items = _typePool.Open.Enter(AnswerKind.Template, template, () => FindTemplateItems(loop, outer),
			out var isFinal);
		
		return isFinal ? items : RejectSelfReading<List<MetadataItem>>(template, []);
	}
	
	private List<MetadataItem> FindTemplateItems(MetadataLoop loop, TemplateBinding outer) =>
		_typePool.FindItems(loop, _typePool.Substitute(loop.Described, outer.Substitution), outer.Items);
	
	private static string DescribeGenerated(TemplateNode template) =>
		template.IsRequirement ? "requirements" : "declarations";
	
	private Symbol GetTemplateName(MetadataLoop loop, Token binding)
	{
		if (_templateNames.TryGetValue(loop, out var existing))
			return existing;
		
		Symbol symbol = loop.BindsType
			? loop.ItemType
			: new LocalVariableSymbol(binding, _typePool.CreateLoopVariableType(loop), false) { IsLoopBinding = true };
		
		return _templateNames[loop] = symbol;
	}
}