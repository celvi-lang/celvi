using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedIsExpressionNode node)
		{
			if (IsMetadataTest(node.Pattern))
				return LowerMetadataTest(node);
			
			var location = node.Syntax.SourceLocation;
			var pattern = node.Pattern;
			var scrutinee = pattern.TestedType is not null ? LowerDynAddress(node.Value) : LowerScrutinee(node.Value);
			if (IsSimpleTest(pattern) && pattern.Test is null)
				return pattern.TestedType is not null
					? TestDyn(scrutinee, pattern)
					: TestCase(scrutinee, pattern.Case!);
			
			var resultSymbol = CreateTempSymbol(NativeSymbols.Bool, "is_result");
			Declare(resultSymbol, ConstantValue.False, location, CurrentScopeId);
			
			var result = new VariableValue(new(resultSymbol, NativeSymbols.Bool), location);
			var bindBlock = CreateBlock("is_bind");
			var mergeBlock = CreateBlock("is_merge");
			LowerPatternTest(scrutinee, pattern, bindBlock, mergeBlock);
			currentBlock = bindBlock;
			BindPattern(scrutinee, pattern, node.OwnsValue, node.OwnsValue);
			if (node.OwnsValue)
				ReleaseScrutinee(scrutinee, pattern, false);
			
			Assign(result, ConstantValue.True, location);
			End(new BranchTerminator(mergeBlock, location));
			ContinueWith(mergeBlock);
			return result;
		}
		
		private static bool IsSimpleTest(ResolvedPattern pattern) =>
			(pattern.Case is not null || pattern.TestedType is not null) && !pattern.HasBindings &&
			!pattern.IsConditional;
	}
}