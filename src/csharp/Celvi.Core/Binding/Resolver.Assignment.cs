using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Collections;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	private IResolvedExpressionNode ResolveCompoundAssignment(BinaryOpExpressionNode node, IResolvedExpressionNode left,
		bool isOwnStore)
	{
		if (ResolveDeclaredCompound(node, left) is { } declared)
			return node.Left is OwnExpressionNode own
				? Error(node, "Cannot use 'own' on compound assignments", own.Keyword.SourceLocation)
				: declared;
		
		return ResolveCompoundOperation(node, left) is var (right, operation)
			? new ResolvedAssignmentExpressionNode(left.Type, left, node.Op, right, operation, node, isOwnStore)
			: new ResolvedInvalidExpressionNode(node, CurrentTargetType);
	}
	
	private (IResolvedExpressionNode Right, OperationImpl Operation)? ResolveCompoundOperation(
		BinaryOpExpressionNode node, IResolvedExpressionNode left)
	{
		var candidates = _operatorRegistry.GetBinaryCandidates(node.Op.Type)
			.Where(candidate => candidate.ReturnType == left.Type && candidate.ParameterTypes[0] == left.Type)
			.ToList();
		
		var rightTypes = candidates.Select(static candidate => candidate.ParameterTypes[1]).ToOrderedSet();
		var right = VisitNode(node.Right, rightTypes.Count == 1 ? rightTypes[0] : null);
		
		if (AnyInvalid(left, right))
			return null;
		
		var args = new[] { left, right };
		var resolutionSet = ResolveCallable(candidates, args);
		if (resolutionSet.Count != 1)
		{
			Diagnostics.Add(DiagnosticReporter.ReportBinaryOpMismatch(_operatorRegistry, left, node.Op, right,
				node.SourceLocation));
			
			return null;
		}
		
		var resolution = resolutionSet[0];
		var resolvedRight = ApplyArgumentResolution(args, resolution)[1];
		if (FindShiftRangeError(node.Op.Type, left.Type, resolvedRight) is { } rangeError)
		{
			Diagnostics.Add(rangeError);
			return null;
		}
		
		return (resolvedRight, (OperationImpl)resolution.Callable);
	}
	
	private ResolvedInvalidExpressionNode RejectAssignment(BinaryOpExpressionNode node, SourceLocation location,
		string message) => RejectAssignment(node, new(DiagnosticSeverity.Error, location, message));
	
	private ResolvedInvalidExpressionNode RejectAssignment(BinaryOpExpressionNode node, Diagnostic diagnostic)
	{
		VisitNode(node.Right, null);
		return Error(node, diagnostic);
	}
	
	private IResolvedExpressionNode? ResolveDeclaredCompound(BinaryOpExpressionNode node, IResolvedExpressionNode left)
	{
		var name = node.Op.Text;
		var declared = GetOperators(left.Type, node.Op.Type).Where(static method => method.HasReceiver).ToList();
		if (declared.Count == 0)
			return null;
		
		ICallable[] candidates =
		[
			..declared
				.Where(method => CanAccess(left.Type, method.Function))
				.Select(method => new FunctionCallable(GetFunctionInfo(method, left.Type), true))
		];
		
		if (candidates.Length == 0)
			return RejectAssignment(node, ReportHiddenMember(node.Op.SourceLocation, name, declared));
		
		var right = VisitArgument(node.Right, ParameterTypesAt(candidates, 0));
		if (IsInvalid(right))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		candidates =
		[
			..candidates
				.Select(candidate => Specialize(candidate, name, [right], null, node.Op.SourceLocation, []))
				.OfType<ICallable>()
		];
		
		var resolutionSet = ResolveCallable(candidates, [right]);
		if (resolutionSet.IsAmbiguous)
			return Error(node, DescribeAmbiguousOperation(node.Op, left, right));
		
		if (!resolutionSet.HasResult)
			return Error(node, DiagnosticReporter.ReportBinaryOpMismatch(_operatorRegistry, left, node.Op, right,
				node.SourceLocation));
		
		var resolution = resolutionSet[0];
		var info = ((FunctionCallable)resolution.Callable).Info;
		TrackFunctionUse(info, node);
		var args = ApplyArgumentResolution([right], resolution);
		args.Insert(0, CreateReceiver(left, info));
		return new ResolvedFunctionCallExpressionNode(info, args, node);
	}
	
	private static bool IsAssignment(TokenType op) => op is TokenType.OpEqual or TokenType.OpPlusEqual
		or TokenType.OpMinusEqual or TokenType.OpStarEqual or TokenType.OpSlashEqual or TokenType.OpPercentEqual
		or TokenType.OpPlusPercentEqual or TokenType.OpMinusPercentEqual or TokenType.OpStarPercentEqual
		or TokenType.OpAmpersandEqual or TokenType.OpBarEqual or TokenType.OpHatEqual or TokenType.OpLessLessEqual
		or TokenType.OpGreaterGreaterEqual or TokenType.OpLessLessLessEqual or TokenType.OpGreaterGreaterGreaterEqual;
}