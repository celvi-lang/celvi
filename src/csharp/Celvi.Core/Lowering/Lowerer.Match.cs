using System.Collections.Immutable;
using System.Numerics;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public void Visit(ResolvedMatchStatementNode node)
		{
			BeginScope(node.Syntax.SourceLocation, ScopeKind.Statement);
			LowerMatch(node.Value,
				[
					..node.Arms.Select(static arm =>
						new LoweredArm(arm.Patterns, arm.Guard, arm.Body.Syntax.SourceLocation))
				],
				node.Syntax.SourceLocation, node.OwnsValue, ScopeKind.Block, index => VisitNode(node.Arms[index].Body));
			
			EndCurrentScope();
		}
		
		public Value Visit(ResolvedMatchExpressionNode node)
		{
			var location = node.Syntax.SourceLocation;
			VariableValue? result = null;
			if (node.Type is not NeverType)
			{
				var symbol = CreateTempSymbol(node.Type, "match_result");
				Declare(symbol, new UndefValue(node.Type), location, CurrentScopeId);
				result = new VariableValue(new(symbol, node.Type), location);
			}
			
			BeginScope(location, ScopeKind.Statement);
			LowerMatch(node.Value,
				[
					..node.Arms.Select(static arm =>
						new LoweredArm(arm.Patterns, arm.Guard, arm.Value.Syntax.SourceLocation))
				],
				location, node.OwnsValue, ScopeKind.Arm, index =>
				{
					var arm = node.Arms[index].Value;
					var value = Consume(VisitNode(arm));
					if (result is not null && currentBlock is not null)
						Assign(result, value, arm.Syntax.SourceLocation);
				});
			
			EndCurrentScope();
			return result ?? (Value)new UndefValue(node.Type);
		}
		
		private readonly record struct LoweredArm
		(
			ImmutableArray<ResolvedPattern> Patterns,
			IResolvedExpressionNode? Guard,
			SourceLocation Location
		);
		
		private void LowerMatch(IResolvedExpressionNode value, IReadOnlyList<LoweredArm> arms, SourceLocation location,
			bool ownsValue, ScopeKind armKind, Action<int> lowerArm)
		{
			var scrutinee = value.Type is DynType ? LowerDynAddress(value) : LowerScrutinee(value);
			var mergeBlock = CreateBlock("match_end");
			var fallthrough = !arms.Any(static arm => arm.Patterns.IsEmpty) && _coverage.Covers(value.Type,
				arms.Where(static arm => arm.Guard is null).SelectMany(static arm => arm.Patterns))
				? CreateBlock("match_unreachable")
				: mergeBlock;
			
			var armBlocks = arms.Select(_ => CreateBlock("match_arm")).ToList();
			var nextBlocks = new BasicBlock?[arms.Count];
			GetOrMakeBlock();
			if (arms.Count == 0)
				End(new BranchTerminator(fallthrough, location));
			else if (!LowerSwitch(scrutinee, arms, armBlocks, fallthrough, location))
			{
				for (var i = 0; i < arms.Count; i++)
				{
					var nextBlock = i == arms.Count - 1 ? fallthrough : CreateBlock("match_next");
					nextBlocks[i] = nextBlock;
					if (arms[i].Patterns.IsEmpty)
					{
						End(new BranchTerminator(armBlocks[i], location));
						break;
					}
					
					LowerPatternTests(scrutinee, arms[i].Patterns, armBlocks[i], nextBlock);
					currentBlock = nextBlock;
				}
			}
			
			for (var i = 0; i < arms.Count; i++)
			{
				var (patterns, guard, armLocation) = arms[i];
				if (!armBlocks[i].HasPredecessor())
				{
					_function.Blocks.Remove(armBlocks[i]);
					continue;
				}
				
				currentBlock = armBlocks[i];
				var scope = BeginScope(armLocation, armKind);
				if (patterns is [var single])
					BindPattern(scrutinee, single, ownsValue, ownsValue && guard is null);
				
				if (guard is not null)
				{
					var bodyBlock = CreateBlock("match_guarded");
					var failedBlock = CreateBlock("match_guard_failed");
					LowerBranch(guard, bodyBlock, failedBlock);
					if (failedBlock.HasPredecessor())
						ExitScope(failedBlock, scope, nextBlocks[i] ?? fallthrough);
					else
						_function.Blocks.Remove(failedBlock);
					
					currentBlock = bodyBlock;
				}
				
				if (ownsValue)
					ReleaseScrutinee(scrutinee, patterns is [var owned] ? owned : null, guard is not null);
				
				lowerArm(i);
				EndCurrentScope();
				currentBlock?.FillTerminator(new BranchTerminator(mergeBlock, location));
			}
			
			if (fallthrough != mergeBlock)
			{
				if (fallthrough.HasPredecessor())
					fallthrough.SetTerminator(new UnreachableTerminator(location));
				else
					_function.Blocks.Remove(fallthrough);
			}
			
			currentBlock = null;
			ContinueWith(mergeBlock);
		}
		
		private bool LowerSwitch(Value scrutinee, IReadOnlyList<LoweredArm> arms, List<BasicBlock> armBlocks,
			BasicBlock fallthrough, SourceLocation location)
		{
			const int largestRange = 256;
			Value selector;
			if (scrutinee.Type is EnumSymbol enumType)
				selector = new EnumTagValue(_typePool.GetTagType(enumType), scrutinee, location);
			else if (scrutinee.Type == NativeSymbols.Bool || scrutinee.Type is IntegerStorageType)
				selector = scrutinee;
			else
				return false;
			
			var cases = new List<(BigInteger Value, BasicBlock Target)>();
			var seen = new HashSet<BigInteger>();
			var defaultTarget = fallthrough;
			for (var i = 0; i < arms.Count; i++)
			{
				var arm = arms[i];
				if (arm.Guard is not null)
					return false;
				
				if (arm.Patterns.IsEmpty)
				{
					defaultTarget = armBlocks[i];
					break;
				}
				
				foreach (var pattern in arm.Patterns)
				{
					IEnumerable<BigInteger> values;
					if (scrutinee.Type is EnumSymbol switched)
					{
						if (pattern is not { Case: { } enumCase, IsConditional: false })
							return false;
						
						values = [_typePool.GetCaseValue(switched, enumCase)];
					}
					else if (pattern is { Spans: [var (low, high)], Test: not null } && high - low < largestRange)
					{
						values = Enumerable.Range(0, (int)(high - low + 1)).Select(offset => low + offset);
					}
					else
					{
						return false;
					}
					
					foreach (var value in values)
					{
						if (seen.Add(value))
							cases.Add((value, armBlocks[i]));
					}
				}
			}
			
			if (cases.Count == 0)
				return false;
			
			End(new SwitchTerminator(Operand(selector), defaultTarget, [..cases], location));
			return true;
		}
	}
}