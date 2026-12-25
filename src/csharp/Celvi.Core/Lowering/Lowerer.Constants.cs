using Celvi.Core.Binding.Constants;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		public Value Visit(ResolvedLiteralExpressionNode node) =>
			MakeConstant(node.Type, node.Value);
		
		public Value Visit(ResolvedSizeOfExpressionNode node) =>
			new SizeOfValue(node.Target, node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedAlignOfExpressionNode node) =>
			new AlignOfValue(node.Target, node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedValueParameterExpressionNode node) =>
			new ValueParameterValue(node.Parameter, node.Type, node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedTypeConstantExpressionNode node) =>
			new TypeConstantValue(node.Use, node.Type, node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedDefaultArgumentExpressionNode node) =>
			new DefaultArgumentValue(node.Function, node.Index, node.Type, node.Syntax.SourceLocation);
		
		public Value Visit(ResolvedUndefExpressionNode node) =>
			new UndefValue(node.Type);
		
		private Value? LowerConstant(Constant? constant, SourceLocation location) => constant switch
		{
			IntegerConstant { Type: IntegerStorageType } c => MakeConstant(c.Type, c.Value),
			FloatConstant { Type: FloatType } c => new ConstantValue(c.Type, c.Value) { FloatBits = c.Bits },
			BoolConstant c => c.Value ? ConstantValue.True : ConstantValue.False,
			NullConstant { Type: not UntypedType } c => new ConstantValue(c.Type, null),
			StringConstant { Type: StringType } c => new ConstantValue(c.Type, c.Value),
			FunctionConstant c => new FunctionReferenceValue(c.Function, c.Type, location),
			_ => null
		};
		
		private static bool HoldsOnlyData(Constant constant) => constant switch
		{
			RecordConstant record => record.Fields.All(HoldsOnlyData),
			ArrayConstant array => array.Elements.All(HoldsOnlyData),
			EnumConstant enumValue => enumValue.Payload.All(HoldsOnlyData),
			_ => constant is not (FunctionConstant or ParametricConstant or InvalidConstant)
		};
	}
}