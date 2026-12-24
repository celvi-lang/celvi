using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed unsafe partial class CodeGenerator
{
	private const LLVMAttributeIndex FunctionIndex = LLVMAttributeIndex.LLVMAttributeFunctionIndex;
	
	private void AddCAttributes(LLVMValueRef value, CSignature signature, bool isCall)
	{
		var returned = signature.Return;
		var first = returned.Kind == CPassKind.Indirect ? 2 : 1;
		if (returned.Kind == CPassKind.Indirect)
			AddTypeAttribute(value, (LLVMAttributeIndex)1, "sret", returned.Type, isCall);
		else if (returned.Kind == CPassKind.Direct)
			AddExtension(value, LLVMAttributeIndex.LLVMAttributeReturnIndex, returned.Extension, isCall);
		
		for (var i = 0; i < signature.Parameters.Length; i++)
		{
			var parameter = signature.Parameters[i];
			var index = (LLVMAttributeIndex)(first + i);
			if (parameter.Kind == CPassKind.Direct)
				AddExtension(value, index, parameter.Extension, isCall);
			
			if (!parameter.IsByValue)
				continue;
			
			AddTypeAttribute(value, index, "byval", parameter.Type, isCall);
			AddAttribute(value, index, "align", Math.Max(8u, _targetData.ABIAlignmentOfType(parameter.Type)), isCall);
		}
	}
	
	private static void AddExtension(LLVMValueRef value, LLVMAttributeIndex index, CExtension extension, bool isCall)
	{
		if (extension != CExtension.None)
			AddAttribute(value, index, extension == CExtension.Sign ? "signext" : "zeroext", isCall: isCall);
	}
	
	private static void MarkUnshared(LLVMValueRef function, uint parameter)
	{
		AddAttribute(function, (LLVMAttributeIndex)(parameter + 1), "noalias");
		AddAttribute(function, (LLVMAttributeIndex)(parameter + 1), "captures");
	}
	
	private static void AddAttribute(LLVMValueRef value, LLVMAttributeIndex index, string name, ulong argument = 0,
		bool isCall = false) => AddAttribute(value, index,
		LLVM.CreateEnumAttribute((LLVMOpaqueContext*)value.TypeOf.Context.Handle, GetAttributeKind(name), argument),
		isCall);
	
	private static void AddTypeAttribute(LLVMValueRef value, LLVMAttributeIndex index, string name, LLVMTypeRef type,
		bool isCall) => AddAttribute(value, index, LLVM.CreateTypeAttribute(
		(LLVMOpaqueContext*)value.TypeOf.Context.Handle, GetAttributeKind(name), (LLVMOpaqueType*)type.Handle), isCall);
	
	private static uint GetAttributeKind(string name)
	{
		using var marshaled = new MarshaledString(name);
		return LLVM.GetEnumAttributeKindForName(marshaled, (nuint)marshaled.Length);
	}
	
	private static void AddAttribute(LLVMValueRef value, LLVMAttributeIndex index, LLVMOpaqueAttributeRef* attribute,
		bool isCall)
	{
		if (isCall)
			LLVM.AddCallSiteAttribute((LLVMOpaqueValue*)value.Handle, index, attribute);
		else
			LLVM.AddAttributeAtIndex((LLVMOpaqueValue*)value.Handle, index, attribute);
	}
}