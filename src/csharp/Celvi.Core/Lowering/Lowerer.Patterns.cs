using System.Collections.Immutable;
using Celvi.Core.Binding.Conversions;
using Celvi.Core.Binding.Nodes;
using Celvi.Core.Binding.Operations;
using Celvi.Core.Symbols;
using Celvi.Core.Text;

namespace Celvi.Core.Lowering;

public sealed partial class Lowerer
{
	private sealed partial class FunctionLowerer
	{
		private void LowerPatternTests(Value subject, ImmutableArray<ResolvedPattern> patterns, BasicBlock success,
			BasicBlock failure)
		{
			for (var i = 0; i < patterns.Length; i++)
			{
				var next = i == patterns.Length - 1 ? failure : CreateBlock("match_alternative");
				LowerPatternTest(subject, patterns[i], success, next);
				currentBlock = next;
			}
		}
		
		private void LowerPatternTest(Value subject, ResolvedPattern pattern, BasicBlock success, BasicBlock failure)
		{
			var location = subject.SourceLocation;
			GetOrMakeBlock();
			if (pattern.TestedType is not null)
			{
				var tested = pattern.IsConditional ? CreateBlock("match_fields") : success;
				Branch(TestDyn(subject, pattern), tested, failure, location);
				if (tested == success)
					return;
				
				currentBlock = tested;
				LowerFieldTests(CastRecord(subject, pattern), pattern, success, failure);
				return;
			}
			
			if (pattern.Record is not null)
			{
				LowerFieldTests(subject, pattern, success, failure);
				return;
			}
			
			if (pattern.Test is { } test)
			{
				var tested = subject.Type is PointerType { BaseType: DynType dyn }
					? new UnaryOpValue(dyn, subject, UnaryOperation.Dereference, location)
					: subject;
				
				DeclareSubject(pattern.Subject!, tested);
				LowerBranch(test, success, failure);
				return;
			}
			
			var enumCase = pattern.Case!;
			var elements = pattern.Elements.Select(static (element, i) => (Element: element, Index: i))
				.Where(static entry => entry.Element is not null)
				.ToList();
			
			var matched = elements.Count == 0 ? success : CreateBlock("match_payload");
			Branch(TestCase(subject, enumCase), matched, failure, location);
			currentBlock = matched;
			var payloadTypes = _typePool.GetPayloadTypes((EnumSymbol)subject.Type, enumCase);
			for (var i = 0; i < elements.Count; i++)
			{
				var (element, index) = elements[i];
				var next = i == elements.Count - 1 ? success : CreateBlock("match_payload");
				LowerPatternTest(new EnumPayloadValue(payloadTypes[index], subject, enumCase, index, location),
					element!,
					next, failure);
				
				currentBlock = next;
			}
			
			currentBlock = null;
		}
		
		private void LowerFieldTests(Value record, ResolvedPattern pattern, BasicBlock success, BasicBlock failure)
		{
			var elements = pattern.Elements.Select(static (element, i) => (Element: element, Index: i))
				.Where(static entry => entry.Element is { IsIrrefutable: false })
				.ToList();
			
			if (elements.Count == 0)
			{
				End(new BranchTerminator(success, record.SourceLocation));
				return;
			}
			
			for (var i = 0; i < elements.Count; i++)
			{
				var (element, index) = elements[i];
				var next = i == elements.Count - 1 ? success : CreateBlock("match_field");
				LowerPatternTest(GetField(record, pattern, index, record.SourceLocation), element!, next, failure);
				currentBlock = next;
			}
			
			currentBlock = null;
		}
		
		private AccessValue GetField(Value record, ResolvedPattern pattern, int index, SourceLocation location)
		{
			var field = pattern.Fields[index];
			return new AccessValue(_typePool.GetTypeOfMember(field), record, field, location);
		}
		
		private UnaryOpValue CastRecord(Value address, ResolvedPattern pattern)
		{
			var location = address.SourceLocation;
			var type = pattern.TestedType!;
			var pointer = _typePool.GetPointerType(type);
			return new UnaryOpValue(type,
				new ConversionValue(address, new DynCastConversion(address.Type, pointer), location),
				UnaryOperation.Dereference, location);
		}
		
		private void DeclareSubject(LocalVariableSymbol subject, Value value)
		{
			var location = subject.Identifier.SourceLocation;
			var initializer = subject is { IsAlias: true, Type: PointerType pointer }
				? new UnaryOpValue(pointer, value, UnaryOperation.AddressOf, location)
				: value;
			
			Declare(subject, initializer, location, CurrentScopeId);
		}
		
		private Value LowerScrutinee(IResolvedExpressionNode node)
		{
			var value = VisitNode(node);
			return value is VariableValue or GlobalValue or AccessValue or IndexerValue
				or UnaryOpValue { Op: UnaryOperation.Dereference }
				? Flatten(value)
				: value.IsConstant || value is FoldedValue or SizeOfValue or AlignOfValue or ValueParameterValue
					or TypeConstantValue
					? value
					: StoreTemporary(value, "scrutinee");
		}
		
		private BinOpValue TestCase(Value scrutinee, EnumCaseSymbol enumCase)
		{
			var location = scrutinee.SourceLocation;
			var enumType = (EnumSymbol)scrutinee.Type;
			var tagType = _typePool.GetTagType(enumType);
			var tag = new EnumTagValue(tagType, scrutinee, location);
			var caseTag = MakeConstant(tagType, _typePool.GetCaseValue(enumType, enumCase));
			return new BinOpValue(NativeSymbols.Bool, tag, caseTag, BinaryOperation.Equal, location);
		}
		
		private void BindPattern(Value subject, ResolvedPattern pattern, bool ownsValue, bool holdsRecords = false)
		{
			if (pattern.TestedType is not null)
			{
				BindDyn(subject, pattern);
				if (pattern.Record is not null)
					BindFields(CastRecord(subject, pattern), pattern, ownsValue);
				
				return;
			}
			
			if (pattern.Record is not null)
			{
				BindFields(subject, pattern, ownsValue);
				return;
			}
			
			if (pattern.Case is not { } enumCase)
				return;
			
			var payloadTypes = _typePool.GetPayloadTypes((EnumSymbol)subject.Type, enumCase);
			for (var i = 0; i < pattern.Bindings.Length; i++)
			{
				var payload = new EnumPayloadValue(payloadTypes[i], subject, enumCase, i, subject.SourceLocation);
				var element = pattern.Elements.Length > i ? pattern.Elements[i] : null;
				if (holdsRecords && pattern.Bindings[i] is null && IsHeldRecord(element))
				{
					_heldSlots.Add(element!);
					BindPattern(StoreTemporary(new MoveValue(payload), "held"), element!, false);
				}
				else if (element is { Case: not null } && pattern.Bindings[i] is null)
				{
					BindPattern(payload, element, ownsValue, holdsRecords);
				}
				else
				{
					BindSlot(payload, pattern.Bindings[i], element, ownsValue);
				}
			}
		}
		
		private bool IsHeldRecord(ResolvedPattern? element) =>
			element is { Record: not null, TestedType: null, HasBindings: true } && !MovesParts(element);
		
		private void BindFields(Value record, ResolvedPattern pattern, bool ownsValue)
		{
			for (var i = 0; i < pattern.Fields.Length; i++)
			{
				var location = pattern.Bindings[i]?.Identifier.SourceLocation ?? record.SourceLocation;
				BindSlot(GetField(record, pattern, i, location), pattern.Bindings[i], pattern.Elements[i], ownsValue);
			}
		}
		
		private void BindSlot(Value slot, LocalVariableSymbol? binding, ResolvedPattern? element, bool ownsValue)
		{
			if (element is not null)
				BindPattern(slot, element, ownsValue);
			
			if (binding is null)
				return;
			
			var location = binding.Identifier.SourceLocation;
			if (binding is { Type: PointerType pointer } && PointsToSlot(binding))
				slot = new UnaryOpValue(pointer, slot, UnaryOperation.AddressOf, location);
			else if (_typePool.NeedsDrop(slot.Type))
				slot = new MoveValue(slot);
			
			Declare(binding, slot, location, CurrentScopeId);
		}
		
		private void ReleaseScrutinee(Value scrutinee, ResolvedPattern? pattern, bool isGuarded)
		{
			if (isGuarded && pattern is not null && pattern.AllBindings.Any(static binding => binding.IsAlias))
				return;
			
			if (pattern is { Case: not null })
			{
				ReleasePayload(scrutinee, pattern);
				Evaluate(Consume(scrutinee));
			}
			else if (pattern is { Record: not null, TestedType: null } && MovesParts(pattern))
			{
				ReleaseFields(scrutinee, pattern);
			}
			else
			{
				StoreTemporary(Consume(scrutinee), "unbound");
			}
		}
		
		private void ReleasePayload(Value subject, ResolvedPattern pattern)
		{
			var enumCase = pattern.Case!;
			var payloadTypes = _typePool.GetPayloadTypes((EnumSymbol)subject.Type, enumCase);
			for (var i = 0; i < pattern.Bindings.Length; i++)
			{
				if (TakesSlot(pattern.Bindings[i]))
					continue;
				
				var payload = new EnumPayloadValue(payloadTypes[i], subject, enumCase, i, subject.SourceLocation);
				ReleaseSlot(payload, pattern.Elements.Length > i ? pattern.Elements[i] : null);
			}
		}
		
		private void ReleaseSlot(Value slot, ResolvedPattern? element)
		{
			if (element is not null && _heldSlots.Contains(element))
				return;
			
			if (element is { Case: not null })
				ReleasePayload(slot, element);
			else if (element is { Record: not null, TestedType: null } && MovesParts(element))
				ReleaseFields(slot, element);
			else if (_typePool.NeedsDrop(slot.Type))
				StoreTemporary(new MoveValue(slot), "unbound");
		}
		
		private void ReleaseFields(Value record, ResolvedPattern pattern)
		{
			foreach (var field in _typePool.GetStoredFields((RecordSymbol)record.Type))
			{
				var index = pattern.Fields.IndexOf(field);
				var value = new AccessValue(_typePool.GetTypeOfMember(field), record, field, record.SourceLocation);
				if (index < 0)
				{
					if (_typePool.NeedsDrop(value.Type))
						StoreTemporary(new MoveValue(value), "unbound");
				}
				else if (!TakesSlot(pattern.Bindings[index]))
				{
					ReleaseSlot(value, pattern.Elements[index]);
				}
			}
		}
		
		private static bool PointsToSlot(LocalVariableSymbol binding) =>
			binding.Type is PointerType && (binding.IsAlias || binding.IsPointerBinding);
		
		private static bool TakesSlot(LocalVariableSymbol? binding) => binding is not null && !PointsToSlot(binding);
		
		private bool MovesParts(ResolvedPattern pattern) =>
			pattern.AllBindings.Any(binding => !binding.IsAlias && _typePool.NeedsDrop(binding.Type));
	}
}