using System.Numerics;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Instantiation;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Interpretation;

internal sealed partial class Interpreter
(
	ConstantEvaluator evaluator,
	TypePool typePool,
	Func<EvaluationFault, FunctionInfo, SourceLocation, StaticFault> report,
	Interpreter? asker
)
{
	private const int StepLimit = 16_000_000;
	private const int DepthLimit = 200;
	
	private static readonly Constant _void = new ZeroConstant(NativeSymbols.Void);
	
	private readonly int _nesting = asker is null ? 0 : asker._nesting + (asker.depth > 0 ? 1 : 0);
	private Frame frame = null!;
	private int steps;
	private int depth;
	
	public Outcome EvaluateExpression(IResolvedExpressionNode node, CopyScope scope,
		IReadOnlyDictionary<LocalVariableSymbol, Constant> bindings, bool wraps) => evaluator.Isolate(() =>
	{
		var expression = new Frame(RunnableSteps.OfExpression(node, scope, evaluator, typePool), scope.Types)
		{
			IsExpression = true
		};
		
		foreach (var (symbol, value) in bindings)
			expression.Variables[symbol] = value is ReferenceConstant reference && symbol.Type is not PointerType
				? reference.Place
				: new(new(value), []);
		
		try
		{
			return new Outcome(Run(expression));
		}
		catch (NotConstantException exception)
		{
			return exception.Outcome;
		}
		catch (AbortedEvaluation aborted)
		{
			return new Outcome(InvalidConstant.Instance, Fault: aborted.Fault);
		}
	}, wraps);
	
	public Constant? EvaluateFunction(FunctionInfo function, SourceLocation location) => evaluator.Isolate(() =>
	{
		try
		{
			return CallOutermost(function, [], location);
		}
		catch (AbortedEvaluation)
		{
			return InvalidConstant.Instance;
		}
	});
	
	public void StepOver(BigInteger bytes) => Step((int)BigInteger.Min(bytes, StepLimit));
	
	private void Step(int count = 1)
	{
		if (depth == 0)
			return;
		
		steps += count;
		if (steps > StepLimit)
			throw new EvaluationFault(FaultKind.Steps, "", SourceLocation.None);
	}
	
	private Constant? CallOutermost(FunctionInfo function, Constant[] arguments, SourceLocation location)
	{
		steps = 0;
		try
		{
			return Call(function, arguments, location);
		}
		catch (EvaluationFault fault)
		{
			throw new AbortedEvaluation(report(fault, function, location));
		}
	}
	
	private Constant? Call(FunctionInfo function, Constant[] arguments, SourceLocation location)
	{
		if (typePool.GetConstantBody(function.Symbol) is not { } body)
			return null;
		
		if (!body.IsValid || typePool.GetConstantSteps(function) is not { } steps)
			throw new AbortedEvaluation();
		
		if (depth >= DepthLimit || _nesting >= DepthLimit)
			throw new EvaluationFault(FaultKind.Depth, "", location);
		
		var entered = new Frame(steps, TemplateScope.CreateMap(function));
		for (var i = 0; i < arguments.Length; i++)
			entered.Variables[function.Symbol.Parameters[i]] =
				TypePool.PassesByPointer(function, i) && arguments[i] is ReferenceConstant reference
					? reference.Place
					: new(new(arguments[i]), []);
		
		depth++;
		try
		{
			return Run(entered);
		}
		finally
		{
			depth--;
		}
	}
	
	private Constant Run(Frame entered)
	{
		var outer = frame;
		frame = entered;
		try
		{
			return Run(entered.Function.Blocks[0]);
		}
		catch (Exception exception) when (exception is EvaluationFault or AbortedEvaluation &&
		                                  entered.FindUnfinishedPanic() is { } panic)
		{
			throw new EvaluationFault(FaultKind.Panic, "", panic.SourceLocation) { Function = entered.Name };
		}
		finally
		{
			frame = outer;
		}
	}
	
	private Constant Run(BasicBlock block)
	{
		while (true)
		{
			foreach (var instruction in block.Instructions)
			{
				frame.Current = instruction;
				Run(instruction);
			}
			
			frame.Current = null;
			Step();
			switch (block.Terminator)
			{
				case ReturnTerminator { Value: var value }:
					return value is null ? _void : Evaluate(value);
				
				case BranchTerminator branch:
					block = branch.Target;
					break;
				
				case ConditionalBranchTerminator branch:
					block = Evaluate(branch.Condition) is BoolConstant { Value: var isTrue }
						? isTrue ? branch.TrueTarget : branch.FalseTarget
						: throw Fail(branch.Condition);
					
					break;
				
				case SwitchTerminator branch:
					block = SelectTarget(branch);
					break;
				
				case UnreachableTerminator { Traps: true } trap:
					throw Stop(FaultKind.Panic, "", trap.SourceLocation);
				
				default:
					throw new AbortedEvaluation();
			}
		}
	}
	
	private BasicBlock SelectTarget(SwitchTerminator branch)
	{
		var value = ConstantArithmetic.GetMatchValue(Evaluate(branch.Value)) ?? throw Fail(branch.Value);
		foreach (var (listed, target) in branch.Cases)
		{
			if (listed == value)
				return target;
		}
		
		return branch.DefaultTarget;
	}
	
	private void Run(IInstruction instruction)
	{
		switch (instruction)
		{
			case RegisterInstruction { Register: var register }:
				Step();
				frame.Registers[register.Number] = Evaluate(register.Definition);
				break;
			
			case LocalVarInstruction local:
				Step();
				frame.Variables[local.Symbol] =
					new(new(local.Initializer is UndefValue ? null : Evaluate(local.Initializer)), []);
				
				break;
			
			case AssignInstruction assignment:
				Step();
				var target = FindPlace(assignment.Target);
				if (!evaluator.Write(target, Evaluate(assignment.Value)))
					throw Stop(FaultKind.Unsupported, "", assignment.Target.SourceLocation);
				
				break;
			
			case ConstructInstruction construction:
				Step();
				Evaluate(construction.Call);
				break;
			
			case ExpressionInstruction expression:
				Step();
				Evaluate(expression.Value);
				break;
			
			case DropInstruction { Guard: var guard }:
				RunDrop(guard, instruction.SourceLocation);
				break;
			
			case DropElementsInstruction { Guard: var guard }:
				RunDrop(guard, instruction.SourceLocation);
				break;
		}
	}
	
	private void RunDrop(Value? guard, SourceLocation location)
	{
		if (guard is null || Evaluate(guard) is BoolConstant { Value: true })
			throw Stop(FaultKind.Unsupported, "", location);
	}
	
	private Exception Stop(FaultKind kind, string message, SourceLocation location) => frame.IsExpression
		? new NotConstantException(null, kind == FaultKind.Panic ? new StaticFault(message, location) : null)
		: new EvaluationFault(kind, message, location) { Function = frame.Name };
	
	private sealed class Frame(LoweredFunction function, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> types)
	{
		public LoweredFunction Function { get; } = function;
		public IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> Types { get; } = types;
		public Constant?[] Registers { get; } = new Constant?[function.RegisterCount];
		public Dictionary<VariableSymbol, Place> Variables { get; } = [];
		public bool IsExpression { get; init; }
		public IInstruction? Current { get; set; }
		public string Name => Function.Info.Symbol.Name;
		
		public CallValue? FindUnfinishedPanic()
		{
			if (IsExpression || Current is null ||
			    Current is ExpressionInstruction { Value: CallValue { Function: var called } } && IsPanic(called))
				return null;
			
			var (source, range) = Current.SourceLocation;
			return Function.Blocks.SelectMany(Operands.In)
				.OfType<CallValue>()
				.FirstOrDefault(call => IsPanic(call.Function) && call.SourceLocation.Source == source &&
				                        call.SourceLocation.Range.Contains(range));
		}
	}
	
	private sealed class NotConstantException(Diagnostic? error = null, StaticFault? fault = null) : Exception
	{
		public Outcome Outcome { get; } = new(null, error, fault);
	}
}