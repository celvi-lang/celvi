namespace Celvi.Core.Binding;

public enum AnswerKind
{
	Size,
	SmallestSize,
	Facts,
	Implementation,
	BlanketBounds,
	GroupConstraints,
	Constraints,
	MemberBlocks,
	WrittenFields,
	Fields,
	Members,
	MatchedType,
	CaseValues,
	Signature,
	GlobalType,
	Global,
	TypeConstant,
	DefaultTypeArgument,
	DefaultArgument,
	ConstantBody,
	LoweredBody,
	ConstantSteps,
	FoldedFunction,
	Attributes,
	CopyAttributes,
	RequirementCopies,
	TraitCopies,
	ImplCopies,
	Constant,
	FoldedExpression,
	Template
}

public enum AnswerScope
{
	Whole,
	Constant,
	Declaration
}