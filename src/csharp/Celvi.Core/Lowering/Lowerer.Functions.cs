using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer : ValueRebuilder, IResolvedStatementNodeVisitor,
		IResolvedExpressionNodeVisitor<Value>
	{
		private readonly LoweredFunction _function;
		private readonly ErrorContainment _containment;
		private readonly ConstantEvaluator _evaluator;
		private readonly TypePool _typePool;
		private readonly PatternCoverage _coverage;
		private readonly Func<GlobalSymbol, GlobalInfo>? _getGlobalInfo;
		private readonly Stack<LoopContext> _loopStack = [];
		private readonly Dictionary<LabelSymbol, LoopContext> _loopsByLabel = [];
		private readonly Stack<ActiveScope> _activeScopes = [];
		private readonly HashSet<int> _prunableScopes = [];
		private readonly HashSet<int> _holdingScopes = [];
		private readonly Dictionary<int, List<ScopeExit>> _scopeExits = [];
		private readonly HashSet<LocalVariableSymbol> _temporaries = [];
		private readonly HashSet<ResolvedPattern> _heldSlots = new(ReferenceEqualityComparer.Instance);
		private BasicBlock? currentBlock;
		private ulong nextLoopId;
		private ulong nextTempId;
		private int nextScopeId;
		private int CurrentScopeId => _activeScopes.TryPeek(out var scope) ? scope.Id : 0;
		
		private bool KeepsNames => _getGlobalInfo is null;
		
		private FunctionLowerer(LoweredFunction function, ConstantEvaluator evaluator, TypePool typePool,
			Func<GlobalSymbol, GlobalInfo>? getGlobalInfo, ErrorContainment containment)
		{
			_function = function;
			_containment = containment;
			_evaluator = evaluator;
			_typePool = typePool;
			_coverage = new PatternCoverage(typePool, evaluator);
			_getGlobalInfo = getGlobalInfo;
			currentBlock = CreateBlock("entry");
		}
		
		public static LoweredFunction Lower(ResolvedFunctionNode node, ConstantEvaluator evaluator, TypePool typePool,
			Func<GlobalSymbol, GlobalInfo>? getGlobalInfo, ErrorContainment containment, bool isCheckOnly)
		{
			var function = new LoweredFunction(node.FunctionInfo) { IsCheckOnly = isCheckOnly };
			var lower = new FunctionLowerer(function, evaluator, typePool, getGlobalInfo, containment);
			
			if (node.Body is IResolvedStatementNode statement)
			{
				function.ExitLocation = GetClosingBrace(statement);
				lower.LowerBody(node, statement);
				lower.PruneEmptyScopes();
				if (function.ExitLocation == SourceLocation.None)
					function.ExitLocation = statement.Syntax.SourceLocation.End;
			}
			
			AddDestructorFieldDrops(function, typePool);
			LoweredChecker.Check(function, typePool);
			return function;
		}
		
		private static SourceLocation GetClosingBrace(IResolvedStatementNode body) =>
			body.Syntax is BlockStatementNode { SourceLocation: var location } && location.Range.Length > 0
				? location with { Range = new TextRange(location.Range.End - 1, location.Range.End) }
				: SourceLocation.None;
		
		private void LowerBody(ResolvedFunctionNode node, IResolvedStatementNode body)
		{
			var captures = node.FunctionInfo.Symbol.Captures;
			var location = node.Syntax.SourceLocation;
			var fields = captures.Select(static capture => ((PointerType)capture.Type).BaseType).ToArray();
			
			for (var i = 0; i < captures.Length; i++)
				Declare(captures[i], new ClosureFieldValue(i, fields, captures[i].Type), location);
			
			if (TemplateScope.FindCopy(node.FunctionInfo.Symbol) is { } copy)
				DeclareCopyBindings(copy, location);
			
			var signature = node.FunctionInfo.Signature;
			var parameters = node.FunctionInfo.Symbol.Parameters
				.Select((p, i) => new VariableInfo(p, signature.ParameterTypes[i]))
				.Where((p, i) => signature.GetMode(i) == ParameterMode.Value && _typePool.NeedsDrop(p.Type))
				.ToArray();
			
			if (parameters.Length == 0)
			{
				VisitBody(body);
				return;
			}
			
			var scope = BeginScope(node.Syntax.SourceLocation);
			_scopeExits[scope.Id].AddRange(parameters.Select(static parameter => new ScopeExit(parameter, null)));
			VisitNode(body);
			EndCurrentScope();
		}
		
		private void DeclareCopyBindings(TemplateBinding copy, SourceLocation location)
		{
			foreach (var (index, loop) in copy.Indexes)
				Declare(index, new MetadataValue(MetadataKind.ItemIndex, index.Type, location) { Loop = loop },
					location);
			
			foreach (var (condition, _) in copy.Conditions.Where(static condition => condition.Holds))
			{
				foreach (var test in FindBoundTests(condition))
					PrepareMetadataTest(test).Bind?.Invoke();
			}
		}
		
		private static IEnumerable<ResolvedIsExpressionNode> FindBoundTests(IResolvedExpressionNode condition) =>
			condition is ResolvedIsExpressionNode { Pattern.TypeBinding: not null } test
				? [test]
				: ConstantEvaluator.GetOperands(condition).SelectMany(FindBoundTests);
		
		private ulong NextLoopId() => nextLoopId++;
		private ulong NextTempId() => nextTempId++;
		
		private StatementStart? currentStatement;
		
		private BasicBlock GetOrMakeBlock() => currentBlock ??= CreateBlock("block");
		
		private BasicBlock CreateBlock(string hint)
		{
			var block = new BasicBlock($"{hint}_{_function.Blocks.Count}", _function.Blocks);
			_function.Blocks.Add(block);
			return block;
		}
		
		/// <summary>
		/// Continues the current function with the given block if it has any predecessors; otherwise, removes it.
		/// </summary>
		/// <param name="block"></param>
		private void ContinueWith(BasicBlock block)
		{
			if (block.HasPredecessor())
			{
				currentBlock = block;
				return;
			}
			
			_function.Blocks.Remove(block);
			currentBlock = null;
		}
		
		private void VisitBody(IResolvedStatementNode body)
		{
			if (body is ResolvedBlockStatementNode)
			{
				VisitNode(body);
				return;
			}
			
			BeginScope(body.Syntax.SourceLocation, ScopeKind.Body);
			VisitNode(body);
			EndCurrentScope();
		}
		
		private void VisitNode(IResolvedStatementNode node)
		{
			if (_containment.IsBroken(node.Syntax))
				Skip(node.Syntax.SourceLocation);
			else
				((IResolvedStatementNodeVisitor)this).Visit(node);
		}
		
		private void Skip(SourceLocation code)
		{
			var variables = FindActiveVariables();
			var used = WrittenNames.Find(code).Distinct()
				.Select(name => variables.Find(variable => variable.Name == name))
				.OfType<VariableSymbol>();
			
			Append(new SkippedInstruction(used, code));
		}
		
		private List<VariableSymbol> FindActiveVariables()
		{
			var locals = _function.Blocks.SelectMany(static block => block.Instructions)
				.OfType<LocalVarInstruction>()
				.ToLookup(static local => local.ScopeId, static local => local.Symbol);
			
			var variables = new List<VariableSymbol>();
			foreach (var scope in _activeScopes)
				variables.AddRange(locals[scope.Id].Reverse());
			
			variables.AddRange(locals[0]);
			variables.AddRange(_function.Info.Symbol.Parameters);
			return variables;
		}
		
		private Value VisitNode(IResolvedExpressionNode node) =>
			LowerConstant(Fold(node), node.Syntax.SourceLocation) ?? VisitPlace(node);
		
		private Constant? Fold(IResolvedExpressionNode node) =>
			KeepsNames && !IsLiteral(node) ? null : _evaluator.EvaluateWithoutDrops(node);
		
		private static bool IsLiteral(IResolvedExpressionNode node) => node is ResolvedLiteralExpressionNode ||
		                                                               node is ResolvedUnaryOpExpressionNode
			                                                               or ResolvedConversionExpressionNode &&
		                                                               ConstantEvaluator.GetOperands(node)
			                                                               .All(IsLiteral);
		
		private Value VisitPlace(IResolvedExpressionNode node) =>
			((IResolvedExpressionNodeVisitor<Value>)this).Visit(node);
		
		public void Visit(ResolvedExpressionStatementNode node)
		{
			if (node.Expression is ResolvedErasedCallExpressionNode erased)
			{
				LowerErasedCall(erased);
				return;
			}
			
			BeginScope(node.Syntax.SourceLocation, ScopeKind.Statement);
			var expression = node.Expression switch
			{
				ResolvedAssignmentExpressionNode assignment => LowerAssignment(assignment),
				ResolvedAtomicExpressionNode atomic => LowerAtomic(atomic, true),
				_ => VisitNode(node.Expression)
			};
			
			if (currentBlock is not null && !IsPlaceValue(expression) && expression is not UndefValue)
			{
				if (expression is CallValue or IndirectCallValue && _typePool.NeedsDrop(expression.Type))
					StoreTemporary(expression, "discard");
				else
					Evaluate(expression);
			}
			
			EndCurrentScope();
		}
		
		public Value Visit(ResolvedReturnExpressionNode node)
		{
			if (node is { IsInline: true, Value: { } returned })
				_function.InlineReturns.Add(returned.Syntax.SourceLocation);
			
			if (node is { HasUnknownTarget: true, Value: { } discarded and not ResolvedInvalidExpressionNode })
			{
				var value = VisitNode(discarded);
				if (currentBlock is not null)
				{
					if (_typePool.NeedsDrop(value.Type))
						StoreTemporary(value, "discard");
					else
						Evaluate(value);
				}
			}
			
			LowerReturn(node.HasUnknownTarget ? null : node.Value, node.Syntax.SourceLocation);
			return new UndefValue(node.Type);
		}
		
		private void LowerReturn(IResolvedExpressionNode? expression, SourceLocation location)
		{
			GetOrMakeBlock();
			var value = expression is null ? null : Consume(VisitNode(expression));
			if (currentBlock is null)
				return;
			
			if (expression is not null && value is not null)
			{
				var returnSymbol = CreateTempSymbol(value.Type, "return");
				Declare(returnSymbol, value, location);
				value = Consume(new VariableValue(new(returnSymbol, value.Type), expression.Syntax.SourceLocation));
			}
			
			EmitScopeEndsToDepth(0);
			End(ReturnTerminator.FromValue(value,
				_function.ExitLocation == SourceLocation.None ? location : _function.ExitLocation));
		}
		
		public void Visit(ResolvedInvalidStatementNode node) =>
			throw new InvalidOperationException();
		
		public Value Visit(ResolvedInvalidExpressionNode node) => LowerUndecided(node);
		
		private UndefValue LowerUndecided(IResolvedExpressionNode node) =>
			KeepsNames ? new UndefValue(node.Type) : throw new InvalidOperationException();
	}
}