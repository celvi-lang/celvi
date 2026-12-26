using Celvi.Core.Collections;

namespace Celvi.Core.Binding;

public sealed partial class TypePool
{
	public StateSnapshot CreateSnapshot()
	{
		var snapshot = new StateSnapshot();
		ConversionTable.Save(snapshot);
		OperatorRegistry.Save(snapshot);
		Open.Save(snapshot);
		
		snapshot.SaveValue(() => ConformanceVersion, value => ConformanceVersion = value);
		snapshot.Save(_projects);
		snapshot.SaveNested(_instanceErrors);
		snapshot.Save(_expansionDiagnostics);
		
		snapshot.Save(SizeChecks);
		snapshot.SaveNested(GenericSizeChecks);
		snapshot.SaveNested(IndexedLoops);
		
		snapshot.SaveNested(_nativeMembers);
		snapshot.Save(_arrayTypes);
		snapshot.Save(_parametricArrayTypes);
		snapshot.Save(_valueArguments);
		snapshot.Save(_pointerTypes);
		snapshot.Save(_dynTypes);
		snapshot.Save(_parameterDynTypes);
		snapshot.SaveNested(_traitTypes);
		snapshot.Save(_fstrTypes);
		snapshot.Save(_typeInfoTypes);
		snapshot.Save(_metadataListTypes);
		snapshot.Save(_metadataProjections);
		snapshot.Save(_localMembers);
		snapshot.Save(_moduleTypes);
		snapshot.Save(_moduleInfoTypes);
		snapshot.Save(_dynMembers);
		snapshot.Save(_functionTypes);
		snapshot.Save(_closureTypes);
		snapshot.Save(_lambdaTypes);
		snapshot.Save(_functionDynTypes);
		snapshot.Save(_functionBounds);
		snapshot.Save(_memberTypes);
		snapshot.Save(_packInstances);
		snapshot.Save(_storedFields);
		snapshot.Save(_nativeConstructors);
		snapshot.Save(_caseValues);
		snapshot.Save(_matchValues);
		snapshot.SaveNested(_instances);
		snapshot.SaveNested(_functionInstances);
		snapshot.Save(_genericFunctions);
		snapshot.Save(_allConformances);
		snapshot.Save(_conformances);
		snapshot.SaveNested(_conformancesByTarget);
		snapshot.Save(_arrayConformances);
		snapshot.Save(_pointerConformances);
		snapshot.Save(_blanketConformances);
		snapshot.Save(_constantProjections);
		snapshot.Save(_bounds);
		snapshot.Save(_parameterBounds);
		snapshot.Save(_constructorBounds);
		snapshot.Save(_requiredTraits);
		snapshot.Save(_allMemberBlocks);
		snapshot.Save(_memberBlocks);
		snapshot.SaveNested(_atomicRequirements);
		snapshot.SaveNested(_typeConstantUses);
		snapshot.SaveNested(_constantBounds);
		snapshot.Save(_enumTags);
		snapshot.Save(_enumOperations);
		snapshot.Save(_slotKeywords);
		return snapshot;
	}
}