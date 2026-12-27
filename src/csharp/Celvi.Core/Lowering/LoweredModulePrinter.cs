using System.Text;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Instantiation;
using Celvi.Core.Symbols;

namespace Celvi.Core.Lowering;

public static class LoweredModulePrinter
{
	public static string Print(LoweredModule module)
	{
		var sb = new StringBuilder();
		PrintHeader(sb, module.Symbol.Name);
		foreach (var file in module.Files)
		{
			sb.Append('[').Append(file.Symbol.Name).Append(']').AppendLine();
			
			foreach (var type in file.Types)
			{
				switch (type)
				{
					case RecordSymbol s:
						sb.Append(s.Name).Append(':').AppendLine();
						foreach (var member in s.Members)
						{
							const int memberIndent = 2;
							sb.Append(' ', memberIndent).Append(member.Name).AppendLine();
						}
						
						break;
					
					case EnumSymbol s:
						sb.Append(s.Name).Append(':').AppendLine();
						foreach (var enumCase in s.Cases)
						{
							const int caseIndent = 2;
							sb.Append(' ', caseIndent).Append(enumCase.Name).AppendLine();
						}
						
						break;
				}
			}
			
			foreach (var global in file.Globals)
				PrintGlobal(sb, global);
			
			foreach (var function in file.Functions)
				PrintFunction(sb, function);
		}
		
		return sb.ToString();
	}
	
	public static string Print(InstantiatedModule module)
	{
		var sb = new StringBuilder();
		PrintHeader(sb, $"{module.Lowered.Symbol.Name}, instantiated");
		foreach (var global in module.Statics.Values)
			PrintGlobal(sb, global);
		
		foreach (var ((target, objectType), table) in module.DynTables)
			sb.Append("dyn[").Append(target.Name).Append("] for ").Append(objectType.Name).Append(": ")
				.AppendJoin(", ", table.Members.Select(DescribeName)).AppendLine();
		
		foreach (var function in module.Functions)
			PrintFunction(sb, function);
		
		return sb.ToString();
	}
	
	private static void PrintHeader(StringBuilder sb, string name)
	{
		const int headerSize = 30;
		var padding = Math.Max(headerSize - 2 - name.Length, 0);
		sb.Append('=', headerSize).AppendLine();
		sb.Append(' ', padding / 2).Append(name).Append(' ', (padding + 1) / 2).AppendLine();
		sb.Append('=', headerSize).AppendLine();
	}
	
	private static void PrintGlobal(StringBuilder sb, GlobalInfo global) =>
		sb.Append('@').Append(global.Symbol.Name).Append(": ").Append(global.Type.Name).AppendLine();
	
	private static void PrintFunction(StringBuilder sb, LoweredFunction function)
	{
		sb.Append(DescribeName(function.Info)).Append(':').AppendLine();
		foreach (var block in function.Blocks)
		{
			sb.Append("  ").Append(block.Label).Append(':').AppendLine();
			foreach (var instruction in block.Instructions)
				sb.Append("    ").AppendLine(Describe(instruction));
			
			sb.Append("    ").AppendLine(Describe(block.Terminator));
		}
	}
	
	private static string Describe(IInstruction instruction) => instruction switch
	{
		LocalVarInstruction i => $"{i.Symbol.Type.Name} ${i.Symbol.Name} ~{i.ScopeId} = {Describe(i.Initializer)}",
		RegisterInstruction i => $"{Describe(i.Register)} = {Describe(i.Register.Definition)}",
		AssignInstruction i => $"{Describe(i.Target)} = {Describe(i.Value)}",
		ConstructInstruction i => $"construct {Describe(i.Call)}",
		ExpressionInstruction i => Describe(i.Value),
		DropInstruction i => $"drop {Describe(i.Value)}{DescribeSuffix(" if ", i.Guard)}",
		DropElementsInstruction i => $"drop {Describe(i.Array)}[{i.Start}..{i.Start + i.Count}]" +
		                             DescribeSuffix(" where ", i.Flags) + DescribeSuffix(" if ", i.Guard),
		BeginScopeInstruction i => $"~begin:{i.ScopeId}",
		EndScopeInstruction i => $"~end:{i.ScopeId}",
		MetadataLoopInstruction i => $"~{i.Step}:{i.Loop.VariableName}",
		SkippedInstruction i => $"~skipped:{string.Join(", ", i.Variables.Select(static variable => variable.Name))}",
		_ => throw new InvalidOperationException()
	};
	
	private static string Describe(IBlockTerminator terminator) => terminator switch
	{
		UndefinedTerminator => "<ERR>",
		UnreachableTerminator t => t.Traps ? "trap" : "unreachable",
		ReturnTerminator t => $"ret{DescribeSuffix(" ", t.Value)}",
		BranchTerminator t => $"jmp {t.Target.Label}",
		ConditionalBranchTerminator t =>
			$"if {Describe(t.Condition)} then {t.TrueTarget.Label} else {t.FalseTarget.Label}",
		SwitchTerminator t => $"switch {Describe(t.Value)}" +
		                      string.Concat(t.Cases.Select(static c => $" {c.Value} => {c.Target.Label}")) +
		                      $" else {t.DefaultTarget.Label}",
		_ => throw new InvalidOperationException()
	};
	
	public static string Describe(Value value) => value switch
	{
		ConstantValue v => $"#[{v.Type.Name}]" + v.Value switch
		{
			null => "null",
			byte[] bytes => $"\"{EscapeBytes(bytes)}\"",
			var constant => constant.ToString()
		},
		ZeroValue v => $"zero[{v.Type.Name}]",
		DefaultValue v => $"default[{v.Type.Name}]",
		UndefValue v => $"undef[{v.Type.Name}]",
		NewValue v => $"new[{v.Type.Name}]",
		NotRunValue => "not_run",
		SizeOfValue v => $"sizeOf({v.Target.Name})",
		AlignOfValue v => $"alignOf({v.Target.Name})",
		ValueParameterValue v => v.Parameter.Name,
		TypeConstantValue v => $"{v.Use.Owner.Name}.{v.Use.Constant.Name}",
		DefaultArgumentValue { Function: var function } v =>
			$"{DescribeName(function)}.{function.Symbol.Parameters[function.Signature.RequiredCount + v.Index].Name}",
		FoldedValue { Fault: { } fault } => $"panic \"{fault.Message}\"",
		FoldedValue v => ConstantText.Describe(v.Constant) ?? v.Type.Name,
		MetadataValue v => $"{v.Kind}{DescribeSuffix(" of ", v.Subject)}",
		FunctionReferenceValue v => DescribeName(v.Function),
		RegisterValue v => $"%{v.Number}",
		MoveValue v => $"move {Describe(v.Place)}",
		VariableValue v => $"${v.Variable.Symbol.Name}",
		GlobalValue v => $"@{v.Global.Symbol.Name}",
		ClosureFieldValue v => $"&env.{v.Index}",
		AccessValue v => $"{Describe(v.Target)}.{v.Member.Name}",
		IndexerValue v => $"{Describe(v.Target)}[{Describe(v.Index)}]",
		EnumPayloadValue v => $"{Describe(v.Target)}.{v.Case.Name}.{v.Case.Fields[v.Index].Name}",
		EnumTagValue v => $"tag({Describe(v.Target)})",
		UnaryOpValue { Op: UnaryOperation.Dereference } v => $"(*{Describe(v.Operand)})",
		UnaryOpValue v => DescribeOperator(v.Op) + Describe(v.Operand),
		BinOpValue v => Describe(v.Left) + DescribeOperator(v.Op) + Describe(v.Right),
		PointerOffsetValue v => Describe(v.Pointer) + DescribeOperator(v.Op) + Describe(v.Offset),
		PointerDifferenceValue v => $"{Describe(v.Left)} - {Describe(v.Right)}",
		ConversionValue v => $"{v.Type.Name}({Describe(v.Source)})",
		CallValue v => $"{DescribeName(v.Function)}({DescribeAll(v.Arguments)})",
		IndirectCallValue v => $"({Describe(v.Target)})({DescribeAll(v.Arguments)})",
		ClosureValue v => $"{DescribeName(v.Function)}[{DescribeAll(v.Captures)}]",
		EnumValue { Payload.IsEmpty: true } v => $"{v.Type.Name}.{v.Case.Name}",
		EnumValue v => $"{v.Type.Name}.{v.Case.Name}({DescribeAll(v.Payload)})",
		ArrayValue v => $"[{DescribeAll(v.Elements)}]",
		FStrValue { Text: { } text } v => $"{v.Type.Name}({Describe(text)}{DescribeSuffix(", ", v.Values)})",
		FStrValue v => $"{v.Type.Name}({string.Join(", ", v.Texts.Select(static text => $"\"{text}\""))}" +
		               $"{DescribeSuffix(", ", v.Values)})",
		FStrPartValue v => $"{Describe(v.Target)}.{v.Part.ToString().ToLowerInvariant()}({Describe(v.Index)})",
		AtomicValue v => $"atomic {v.Access} {v.Ordering}".ToLowerInvariant() + $"({DescribeAll(Operands.Of(v))})",
		_ => throw new InvalidOperationException()
	};
	
	private static string DescribeName(FunctionInfo function) => function.IsCopy
		? $"{function.Symbol.Name}[{string.Join(", ", function.TypeArguments.Select(static type => type.Name))}]"
		: function.Symbol.Name;
	
	private static string DescribeAll(IEnumerable<Value> values) => string.Join(", ", values.Select(Describe));
	
	private static string DescribeSuffix(string prefix, Value? value) => value is null ? "" : prefix + Describe(value);
	
	private static string EscapeBytes(byte[] bytes)
	{
		var sb = new StringBuilder();
		foreach (var b in bytes.AsSpan(0, bytes.Length > 0 && bytes[^1] == 0 ? bytes.Length - 1 : bytes.Length))
		{
			sb.Append(b switch
			{
				(byte)'"' => "\\\"",
				(byte)'\\' => "\\\\",
				(byte)'\n' => "\\n",
				(byte)'\t' => "\\t",
				< 0x20 or >= 0x7F => $"\\x{b:X2}",
				_ => ((char)b).ToString()
			});
		}
		
		return sb.ToString();
	}
	
	private static string DescribeOperator(UnaryOperation operation) => operation switch
	{
		UnaryOperation.Identity => "+",
		UnaryOperation.Negation => "-",
		UnaryOperation.BitwiseNot => "~",
		UnaryOperation.LogicalNot => "!",
		UnaryOperation.AddressOf => "@",
		_ => throw new InvalidOperationException()
	};
	
	private static string DescribeOperator(BinaryOperation operation) => operation switch
	{
		BinaryOperation.Addition => " + ",
		BinaryOperation.Subtraction => " - ",
		BinaryOperation.Multiplication => " * ",
		BinaryOperation.Division => " / ",
		BinaryOperation.WrappingAddition => " +% ",
		BinaryOperation.WrappingSubtraction => " -% ",
		BinaryOperation.WrappingMultiplication => " *% ",
		BinaryOperation.Modulo => " % ",
		BinaryOperation.BitwiseAnd => " & ",
		BinaryOperation.BitwiseOr => " | ",
		BinaryOperation.BitwiseXor => " ^ ",
		BinaryOperation.ShiftLeft => " << ",
		BinaryOperation.ShiftRight => " >> ",
		BinaryOperation.RotateLeft => " <<< ",
		BinaryOperation.RotateRight => " >>> ",
		BinaryOperation.LogicalAnd => " && ",
		BinaryOperation.LogicalOr => " || ",
		BinaryOperation.Greater => " > ",
		BinaryOperation.GreaterEqual => " >= ",
		BinaryOperation.Less => " < ",
		BinaryOperation.LessEqual => " <= ",
		BinaryOperation.Equal => " == ",
		BinaryOperation.NotEqual => " != ",
		_ => $" {operation} "
	};
}