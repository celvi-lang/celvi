using Celvi.Core.Binding;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed partial class CodeGenerator
{
	private LLVMValueRef EmitFunctionReference(FunctionInfo function, TypeSymbol type)
	{
		if (type is FunctionType { IsExternal: false } functionType)
		{
			var environment = LLVMValueRef.CreateConstNull(OpaquePointer);
			return _context.GetConstStruct([
				GetClosureThunk(function, functionType),
				environment
			], false);
		}
		
		return function.Symbol.IsExternal ? GetFunctionValue(function) : GetExternalThunk(function);
	}
	
	private LLVMValueRef EmitClosure(ClosureValue closure, LLVMBuilderRef builder)
	{
		var closureType = MapTypeSymbol(closure.Type);
		if (IsLarge(closure.Type))
		{
			var slot = BuildEntryAlloca(builder, closureType, "closure");
			for (var i = 0; i < closure.Captures.Length; i++)
				StoreValue(builder, closure.Captures[i].Type, EmitValue(closure.Captures[i], builder),
					builder.BuildStructGEP2(closureType, slot, (uint)i, "capture"));
			
			return slot;
		}
		
		var value = closureType.Undef;
		for (var i = 0; i < closure.Captures.Length; i++)
		{
			var capture = LoadSsa(builder, closure.Captures[i].Type, EmitValue(closure.Captures[i], builder));
			value = builder.BuildInsertValue(value, capture, (uint)i, "closure");
		}
		
		return value;
	}
	
	private LLVMValueRef EmitClosureField(ClosureFieldValue capture, LLVMBuilderRef builder)
	{
		var environmentType = _context.GetStructType([..capture.Fields.Select(MapTypeSymbol)], false);
		return builder.BuildStructGEP2(environmentType, currentFunction.FunctionValue.GetParam(0), (uint)capture.Index,
			"capture");
	}
	
	private LLVMValueRef Int32Zero => LLVMValueRef.CreateConstInt(_context.Int32Type, 0);
	
	private LLVMValueRef GetClosureThunk(FunctionInfo function, FunctionType type)
	{
		GetFunctionValue(function);
		var target = current.Functions[function];
		var actual = function.Signature;
		var adapts = FunctionType.CanAdapt(actual.ReturnType, type.ReturnType) ||
		             FunctionType.DiscardsResult(actual.ReturnType, type) || actual.ParameterTypes
			             .Where((parameter, i) => FunctionType.CanAdapt(type.ParameterTypes[i], parameter))
			             .Any();
		
		var name = adapts
			? $"{target.FunctionValue.Name}$fun${Mangling.MangleTypeName(type, _modules)}"
			: $"{target.FunctionValue.Name}$fun";
		
		var parameterTypes = adapts
			? MapCallParameters(type).ToArray()
			: actual.ParameterTypes.Select((parameter, i) => MapParameterType(parameter, actual.GetMode(i))).ToArray();
		
		var returnType = adapts ? type.ReturnType : actual.ReturnType;
		return GetThunk(name, CreateInternalFunctionType(returnType, [OpaquePointer], parameterTypes),
			GetDisplayName(function, GeneratedKind.Adapter), function.Symbol.Definition, (thunk, builder) =>
			{
				var args = parameterTypes
					.Select((_, i) => AdaptFunction(type.ParameterTypes[i], actual.ParameterTypes[i],
						thunk.GetParam((uint)i + 1), builder))
					.ToList();
				
				EmitThunkReturn(thunk, returnType, actual.ReturnType, AdaptFunction(actual.ReturnType, type.ReturnType,
					BuildCall(target, actual, args, builder), builder), builder);
			});
	}
	
	private LLVMValueRef AdaptFunction(TypeSymbol from, TypeSymbol to, LLVMValueRef value, LLVMBuilderRef builder) =>
		from is FunctionType source && to is FunctionType target && FunctionType.CanAdapt(source, target)
			? BuildFunctionValue(MapTypeSymbol(target), GetExternalCallThunk(source, target), value,
				builder)
			: value;
	
	private LLVMValueRef GetExternalThunk(FunctionInfo function)
	{
		GetFunctionValue(function);
		var target = current.Functions[function];
		var name = $"{target.FunctionValue.Name}$ext";
		var existing = current.Module.GetNamedFunction(name);
		if (existing.Handle != nint.Zero)
			return existing;
		
		var signature = ClassifyC(function.Signature.ParameterTypes, function.Signature.ReturnType);
		var thunk = current.Module.AddFunction(name, signature.CreateFunctionType(false));
		var isIndirect = signature.Return.Kind == CPassKind.Indirect;
		AddCAttributes(thunk, signature, false);
		if (target.FunctionValue.DLLStorageClass == LLVMDLLStorageClass.LLVMDLLImportStorageClass)
		{
			Import(thunk, function.Symbol);
			return thunk;
		}
		
		ShareDefinition(thunk, IsExported(function.Symbol));
		using var builder = CreateGeneratedBuilder(thunk, GetDisplayName(function, GeneratedKind.Adapter),
			function.Symbol.Definition);
		
		var first = isIndirect ? 1u : 0u;
		var args = function.Signature.ParameterTypes
			.Select((type, i) => ReceiveCArgument(signature.Parameters[i], type, thunk.GetParam(first + (uint)i),
				builder))
			.ToArray();
		
		var returnType = function.Signature.ReturnType;
		var result = BuildInternalCall(builder, target.FunctionType, target.FunctionValue, returnType, [], args);
		if (target.ReturnType.Kind == LLVMTypeKind.LLVMVoidTypeKind)
		{
			builder.BuildRetVoid();
		}
		else if (isIndirect)
		{
			StoreValue(builder, returnType, result, thunk.GetParam(0));
			builder.BuildRetVoid();
		}
		else
		{
			builder.BuildRet(PassCArgument(signature.Return, returnType, result, builder));
		}
		
		return thunk;
	}
	
	private bool ExportsAdapter(FunctionInfo function) =>
		!function.IsCopy && _inputs.Exports.Contains(function.Symbol) &&
		function.Symbol is { Kind: FunctionKind.Free, IsExternal: false, Captures.IsEmpty: true } &&
		function.Signature.ParameterModes.All(static mode => mode == ParameterMode.Value) &&
		function.Signature.ParameterTypes.Append(function.Signature.ReturnType).All(_typePool.IsExtCompatible);
	
	private bool IsDefinedHere(FunctionSymbol symbol)
	{
		while (symbol.ContainingFunction is { } outer)
			symbol = outer.Symbol;
		
		return _assemblySymbol.SignatureTable.Functions.ContainsKey(symbol) || _panicAdapters.Contains(symbol);
	}
}