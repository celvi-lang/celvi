using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;

namespace Celvi.Core.Binding;

public sealed partial class Rules
{
	public void Visit(ResolvedFunctionCallExpressionNode node)
	{
		var args = node.Arguments;
		var signature = node.Function.Signature;
		var wasInWhenCall = isInWhenCall;
		isInWhenCall |= node.Function.Symbol.Syntax is FunctionNode { When: not null };
		for (var i = 0; i < args.Length; i++)
		{
			var arg = args[i];
			VisitNode(arg);
			if (i >= signature.ParameterTypes.Length)
				continue;
			
			if (i > 0 || node.Function.Symbol.Kind != FunctionKind.Method)
				CheckOwnArgument(node.Syntax, arg, signature, i, node.Function.Symbol.Parameters);
			
			if (signature.GetMode(i) == ParameterMode.Value)
				CheckConsumed(arg);
		}
		
		isInWhenCall = wasInWhenCall;
	}
	
	public void Visit(ResolvedConstructorCallExpressionNode node)
	{
		var args = node.Arguments;
		for (var i = 0; i < args.Length; i++)
		{
			var arg = args[i];
			VisitNode(arg);
			CheckOwnArgument(node.Syntax, arg, node.Function.Signature, i + 1, node.Function.Symbol.Parameters);
			
			if (node.Function.Signature.GetMode(i + 1) == ParameterMode.Value)
				CheckConsumed(arg);
		}
	}
	
	public void Visit(ResolvedIndirectCallExpressionNode node)
	{
		VisitNode(node.Target);
		for (var i = 0; i < node.Arguments.Length; i++)
		{
			VisitNode(node.Arguments[i]);
			if (i >= node.FunctionType.ParameterTypes.Length)
				continue;
			
			CheckOwnArgument(node.Syntax, node.Arguments[i], ParameterMode.Value, null,
				node.FunctionType.HasVariadicParameter && i == node.FunctionType.ParameterTypes.Length - 1);
			
			CheckConsumed(node.Arguments[i]);
		}
	}
	
	public void Visit(ResolvedErasedCallExpressionNode node) => VisitNode(node.Call);
	
	private void CheckOwnArgument(IExpressionNode call, IResolvedExpressionNode arg, FunctionSignature signature,
		int index, IReadOnlyList<ParameterSymbol> parameters) =>
		CheckOwnArgument(call, arg, signature.GetMode(index), index < parameters.Count ? parameters[index].Name : null,
			signature.HasVariadicParameter && index >= signature.FixedCount);
	
	private void CheckOwnArgument(IExpressionNode call, IResolvedExpressionNode arg, ParameterMode mode, string? name,
		bool isPacked)
	{
		if (mode != ParameterMode.Value && !isPacked && arg.Syntax is OwnExpressionNode own &&
		    IsWrittenArgument(call, own))
			Diagnostics.Error(own.Keyword.SourceLocation, name is null
				? "Only an argument to a by-value parameter can be marked 'own'"
				: $"'{name}' isn't a by-value parameter");
	}
	
	private static bool IsWrittenArgument(IExpressionNode call, IExpressionNode argument) => call switch
	{
		CallExpressionNode node => node.Arguments.Contains(argument),
		IndexerExpressionNode node => node.Arguments.Contains(argument),
		BinaryOpExpressionNode node => node.Left == argument || node.Right == argument,
		UnaryOpExpressionNode node => node.Operand == argument,
		_ => false
	};
	
	public void Visit(ResolvedPackExpressionNode node) => VisitConsumed(node.Values);
	
	public void Visit(ResolvedFunctionReferenceExpressionNode node) => _functionValues.Add(node.Function.Symbol);
}