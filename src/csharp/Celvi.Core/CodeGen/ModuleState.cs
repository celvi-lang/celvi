using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Collections;
using Celvi.Core.Instantiation;
using Celvi.Core.Lowering;
using Celvi.Core.Symbols;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

internal sealed class ModuleState
(
	InstantiatedModule contents,
	LLVMModuleRef module,
	LLVMDIBuilderRef diBuilder
)
{
	public InstantiatedModule Contents { get; } = contents;
	public LoweredModule Lowered => Contents.Lowered;
	public LLVMModuleRef Module { get; } = module;
	public LLVMDIBuilderRef DiBuilder { get; } = diBuilder;
	public Dictionary<TypeSymbol, LLVMTypeRef> Types { get; } = [];
	public Dictionary<string, LLVMMetadataRef> DebugNamespaces { get; } = [];
	public Dictionary<FunctionInfo, LLVMFunctionInfo> Functions { get; } = [];
	public Dictionary<GlobalSymbol, LLVMValueRef> Globals { get; } = [];
	public Dictionary<GlobalSymbol, LLVMValueRef> StaticAccessors { get; } = [];
	public Dictionary<byte[], LLVMValueRef> Strings { get; } = new(ByteArrayComparer.Instance);
	public Dictionary<Constant, LLVMValueRef> ConstantStorage { get; } = [];
	public OrderedSet<ExternalLibrary> ExternalLibraries { get; } = [];
	public OrderedSet<string> ExternalFunctions { get; } = [];
	public OrderedSet<string> ExternalGlobals { get; } = [];
	public LLVMFunctionInfo? EntryPoint { get; set; }
	public LLVMMetadataRef DebugFile { get; set; }
	public Dictionary<string, LLVMMetadataRef> DebugFiles { get; } = [];
	public Dictionary<TypeSymbol, LLVMMetadataRef> DebugTypes { get; } = [];
}