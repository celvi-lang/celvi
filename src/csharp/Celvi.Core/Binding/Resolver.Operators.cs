using System.Numerics;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Collections;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;
using Celvi.Diagnostics;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	// Used to fold unary operations on literals
	private sealed class UnaryOpJob(TokenType op)
	{
		public TokenType Op { get; } = op;
		public bool Consumed { get; set; }
	}
	
	private readonly Stack<UnaryOpJob> _unaryOpJobs = [];
	
	public IResolvedExpressionNode Visit(UnaryOpExpressionNode node)
	{
		var op = node.Op;
		var isLiteral = node.Operand is LiteralExpressionNode;
		if (isLiteral)
			_unaryOpJobs.Push(new(op.Type));
		
		var outerTarget = placeTarget;
		if (op.Type == TokenType.OpAt)
			placeTarget = node.Operand;
		
		var operand = VisitExpected(node.Operand, settledTypes?.GetValueOrDefault(node) ?? default);
		placeTarget = outerTarget;
		var consumed = isLiteral && _unaryOpJobs.Pop().Consumed;
		
		if (consumed)
			return operand is ResolvedLiteralExpressionNode literal
				? new ResolvedLiteralExpressionNode(literal.Type, literal.Value, node)
				: operand;
		
		if (IsInvalid(operand) && (op.Type != TokenType.OpAt || !IsUndecided(node.Operand, operand)))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (operand.Type is NeverType && op.Type != TokenType.OpAt)
			return operand;
		
		operand = AsPlace(operand);
		switch (op.Type)
		{
			// Special unary operators that aren't stored in the registry
			case TokenType.OpAt:
				return ResolveAddressOf(operand, node);
			
			case TokenType.OpStar:
				return ResolveDereference(op.Type, operand, node);
			
			default:
			{
				if (op.Type is TokenType.OpMinus or TokenType.OpTilde &&
				    operand.Type is UntypedIntegerType { IsUnsigned: true })
					operand = MaterializeAsDefault(operand);
				
				if (FoldLiteral(node, operand) is { } folded)
					return folded;
				
				if (ResolveDeclaredUnary(node, operand) is { } declared)
					return declared;
				
				if (op.Type == TokenType.OpMinus && operand.Type is IntegerType { IsSigned: false })
				{
					var negation = new Diagnostic(DiagnosticSeverity.Error, node.SourceLocation,
						$"Operator '-' cannot be applied to '{operand.Type.Name}'")
					{
						Hints = [$"'{operand.Type.Name}' can't represent negative values"]
					};
					
					return Error(node, negation);
				}
				
				var candidates = _operatorRegistry.GetUnaryCandidates(op.Type);
				var operandArray = new[] { operand };
				var resolutionSet = ResolveCallable(candidates, operandArray);
				
				if (resolutionSet.IsAmbiguous)
					return Error(node, $"Operation '{op.Text}' on '{operand.Type.Name}' is ambiguous");
				
				if (!resolutionSet.HasResult)
					return Error(node, $"Operator '{op.Text}' cannot be applied to '{operand.Type.Name}'");
				
				var resolution = resolutionSet[0];
				var resolvedOperand = ApplyArgumentResolution(operandArray, resolution);
				var operation = (OperationImpl)resolution.Callable;
				var result = new ResolvedUnaryOpExpressionNode(resolvedOperand[0], operation, node);
				
				return result;
			}
		}
	}
	
	public IResolvedExpressionNode Visit(BinaryOpExpressionNode node)
	{
		var op = node.Op;
		if (IsAssignment(op.Type))
		{
			if (TryVisitPropertyStore(node) is { } propertyStore)
				return propertyStore;
			
			var isOwnStore = node.Left is OwnExpressionNode;
			var outerTarget = storeTarget;
			storeTarget = node.Left is OwnExpressionNode target ? target.Value : node.Left;
			var left = VisitNode(storeTarget, null);
			storeTarget = outerTarget;
			if (FindStoredLocals(left) is [_, ..] stored)
				return RecordStore(node, stored);
			
			if (op.Type == TokenType.OpEqual && FindOpenAddress(left) is var (pointee, _))
				return RecordRepointing(node, pointee);
			
			if (left is ResolvedPropertyExpressionNode property)
				return ResolvePropertyAssignment(node, property, isOwnStore);
			
			if (left is ResolvedFunctionGroupExpressionNode)
			{
				VisitNode(node.Right, null);
				return Error(node, "Cannot reassign functions", node.Left);
			}
			
			left = MakeWritable(left);
			if (left.Type is DynType dyn)
			{
				VisitNode(node.Right, null);
				return Error(node, $"Cannot use '{dyn.Name}' by value", node.Left);
			}
			
			if (op.Type != TokenType.OpEqual)
				return ResolveCompoundAssignment(node, AsPlace(MaterializeAsDefault(left)), isOwnStore);
			
			var right = VisitNode(node.Right, left.Type);
			return new ResolvedAssignmentExpressionNode(left.Type, left, op, right, null, node, isOwnStore);
		}
		else
		{
			if (op.Type is TokenType.OpEqualEqual or TokenType.OpBangEqual &&
			    ResolveTestedType(node.Left) is { } first && ResolveTestedType(node.Right) is { } second)
				return CompareTypes(node, op, first, second);
			
			var candidates = _operatorRegistry.GetBinaryCandidates(op.Type);
			var isConjunction = op.Type == TokenType.OpAmpersandAmpersand;
			var isDisjunction = op.Type == TokenType.OpBarBar;
			IResolvedExpressionNode left, right;
			var tried = node.Left is CallExpressionNode ? Ask(VisitLeft) : Gather(VisitLeft);
			if (!isConjunction && tried.Value is ResolvedInvalidExpressionNode { NeedsTargetType: true })
			{
				right = AsPlace(VisitOperand(node.Right, candidates, 1));
				left = AsPlace(VisitPeerOperand(node.Left, VisitLeft, right.Type));
			}
			else
			{
				left = AsPlace(Use(tried));
				right = isConjunction || isDisjunction
					? AsPlace(WithNarrowings(left, isConjunction,
						() => VisitInScope(node.Right, GetBindings(left, isConjunction))))
					: VisitRightOperand(node.Right, op, left);
			}
			
			if (isConjunction)
				ReportRepeatedBindings(GetTrueBindings(left).Concat(GetTrueBindings(right)));
			
			if (isDisjunction)
				ReportRepeatedBindings(GetBindings(left, false).Concat(GetBindings(right, false)));
			
			var result = ResolveBinaryOperation(node, op, left, right);
			return isConjunction && result is ResolvedInvalidExpressionNode invalid
				? invalid.With(bindings: [..GetTrueBindings(left), ..GetTrueBindings(right)])
				: result;
			
			IResolvedExpressionNode VisitLeft() => VisitOperand(node.Left, candidates, 0);
		}
	}
	
	private IResolvedExpressionNode? CompareDescriptions(IExpressionNode node, Token op,
		IResolvedExpressionNode left, IResolvedExpressionNode right)
	{
		if (op.Type is not (TokenType.OpEqualEqual or TokenType.OpBangEqual) ||
		    (left.Type, right.Type) is not ((TypeInfoType, TypeInfoType) or (ModuleInfoType, ModuleInfoType)))
			return null;
		
		if (left.Syntax is TypeOfExpressionNode || right.Syntax is TypeOfExpressionNode)
			return RejectTypeOfTest(node, left.Syntax is TypeOfExpressionNode ? left.Syntax : right.Syntax);
		
		return CompareTypes(node, op, Describe(left.Type), Describe(right.Type));
		
		static TypeSymbol Describe(TypeSymbol description) => description switch
		{
			TypeInfoType info => info.Described,
			_ => ((ModuleInfoType)description).Described
		};
	}
	
	private static IResolvedExpressionNode CompareTypes(IExpressionNode node, Token op, TypeSymbol first,
		TypeSymbol second)
	{
		var test = new ResolvedMetadataExpressionNode(MetadataKind.SameType, NativeSymbols.Bool, node)
		{
			Described = first,
			Tested = second
		};
		
		return op.Type == TokenType.OpEqualEqual
			? test
			: new ResolvedUnaryOpExpressionNode(test, new NativeImpl(TokenType.OpBang, NativeSymbols.Bool), node);
	}
	
	private IResolvedExpressionNode PreferSymbol(IResolvedExpressionNode operand) =>
		operand is ResolvedCaseNameExpressionNode { Symbol: not null } caseName
			? AsPlace(GetFallback(caseName))
			: operand;
	
	private IResolvedExpressionNode VisitRightOperand(IExpressionNode syntax, Token op, IResolvedExpressionNode left)
	{
		if (FindOpenAddress(left) is not null)
			return AsPlace(VisitNode(syntax, null));
		
		var leftType = left.Type;
		var operators = _operatorRegistry.GetBinaryCandidates(op.Type);
		return AsPlace(VisitPeerOperand(syntax,
			() => VisitOperand(syntax, [..operators, ..FindOperatorCallables(leftType, op.Type)], 1, leftType),
			leftType));
	}
	
	private IResolvedExpressionNode ResolveBinaryOperation(IExpressionNode node, Token op, IResolvedExpressionNode left,
		IResolvedExpressionNode right)
	{
		_typePool.RegisterConversions(left.Type);
		_typePool.RegisterConversions(right.Type);
		var candidates = _operatorRegistry.GetBinaryCandidates(op.Type);
		if (AnyInvalid(left, right))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (CompareDescriptions(node, op, left, right) is { } compared)
			return compared;
		
		if (left.Type is PointerType && right.Type is PointerType && RecordComparison(left, right))
			return new ResolvedLiteralExpressionNode(NativeSymbols.Bool, false, node);
		
		if (left.Type is NeverType)
			return left;
		
		if (right.Type is NeverType && left.Type is not UntypedType)
			right = MaterializeExpression(right, left.Type);
		
		if (left.Type is UntypedUndefType || right.Type is UntypedUndefType)
			(left, right) = (TypeUndef(left, right.Type), TypeUndef(right, left.Type));
		
		if (AnyInvalid(left, right))
			return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		
		if (FoldLiterals(node, op.Type, left, right) is { } folded)
			return folded;
		
		if (left is ResolvedCaseNameExpressionNode && right is ResolvedCaseNameExpressionNode)
		{
			left = PreferSymbol(left);
			right = PreferSymbol(right);
			if (AnyInvalid(left, right))
				return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
		}
		
		if (survey is { } activeSurvey && left.Type is UntypedType && right.Type is UntypedType)
		{
			activeSurvey.MarkDefaulted(left);
			activeSurvey.MarkDefaulted(right);
		}
		
		if (ResolveDeclaredOperator(node, op, left, right) is { } declared)
			return declared;
		
		if (op.Type == TokenType.OpPlus && IsString(left.Type) && IsString(right.Type))
			return ConcatenateStrings(node, op, left, right);
		
		if (IsMixedSignComparison(op.Type, left.Type, right.Type))
		{
			var comparison = new NativeImpl(op.Type, NativeSymbols.Bool, left.Type, right.Type);
			return new ResolvedBinaryOpExpressionNode(left, right, comparison, node);
		}
		
		if (!IsShiftOrRotate(op.Type) &&
		    FindLossyMixedSign(left.Type, right.Type) is var (signedType, unsignedType))
		{
			if (FindMixedSignType(signedType, unsignedType) is not { } mixedType)
			{
				var hint = $"'{signedType.Name}' can't represent every '{unsignedType.Name}' value";
				if (CountBits(signedType) > CountBits(unsignedType))
					hint += signedType == NativeSymbols.IntSize ? " on 32-bit targets" : " on 64-bit targets";
				
				var mismatch = DiagnosticReporter.ReportBinaryOpMismatch(_operatorRegistry, left, op, right,
					node.SourceLocation);
				
				return Error(node, mismatch with { Hints = [hint] });
			}
			
			candidates = [..candidates.Where(candidate => candidate.ParameterTypes.All(type => type == mixedType))];
		}
		
		if (op.Type is TokenType.OpEqualEqual or TokenType.OpBangEqual &&
		    FindNullableOperand(left, right) is { } nullable)
			return new ResolvedBinaryOpExpressionNode(MaterializeExpression(left, nullable),
				MaterializeExpression(right, nullable),
				new NativeImpl(op.Type, NativeSymbols.Bool, nullable, nullable),
				node);
		
		var args = new[] { left, right };
		var resolutionSet = ResolveCallable(candidates, args);
		if (resolutionSet.IsAmbiguous)
			return Error(node, DescribeAmbiguousOperation(op, left, right));
		
		if (!resolutionSet.HasResult)
		{
			if (left.Type is UntypedType || right.Type is UntypedType)
			{
				var defaultLeft = DefaultLiteral(left);
				var defaultRight = DefaultLiteral(right);
				if (AnyInvalid(defaultLeft, defaultRight))
					return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
				
				if (ResolveDeclaredOperator(node, op, defaultLeft, defaultRight) is { } defaulted)
					return defaulted;
			}
			
			left = ResolveUnmatched(left, right.Type);
			right = ResolveUnmatched(right, left.Type);
			if (AnyInvalid(left, right))
				return new ResolvedInvalidExpressionNode(node, CurrentTargetType);
			
			var diagnostic = DiagnosticReporter.ReportBinaryOpMismatch(_operatorRegistry, left, op, right,
				node.SourceLocation);
			
			return Error(node, diagnostic);
		}
		
		var resolution = resolutionSet[0];
		var resolvedArgs = ApplyArgumentResolution(args, resolution);
		var operation = (OperationImpl)resolution.Callable;
		
		if (FindShiftRangeError(op.Type, resolvedArgs[0].Type, resolvedArgs[1]) is { } rangeError)
			return Error(node, rangeError);
		
		return new ResolvedBinaryOpExpressionNode(resolvedArgs[0], resolvedArgs[1], operation, node);
	}
	
	private List<MethodSymbol> FindOperators(TypeSymbol type, TokenType op) =>
		[..GetOperators(type, op).Where(static method => !method.HasReceiver)];
	
	private IEnumerable<ICallable> FindOperatorCallables(TypeSymbol type, TokenType op) => FindOperators(type, op)
		.Where(method => CanAccess(type, method.Function))
		.Select(method => new FunctionCallable(GetFunctionInfo(method, type)));
	
	private (List<MethodSymbol> Declared, ICallable[] Accessible) FindOperators(Token op, IResolvedExpressionNode left,
		IResolvedExpressionNode right)
	{
		TypeSymbol[] owners = left.Type == right.Type ? [left.Type] : [left.Type, right.Type];
		return ([..owners.SelectMany(owner => FindOperators(owner, op.Type))],
			[..owners.SelectMany(owner => FindOperatorCallables(owner, op.Type))]);
	}
	
	private static string DescribeAmbiguousOperation(Token op, IResolvedExpressionNode left,
		IResolvedExpressionNode right) =>
		$"Operation '{op.Text}' between '{left.Type.Name}' and '{right.Type.Name}' is ambiguous";
	
	private IResolvedExpressionNode? ResolveDeclaredOperator(IExpressionNode node, Token op,
		IResolvedExpressionNode left, IResolvedExpressionNode right)
	{
		var name = op.Text;
		var (declared, accessible) = FindOperators(op, left, right);
		if (declared.Count == 0)
			return null;
		
		if (accessible.Length == 0)
			return Error(node, ReportHiddenMember(op.SourceLocation, name, declared));
		
		var args = new[] { left, right };
		var violations = new List<Diagnostic>();
		ICallable[] candidates =
		[
			..accessible
				.Select(candidate => Specialize(candidate, name, args, null, op.SourceLocation, [], violations))
				.OfType<ICallable>()
		];
		
		var resolutionSet = ResolveCallable(candidates, args);
		if (resolutionSet.IsAmbiguous)
			return Error(node, DescribeAmbiguousOperation(op, left, right));
		
		if (!resolutionSet.HasResult && violations is [var violation])
			return Error(node, violation);
		
		if (!resolutionSet.HasResult)
			return null;
		
		var resolution = resolutionSet[0];
		var info = ((FunctionCallable)resolution.Callable).Info;
		TrackFunctionUse(info, node);
		return new ResolvedFunctionCallExpressionNode(info, ApplyArgumentResolution(args, resolution), node);
	}
	
	private IResolvedExpressionNode? ResolveDeclaredUnary(UnaryOpExpressionNode node, IResolvedExpressionNode operand)
	{
		var name = node.Op.Text;
		var declared = GetOperators(operand.Type, node.Op.Type).Where(static method => method.HasReceiver).ToList();
		if (declared.Count == 0)
			return null;
		
		if (declared.FirstOrDefault(method => CanAccess(operand.Type, method.Function)) is not { } unary)
			return Error(node, ReportHiddenMember(node.Op.SourceLocation, name, declared));
		
		var info = GetFunctionInfo(unary, operand.Type);
		TrackFunctionUse(info, node);
		return new ResolvedFunctionCallExpressionNode(info, [CreateReceiver(operand, info)], node);
	}
	
	private IResolvedExpressionNode DefaultLiteral(IResolvedExpressionNode operand) =>
		operand is ResolvedLiteralExpressionNode { Type: UntypedType } ? MaterializeAsDefault(operand) : operand;
	
	private static TypeSymbol? FindNullableOperand(IResolvedExpressionNode left, IResolvedExpressionNode right) =>
		(left.Type, right.Type) switch
		{
			(TypeParameterSymbol { HasNull: true } type, UntypedNullType) => type,
			(UntypedNullType, TypeParameterSymbol { HasNull: true } type) => type,
			_ => null
		};
	
	private IntegerType? SmallestFittingType(BigInteger value) =>
		new[] { NativeSymbols.Int32, NativeSymbols.Int64, NativeSymbols.Int128 }
			.FirstOrDefault(type => _arithmetic.Fits(value, type));
	
	private static bool IsMixedSignComparison(TokenType op, TypeSymbol left, TypeSymbol right) =>
		op is TokenType.OpLess or TokenType.OpLessEqual or TokenType.OpGreater or TokenType.OpGreaterEqual
			or TokenType.OpEqualEqual or TokenType.OpBangEqual &&
		left is IntegerType { IsSigned: var leftSigned } && right is IntegerType { IsSigned: var rightSigned } &&
		leftSigned != rightSigned;
	
	private static bool IsShiftOrRotate(TokenType op) => op is TokenType.OpLessLess or TokenType.OpLessLessEqual
		or TokenType.OpGreaterGreater or TokenType.OpGreaterGreaterEqual or TokenType.OpLessLessLess
		or TokenType.OpLessLessLessEqual or TokenType.OpGreaterGreaterGreater or TokenType.OpGreaterGreaterGreaterEqual;
	
	private Diagnostic? FindShiftRangeError(TokenType op, TypeSymbol valueType, IResolvedExpressionNode amount)
	{
		var isShift = op is TokenType.OpLessLess or TokenType.OpLessLessEqual or TokenType.OpGreaterGreater
			or TokenType.OpGreaterGreaterEqual;
		
		if (!isShift || _evaluator.Evaluate(amount) is not IntegerConstant { Value: var value })
			return null;
		
		var bits = CountBits(valueType);
		if (value >= 0 && value < bits)
			return null;
		
		return new Diagnostic(DiagnosticSeverity.Error, amount.Syntax.SourceLocation,
			$"Shift amount {value} is out of range for '{valueType.Name}'")
		{
			Hints = [$"'{valueType.Name}' has {bits} bits"]
		};
	}
	
	private (IntegerType Signed, IntegerType Unsigned)? FindLossyMixedSign(TypeSymbol left, TypeSymbol right)
	{
		if (left is not IntegerType a || right is not IntegerType b || a.IsSigned == b.IsSigned)
			return null;
		
		var (signedType, unsignedType) = a.IsSigned ? (a, b) : (b, a);
		return _conversionTable.FindImplicit(unsignedType, signedType) is null ? (signedType, unsignedType) : null;
	}
	
	private IntegerType? FindMixedSignType(IntegerType signedType, IntegerType unsignedType)
	{
		if (signedType.Kind == PrimitiveTypeKind.IntSize || unsignedType.Kind == PrimitiveTypeKind.UIntSize)
			return null;
		
		var bits = Math.Max(CountBits(signedType), CountBits(unsignedType) + 1);
		return NativeSymbols.PureIntegerTypes.FirstOrDefault(type =>
			type.IsSigned && type.Kind != PrimitiveTypeKind.IntSize && CountBits(type) >= bits);
	}
	
	private IResolvedExpressionNode VisitOperand(IExpressionNode node, IEnumerable<ICallable> candidates, int index,
		TypeSymbol? peer = null)
	{
		List<TypeSymbol> expected = [..ParameterTypesAt(candidates, index), ..peer is null ? [] : new[] { peer }];
		if (VisitCaseName(node, expected) is { } caseName)
			return caseName;
		
		return FindGenericCaseEnum(node) is { } definition && expected.OfType<EnumSymbol>()
			.Where(type => type.OriginalDefinition == definition)
			.ToOrderedSet() is [var target]
			? VisitNode(node, target)
			: VisitNode(node, null);
	}
	
	private IResolvedExpressionNode VisitPeerOperand(IExpressionNode node, Func<IResolvedExpressionNode> visit,
		TypeSymbol peer)
	{
		if (node is not CallExpressionNode || peer is UntypedType or InvalidType or NeverType)
			return visit();
		
		var tried = Ask(visit);
		if (tried.Value is not ResolvedInvalidExpressionNode { NeedsTargetType: true })
			return Use(tried);
		
		var hinted = Ask(() => VisitHinted(node, peer));
		return Use(IsInvalid(hinted.Value) ? tried : hinted);
	}
	
	private IResolvedExpressionNode ResolveOperationCall(CallExpressionNode node, IResolvedExpressionNode[] args,
		CallableResolution resolution)
	{
		var operands = ApplyArgumentResolution(args, resolution);
		return resolution.Callable switch
		{
			StoreCallable store => new ResolvedAssignmentExpressionNode(store.Place,
				((ResolvedMutArgumentExpressionNode)operands[0]).Place, store.Op, operands[1], store.Operation, node,
				false),
			OperationImpl operation when operands is [var operand] =>
				new ResolvedUnaryOpExpressionNode(operand, operation, node),
			var operation => new ResolvedBinaryOpExpressionNode(operands[0], operands[1], (OperationImpl)operation,
				node)
		};
	}
}