using System.Text;
using Celvi.Core.Binding;
using Celvi.Core.Binding.Constants;
using Celvi.Core.Collections;
using Celvi.Core.Instantiation;
using Celvi.Core.Symbols;
using Celvi.Core.Text;
using LLVMSharp.Interop;

namespace Celvi.Core.CodeGen;

public sealed unsafe partial class CodeGenerator
{
	private void DefineGlobal(GlobalInfo info)
	{
		var global = CreateGlobal(info);
		if (_inputs.Exports.Contains(info.Symbol))
			_exportNames.Add(new(global.Name, true));
		
		if (IsExported(info.Symbol))
		{
			global.DLLStorageClass = LLVMDLLStorageClass.LLVMDLLExportStorageClass;
			global.Linkage = LLVMLinkage.LLVMDLLExportLinkage;
		}
		else if (info.Symbol.Visibility is Visibility.Private or Visibility.Module &&
		         !_inputs.Exports.Contains(info.Symbol))
		{
			global.Linkage = LLVMLinkage.LLVMInternalLinkage;
		}
		else if (IsInstance(info))
		{
			ShareDefinition(global, false);
		}
		else
		{
			global.Visibility = LLVMVisibility.LLVMHiddenVisibility;
		}
		
		if (info.Symbol.ExternalName is { } externalName)
			AddExternalName(global, MapTypeSymbol(info.Type), externalName, true,
				info.Symbol.Visibility == Visibility.Public);
	}
	
	private LLVMValueRef CreateGlobal(GlobalInfo info)
	{
		var initializer = EmitStaticConstant(GetStoredValue(info));
		var global = current.Module.AddGlobal(initializer.TypeOf, info.MangledName);
		global.Initializer = initializer;
		global.IsGlobalConstant = IsReadOnly(info);
		current.Globals[info.Symbol] = global;
		if (_config.DebugInfo)
			DescribeGlobal(info, global);
		
		return global;
	}
	
	private LLVMValueRef GetNamedFunction(string name, LLVMTypeRef type)
	{
		var function = current.Module.GetNamedFunction(name);
		return function.Handle != nint.Zero ? function : current.Module.AddFunction(name, type);
	}
	
	private static LLVMValueRef FindNamedFunction(LLVMModuleRef module, string name)
	{
		var function = module.GetNamedFunction(name);
		return function.Handle != nint.Zero ? function : FindNamedAlias(module, name);
	}
	
	private static LLVMValueRef FindNamedAlias(LLVMModuleRef module, string name)
	{
		using var marshaled = new MarshaledString(name);
		return new((nint)LLVM.GetNamedGlobalAlias((LLVMOpaqueModule*)module.Handle, marshaled, (nuint)name.Length));
	}
	
	private LLVMValueRef AddInternalGlobal(string name, LLVMValueRef initializer)
	{
		var global = current.Module.AddGlobal(initializer.TypeOf, name);
		global.Initializer = initializer;
		global.Linkage = LLVMLinkage.LLVMInternalLinkage;
		return global;
	}
	
	private LLVMValueRef DeclareGlobal(GlobalInfo info)
	{
		if (info.Symbol.IsImport && FindNamedAlias(current.Module, info.MangledName) is { Handle: not 0 } alias)
			return current.Globals[info.Symbol] = alias;
		
		var global = current.Module.AddGlobal(MapTypeSymbol(info.Type), info.MangledName);
		global.IsGlobalConstant = IsReadOnly(info);
		current.Globals[info.Symbol] = global;
		return global;
	}
	
	private static bool IsReadOnly(GlobalInfo info) => info.Symbol.IsConstant;
	
	private LLVMValueRef GetGlobal(GlobalInfo info)
	{
		if (current.Globals.TryGetValue(info.Symbol, out var existing))
			return existing;
		
		var global = DeclareGlobal(info);
		if (IsInstance(info))
		{
			global.Visibility = LLVMVisibility.LLVMHiddenVisibility;
		}
		else if (info.Symbol.IsImport)
		{
			if (global.IsAGlobalAlias.Handle != nint.Zero)
				return global;
			
			MarkImported(global);
			current.ExternalGlobals.Add(global.Name);
			if (info.Symbol.Syntax.Origin is { } origin)
				current.ExternalLibraries.Add(new(origin, info.Symbol));
		}
		else if (!_assemblySymbol.SignatureTable.Globals.ContainsKey(info.Symbol) && !_config.ExportsSymbols &&
		         _inputs.StaticLibrarySymbols.Contains(info.Symbol))
			global.DLLStorageClass = LLVMDLLStorageClass.LLVMDLLImportStorageClass;
		else if (!_assemblySymbol.SignatureTable.Globals.ContainsKey(info.Symbol))
			Import(global, info.Symbol);
		else if (info.Symbol.Visibility != Visibility.Public && !IsExported(info.Symbol))
			global.Visibility = LLVMVisibility.LLVMHiddenVisibility;
		
		return global;
	}
	
	private static bool IsInstance(GlobalInfo info) =>
		info.Symbol.ContainingType is NamedTypeSymbol { IsGenericInstance: true };
	
	private LLVMValueRef EmitGlobalLoad(GlobalInfo info, LLVMBuilderRef builder)
	{
		return LoadValue(builder, info.Type, EmitGlobalAddress(info, builder), info.Symbol.Name);
	}
	
	private LLVMValueRef EmitGlobalAddress(GlobalInfo info, LLVMBuilderRef builder)
	{
		if (info.Fault is { } fault && (fault.Wrapped is null || GetDeclaringChecks(info).Overflow))
			PanicIf(_true, fault.Message, fault.Location, builder);
		
		if (!current.Contents.RegisteredStatics.TryGetValue(info.Symbol, out var assembly))
			return GetGlobal(info);
		
		var accessor = GetStaticAccessor(info, assembly);
		return builder.BuildCall2(LLVMTypeRef.CreateFunction(OpaquePointer, []), accessor, Array.Empty<LLVMValueRef>(),
			info.Symbol.Name);
	}
	
	private Constant GetStoredValue(GlobalInfo info) =>
		info.Fault is { Wrapped: { } wrapped } && !GetDeclaringChecks(info).Overflow ? wrapped : info.Value!;
	
	private RuntimeChecks GetDeclaringChecks(GlobalInfo info) =>
		info.Symbol.ContainingType is NamedTypeSymbol { IsGenericInstance: true } instance &&
		_modules.FindAssembly(instance.Definition) is { } assembly &&
		_inputs.AssemblyChecks.TryGetValue(assembly, out var declaring)
			? declaring
			: _config.Checks;
	
	private LLVMTypeRef RegistryType => LLVMTypeRef.CreateFunction(OpaquePointer, [OpaquePointer]);
	
	private LLVMTypeRef RegistryNodeType =>
		_context.GetStructType([OpaquePointer, OpaquePointer, OpaquePointer, OpaquePointer], false);
	
	private LLVMTypeRef DropsType => LLVMTypeRef.CreateFunction(_context.VoidType, []);
	
	private LLVMValueRef GetStaticAccessor(GlobalInfo info, string assembly)
	{
		if (current.StaticAccessors.TryGetValue(info.Symbol, out var existing))
			return existing;
		
		var cache = current.Module.AddGlobal(OpaquePointer, $"{info.MangledName}.cache");
		cache.Initializer = LLVMValueRef.CreateConstNull(OpaquePointer);
		ShareDefinition(cache, false);
		
		var accessor = current.Module.AddFunction($"{info.MangledName}.address",
			LLVMTypeRef.CreateFunction(OpaquePointer, []));
		
		ShareDefinition(accessor, false);
		current.StaticAccessors[info.Symbol] = accessor;
		
		var value = EmitStaticConstant(GetStoredValue(info));
		var glue = _typePool.NeedsDrop(info.Type)
			? GetDropGlue(info.Type)
			: LLVMValueRef.CreateConstNull(OpaquePointer);
		
		var storage = AddInternalGlobal($"{info.MangledName}.storage", value);
		var name = GetOrCreateStringGlobal(Encoding.UTF8.GetBytes(info.MangledName + "\0"));
		var node = AddInternalGlobal($"{info.MangledName}.node", LLVMValueRef.CreateConstNamedStruct(RegistryNodeType,
			[name, storage, LLVMValueRef.CreateConstNull(OpaquePointer), glue]));
		
		using var builder = current.Module.Context.CreateBuilder();
		var entry = _context.AppendBasicBlock(accessor, "entry");
		var lookup = _context.AppendBasicBlock(accessor, "lookup");
		var cached = _context.AppendBasicBlock(accessor, "cached");
		builder.PositionAtEnd(entry);
		var pointer = builder.BuildLoad2(OpaquePointer, cache, "pointer");
		pointer.Alignment = (uint)_targetData.ABISizeOfType(OpaquePointer);
		LLVM.SetOrdering(pointer, LLVMAtomicOrdering.LLVMAtomicOrderingAcquire);
		builder.BuildCondBr(builder.BuildIsNull(pointer, "missing"), lookup, cached);
		
		builder.PositionAtEnd(lookup);
		var found = builder.BuildCall2(RegistryType, GetStaticRegistry(assembly), new[] { node }, "found");
		
		var store = builder.BuildStore(found, cache);
		store.Alignment = (uint)_targetData.ABISizeOfType(OpaquePointer);
		LLVM.SetOrdering(store, LLVMAtomicOrdering.LLVMAtomicOrderingRelease);
		builder.BuildRet(found);
		
		builder.PositionAtEnd(cached);
		builder.BuildRet(pointer);
		return accessor;
	}
	
	private LLVMValueRef GetStaticRegistry(string assembly) => GetLibraryFunction(
		Mangling.MangleStaticRegistry(assembly), RegistryType, _inputs.DynamicAssemblies.Contains(assembly));
	
	private LLVMValueRef GetStaticDrops(string assembly) => GetLibraryFunction(Mangling.MangleStaticDrops(assembly),
		DropsType, _inputs.LoadedAssemblies.Contains(assembly));
	
	private LLVMValueRef GetLibraryFunction(string name, LLVMTypeRef type, bool isImported)
	{
		var function = GetNamedFunction(name, type);
		if (isImported)
			MarkImported(function);
		
		return function;
	}
	
	private void EmitStaticRegistry()
	{
		var sizeType = MapTypeSymbol(NativeSymbols.UIntSize);
		var byteType = _context.Int8Type;
		var nodeType = RegistryNodeType;
		var registry = GetStaticRegistry(_assemblySymbol.Name);
		registry.DLLStorageClass = LLVMDLLStorageClass.LLVMDLLExportStorageClass;
		foreach (var hosted in _inputs.HostedRegistries)
		{
			var name = Mangling.MangleStaticRegistry(hosted);
			using var empty = new MarshaledString(string.Empty);
			var alias = new LLVMValueRef((nint)LLVM.AddAlias2((LLVMOpaqueModule*)current.Module.Handle,
				(LLVMOpaqueType*)RegistryType.Handle, 0, (LLVMOpaqueValue*)registry.Handle, empty));
			
			var declared = current.Module.GetNamedFunction(name);
			if (declared.Handle != nint.Zero)
			{
				declared.ReplaceAllUsesWith(alias);
				declared.DeleteFunction();
			}
			
			alias.Name = name;
			alias.DLLStorageClass = LLVMDLLStorageClass.LLVMDLLExportStorageClass;
		}
		
		var head = AddInternalGlobal(".statics.head", LLVMValueRef.CreateConstNull(OpaquePointer));
		var guard = AddInternalGlobal(".statics.lock", LLVMValueRef.CreateConstInt(_context.Int32Type, 0));
		var added = registry.GetParam(0);
		var zero = LLVMValueRef.CreateConstInt(sizeType, 0);
		var one = LLVMValueRef.CreateConstInt(sizeType, 1);
		
		var entry = _context.AppendBasicBlock(registry, "entry");
		var acquire = _context.AppendBasicBlock(registry, "acquire");
		var search = _context.AppendBasicBlock(registry, "search");
		var visit = _context.AppendBasicBlock(registry, "visit");
		var compare = _context.AppendBasicBlock(registry, "compare");
		var scan = _context.AppendBasicBlock(registry, "scan");
		var compareNext = _context.AppendBasicBlock(registry, "compare_next");
		var matched = _context.AppendBasicBlock(registry, "matched");
		var advance = _context.AppendBasicBlock(registry, "advance");
		var found = _context.AppendBasicBlock(registry, "found");
		var link = _context.AppendBasicBlock(registry, "link");
		var release = _context.AppendBasicBlock(registry, "release");
		
		using var builder = current.Module.Context.CreateBuilder();
		builder.PositionAtEnd(entry);
		var key = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, added, 0, "added_key"), "key");
		builder.BuildBr(acquire);
		
		builder.PositionAtEnd(acquire);
		LLVMValueRef exchange = LLVM.BuildAtomicCmpXchg(builder, guard,
			LLVMValueRef.CreateConstInt(_context.Int32Type, 0),
			LLVMValueRef.CreateConstInt(_context.Int32Type, 1), LLVMAtomicOrdering.LLVMAtomicOrderingAcquire,
			LLVMAtomicOrdering.LLVMAtomicOrderingMonotonic, 0);
		
		builder.BuildCondBr(builder.BuildExtractValue(exchange, 1, "locked"), search, acquire);
		
		builder.PositionAtEnd(search);
		var first = builder.BuildLoad2(OpaquePointer, head, "first");
		builder.BuildBr(visit);
		
		builder.PositionAtEnd(visit);
		var node = builder.BuildPhi(OpaquePointer, "node");
		builder.BuildCondBr(builder.BuildIsNull(node, "end"), link, compare);
		
		builder.PositionAtEnd(compare);
		var nodeKey = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, node, 0, "key_slot"),
			"node_key");
		
		builder.BuildBr(scan);
		
		builder.PositionAtEnd(scan);
		var index = builder.BuildPhi(sizeType, "index");
		var left = builder.BuildLoad2(byteType, builder.BuildGEP2(byteType, nodeKey, new[] { index }, "left_slot"),
			"left");
		
		var right = builder.BuildLoad2(byteType, builder.BuildGEP2(byteType, key, new[] { index }, "right_slot"),
			"right");
		
		builder.BuildCondBr(builder.BuildICmp(LLVMIntPredicate.LLVMIntEQ, left, right, "same"), matched, advance);
		
		builder.PositionAtEnd(matched);
		builder.BuildCondBr(builder.BuildIsNull(left, "terminated"), found, compareNext);
		
		builder.PositionAtEnd(compareNext);
		var nextIndex = builder.BuildAdd(index, one, "next_index");
		builder.BuildBr(scan);
		index.AddIncoming([zero, nextIndex], [compare, compareNext], 2);
		
		builder.PositionAtEnd(advance);
		var next = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, node, 2, "next_slot"), "next");
		builder.BuildBr(visit);
		node.AddIncoming([first, next], [search, advance], 2);
		
		builder.PositionAtEnd(found);
		var storage = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, node, 1, "storage_slot"),
			"storage");
		
		builder.BuildBr(release);
		
		builder.PositionAtEnd(link);
		builder.BuildStore(first, builder.BuildStructGEP2(nodeType, added, 2, "added_next"));
		builder.BuildStore(added, head);
		var linked = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, added, 1, "added_storage"),
			"linked");
		
		builder.BuildBr(release);
		
		builder.PositionAtEnd(release);
		var result = builder.BuildPhi(OpaquePointer, "result");
		result.AddIncoming([storage, linked], [found, link], 2);
		var unlock = builder.BuildStore(LLVMValueRef.CreateConstInt(_context.Int32Type, 0), guard);
		unlock.Alignment = 4;
		LLVM.SetOrdering(unlock, LLVMAtomicOrdering.LLVMAtomicOrderingRelease);
		builder.BuildRet(result);
	}
	
	private IEnumerable<GlobalInfo> GetDroppedStatics(InstantiatedModule module) =>
		module.Statics.Values.Where(info => _typePool.NeedsDrop(info.Type));
	
	private void EmitStaticDrops(List<ModuleState> states, bool hasRegistry)
	{
		var dropped = states.Where(state => GetDroppedStatics(state.Contents).Any()).ToList();
		foreach (var state in dropped)
		{
			current = state;
			EmitModuleDrops(state);
		}
		
		current = states[0];
		var drops = GetStaticDrops(_assemblySymbol.Name);
		if (_config.ExportsSymbols)
			drops.DLLStorageClass = LLVMDLLStorageClass.LLVMDLLExportStorageClass;
		else
			drops.Visibility = LLVMVisibility.LLVMHiddenVisibility;
		
		using var builder = CreateGeneratedBuilder(drops, drops.Name, SourceLocation.None);
		if (hasRegistry)
			EmitRegistryDrops(drops, builder);
		
		foreach (var state in OrderForDrops(dropped))
			builder.BuildCall2(DropsType, GetModuleDrops(state), Array.Empty<LLVMValueRef>());
		
		foreach (var assembly in _inputs.ContainedAssemblies)
			builder.BuildCall2(DropsType, GetStaticDrops(assembly), Array.Empty<LLVMValueRef>());
		
		builder.BuildRetVoid();
	}
	
	private LLVMValueRef GetModuleDrops(ModuleState state)
	{
		var drops = GetNamedFunction(Mangling.MangleModuleDrops(_assemblySymbol.Name, state.Lowered.Symbol.Name),
			DropsType);
		
		drops.Visibility = LLVMVisibility.LLVMHiddenVisibility;
		return drops;
	}
	
	private void EmitModuleDrops(ModuleState state)
	{
		var drops = GetModuleDrops(state);
		using var builder = CreateGeneratedBuilder(drops, drops.Name, SourceLocation.None);
		foreach (var info in GetDroppedStatics(state.Contents).Reverse())
			EmitDropCall(info.Type, state.Globals[info.Symbol], builder);
		
		builder.BuildRetVoid();
	}
	
	private List<ModuleState> OrderForDrops(List<ModuleState> states)
	{
		var ordered = new List<ModuleState>();
		var visited = new HashSet<ModuleState>();
		var included = states.ToHashSet();
		foreach (var state in states)
			Visit(state);
		
		ordered.Reverse();
		return ordered;
		
		void Visit(ModuleState state)
		{
			if (!visited.Add(state))
				return;
			
			foreach (var dependency in FindImportedModules(state))
				Visit(dependency);
			
			if (included.Contains(state))
				ordered.Add(state);
		}
	}
	
	private IEnumerable<ModuleState> FindImportedModules(ModuleState state) => state.Lowered.Files
		.SelectMany(file =>
			_assemblySymbol.SignatureTable.ImportEnvironments.GetValueOrDefault(file.Symbol)?.ImportedSymbols ?? [])
		.Select(_modules.FindModule)
		.OfType<ModuleSymbol>()
		.Select(_moduleStates.GetValueOrDefault)
		.OfType<ModuleState>()
		.Where(dependency => dependency != state)
		.ToOrderedSet();
	
	private void EmitRegistryDrops(LLVMValueRef drops, LLVMBuilderRef builder)
	{
		var nodeType = RegistryNodeType;
		var head = current.Module.GetNamedGlobal(".statics.head");
		var entry = builder.InsertBlock;
		var visit = _context.AppendBasicBlock(drops, "visit");
		var check = _context.AppendBasicBlock(drops, "check");
		var drop = _context.AppendBasicBlock(drops, "drop");
		var advance = _context.AppendBasicBlock(drops, "advance");
		var done = _context.AppendBasicBlock(drops, "done");
		var first = builder.BuildLoad2(OpaquePointer, head, "first");
		builder.BuildBr(visit);
		
		builder.PositionAtEnd(visit);
		var node = builder.BuildPhi(OpaquePointer, "node");
		builder.BuildCondBr(builder.BuildIsNull(node, "end"), done, check);
		
		builder.PositionAtEnd(check);
		var glue = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, node, 3, "drop_slot"), "glue");
		builder.BuildCondBr(builder.BuildIsNull(glue, "kept"), advance, drop);
		
		builder.PositionAtEnd(drop);
		var storage = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, node, 1, "storage_slot"),
			"storage");
		
		builder.BuildCall2(DropGlueType, glue, [storage]);
		builder.BuildBr(advance);
		
		builder.PositionAtEnd(advance);
		var next = builder.BuildLoad2(OpaquePointer, builder.BuildStructGEP2(nodeType, node, 2, "next_slot"), "next");
		builder.BuildBr(visit);
		node.AddIncoming([first, next], [entry, advance], 2);
		builder.PositionAtEnd(done);
	}
}