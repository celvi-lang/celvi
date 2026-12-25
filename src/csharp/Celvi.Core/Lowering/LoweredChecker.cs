using System.Diagnostics;
using Celvi.Core.Analysis;
using Celvi.Core.Binding;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public static class LoweredChecker
{
	[Conditional("DEBUG")]
	public static void Check(LoweredFunction function, TypePool typePool)
	{
		if (function.Blocks.Count == 0)
			return;
		
		var order = CfgUtils.GetReversePostorder(function);
		var defined = new Dictionary<BasicBlock, HashSet<RegisterValue>> { [order[0]] = [] };
		var changed = true;
		while (changed)
		{
			changed = false;
			foreach (var block in order)
			{
				var leaving = defined[block].Concat(GetDefinitions(block)).ToHashSet();
				foreach (var successor in CfgUtils.GetSuccessors(block))
				{
					if (!defined.TryGetValue(successor, out var entering))
						(defined[successor], changed) = (leaving.ToHashSet(), true);
					else if (!entering.IsSubsetOf(leaving))
					{
						entering.IntersectWith(leaving);
						changed = true;
					}
				}
			}
		}
		
		var all = new HashSet<RegisterValue>();
		foreach (var block in order)
		{
			var available = defined[block].ToHashSet();
			foreach (var instruction in block.Instructions)
			{
				CheckOperands(function, block, Operands.Of(instruction), available, instruction);
				if (instruction is DropInstruction { Guard: { } guard } && !Operands.IsOperand(guard) &&
				    !Operands.IsFlatPlace(guard))
					Fail(function, block, guard, "holds an operation in the condition of a drop");
				
				if (instruction is not RegisterInstruction { Register: var register })
					continue;
				
				available.Add(register);
				if (!all.Add(register))
					Fail(function, block, register, "is set twice");
				
				if (typePool.NeedsDrop(register.Type) && !Operands.IsFlatPlace(register.Definition))
					Fail(function, block, register.Definition, "leaves a register owning a value that needs dropping");
			}
			
			CheckOperands(function, block, Operands.Of(block.Terminator), available, block.Terminator);
		}
	}
	
	[Conditional("DEBUG")]
	public static void CheckCopy(LoweredFunction copy, TypePool typePool)
	{
		Check(copy, typePool);
		foreach (var block in copy.Blocks)
		{
			foreach (var value in Operands.In(block))
			{
				if (value is MetadataValue or NewValue or ValueParameterValue or TypeConstantValue
					    or DefaultArgumentValue ||
				    value.Type is GeneratedFieldsType || TypePool.ContainsTypeParameters(value.Type))
					Fail(copy, block, value, $"still depends on the type arguments of '{copy.Info.Symbol.Name}'");
				
				if (value is CallValue { Function: { DynReceiver: null } called } &&
				    typePool.FindWitness(called) is not null)
					Fail(copy, block, value, "calls a trait's function instead of the implementation");
			}
		}
	}
	
	private static IEnumerable<RegisterValue> GetDefinitions(BasicBlock block) => block.Instructions
		.OfType<RegisterInstruction>()
		.Select(static instruction => instruction.Register);
	
	private static void CheckOperands(LoweredFunction function, BasicBlock block, IEnumerable<Value> operations,
		HashSet<RegisterValue> available, object user)
	{
		foreach (var operation in operations)
		{
			if (user is IBlockTerminator and not ReturnTerminator
				    ? !Operands.IsOperand(operation)
				    : !Operands.IsFlat(operation))
				Fail(function, block, operation, $"holds an operation in an operand of {user.GetType().Name}");
			
			if (operation is CallValue { Function.Symbol.Kind: FunctionKind.Constructor } &&
			    user is not ConstructInstruction)
				Fail(function, block, operation, "constructs without a target");
			
			foreach (var register in Operands.FindRegisters([operation]))
			{
				if (!available.Contains(register))
					Fail(function, block, register, $"is used by {user.GetType().Name} before it is set");
			}
		}
	}
	
	private static void Fail(LoweredFunction function, BasicBlock block, Value value, string problem) =>
		throw new InvalidOperationException(
			$"{function.Info.Symbol.Name}, {block.Label}: '{LoweredModulePrinter.Describe(value)}' {problem}");
}