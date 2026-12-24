using Celvi.Core.Binding;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public void Visit(ResolvedDropStatementNode node)
		{
			BeginScope(node.Syntax.SourceLocation, ScopeKind.Statement);
			var target = VisitPlace(node.Target);
			if (currentBlock is not null)
				Drop(target, node.Syntax.SourceLocation);
			
			EndCurrentScope();
		}
		
		private static void AddDestructorFieldDrops(LoweredFunction function, TypePool typePool)
		{
			if (function.Info.Symbol is not { Kind: FunctionKind.Destructor, Parameters: [var self] } ||
			    function.Info.Signature.GetDeclaredType(0) is not RecordSymbol record)
				return;
			
			var fields = typePool.GetStoredFields(record).Reverse().ToList();
			var selfValue =
				new VariableValue(new(self, function.Info.Signature.ParameterTypes[0]), SourceLocation.None);
			
			var target = new UnaryOpValue(record, selfValue, UnaryOperation.Dereference, SourceLocation.None);
			foreach (var block in function.Blocks.Where(static block =>
				         block.Terminator is UndefinedTerminator or ReturnTerminator))
			{
				block.Instructions.AddRange(fields.Select(field => new DropInstruction(
					new AccessValue(typePool.GetTypeOfMember(field), target, field, SourceLocation.None),
					SourceLocation.None)));
			}
		}
		
		private void TrackDrop(LocalVariableSymbol symbol, int scopeId)
		{
			if (_typePool.NeedsDrop(symbol.Type) && _scopeExits.TryGetValue(scopeId, out var exits))
				exits.Add(new(new VariableInfo(symbol, symbol.Type), null));
		}
		
		private void Drop(Value place, SourceLocation location, bool isReassignment = false, bool leavesEmpty = false)
		{
			GetOrMakeBlock();
			Append(new DropInstruction(Flatten(place), location, isReassignment: isReassignment)
			{
				LeavesEmpty = leavesEmpty
			});
		}
	}
}