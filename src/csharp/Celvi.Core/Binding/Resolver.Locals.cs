using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Syntax.Nodes;
using Celvi.Core.Text;

namespace Celvi.Core.Binding;

public sealed partial class Resolver
{
	public IResolvedStatementNode Visit(VarStatementNode node)
	{
		var expectation = node.Type is { } specifiedType
			? new(CurrentResolutionContext.ResolveType(specifiedType), false)
			: settledTypes?.GetValueOrDefault(node) ?? default;
		
		var type = expectation.IsHint ? null : expectation.Type;
		var rejectsUndef = RejectUndefValue(node);
		OpenLocal? open = null;
		IResolvedExpressionNode? initializer;
		if (node.ExpressionNode is not { } initializerNode || rejectsUndef)
			initializer = null;
		else if (type is not null)
			initializer = VisitNode(initializerNode, type);
		else if (survey is null && initializerNode is UndefExpressionNode { Type: null })
		{
			Diagnostics.Error(node.Identifier.SourceLocation, $"Cannot infer the type of '{node.Identifier.Text}'");
			initializer = new ResolvedUndefExpressionNode(NativeSymbols.Invalid, initializerNode);
		}
		else
		{
			var value = VisitExpected(initializerNode, expectation);
			open = DeclareIfOpen(node, node.Identifier, initializerNode, value);
			
			initializer = MaterializeAsDefault(value);
		}
		
		if (type is null && initializer is null && !rejectsUndef)
			Diagnostics.Error(node.Identifier.SourceLocation, $"Cannot infer the type of '{node.Identifier.Text}'");
		
		if (type is null && initializer?.Type is NeverType)
		{
			Diagnostics.Error(node.Identifier.SourceLocation, "'never' can only be a return type");
			type = NativeSymbols.Invalid;
		}
		
		if (type is null && node.IsMutable && initializer is { Type: FunctionType { Shared: { } shared } })
		{
			initializer = CoerceToType(initializer, shared);
			type = shared;
		}
		
		type ??= initializer?.Type ?? NativeSymbols.Invalid;
		if (TypePool.FindValueDyn(type) is { } valueDyn)
		{
			var location = node.Type?.SourceLocation ?? node.ExpressionNode!.SourceLocation;
			Diagnostics.Error(location, $"Cannot use '{valueDyn.Name}' by value");
			
			type = NativeSymbols.Invalid;
		}
		
		var constant = node.IsConstant && initializer is not null && type is not InvalidType &&
		               !_typePool.NeedsDrop(type)
			? _evaluator.EvaluateRequired(initializer) ??
			  (_signatures.IsParametric(initializer) ? new ParametricConstant(initializer) : null)
			: null;
		
		if (node.IsConstant)
			ReportConstant(node.Identifier, node.Type?.SourceLocation ?? node.Identifier.SourceLocation, type,
				initializer, constant);
		
		RejectBuiltInName(node.Identifier);
		var symbol = new LocalVariableSymbol(node.Identifier, type, node.IsMutable)
		{
			ConstantValue = constant,
			IsConstant = node.IsConstant,
			IsUncertain = Containment?.Current.IsSilenced == true,
			IsDeferred = !node.IsMutable && initializer is null,
			StartsZeroed = node.IsMutable && initializer is null && HasLocalDefault(type)
		};
		
		DeclareLocal(symbol);
		if (initializer is ResolvedMetadataExpressionNode { Kind: MetadataKind.CaseValue, Loop: { } caseLoop })
			NarrowCase(symbol, caseLoop);
		
		if (open is not null)
			survey!.Bind(symbol, open);
		else if (node.Type is null && initializer is not null && FindOpenAddress(initializer) is { } address)
			survey!.Bind(symbol, address);
		
		return new ResolvedVarStatementNode(symbol, initializer, node);
	}
	
	public IResolvedStatementNode Visit(BrokenStatementNode node)
	{
		if (node.Name is { } name)
			DeclareLocal(new(name, NativeSymbols.Invalid, node.IsMutable) { IsUncertain = true });
		
		return new ResolvedBlockStatementNode(
			node.Parts.Select(part => new ResolvedExpressionStatementNode(VisitLoose(part), node)), node);
	}
	
	private void DeclareLocal(LocalVariableSymbol symbol)
	{
		var context = CurrentResolutionContext with { LocalScope = CurrentScope.With(symbol) };
		_resolutionContexts.Pop();
		_resolutionContexts.Push(context);
	}
	
	private bool RejectUndefValue(VarStatementNode node)
	{
		if (node is not { IsMutable: false, IsConstant: false, ExpressionNode: UndefExpressionNode undef })
			return false;
		
		Diagnostics.Error(undef.SourceLocation, "Cannot use 'undef' on local values");
		return true;
	}
	
	private void ReportConstant(Token name, SourceLocation typeLocation, TypeSymbol type,
		IResolvedExpressionNode? initializer, Constant? value)
	{
		if (type is InvalidType || initializer is ResolvedInvalidExpressionNode)
			return;
		
		if (_typePool.NeedsDrop(type))
			Diagnostics.Error(typeLocation, "Cannot store values with destructors in constants");
		else if (initializer is null)
			Diagnostics.Error(name.SourceLocation, "Cannot declare constants without values");
		else if (value is null)
			Diagnostics.Error(initializer.Syntax.SourceLocation,
				$"The initial value of '{name.Text}' must be a constant");
	}
	
	private bool HasLocalDefault(TypeSymbol type) =>
		type is RecordSymbol && !_typePool.HasDefault(type) && _typePool.GetConstructors(type)
			.Any(constructor => constructor.Symbol.IsDefaultConstructor && CanAccess(type, constructor.Symbol));
	
	public IResolvedExpressionNode Visit(UndefExpressionNode node)
	{
		var type = node.Type is null
			? CurrentTargetType ?? UntypedUndefType.Instance
			: CurrentResolutionContext.ResolveType(node.Type);
		
		return new ResolvedUndefExpressionNode(type, node);
	}
	
	private IResolvedExpressionNode TypeUndef(IResolvedExpressionNode operand, TypeSymbol peerType) =>
		operand.Type is UntypedUndefType
			? MaterializeExpression(operand, peerType is UntypedType ? NativeSymbols.Int32 : peerType)
			: operand;
}