using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class ReadOnlyDynamicCollectionPayloadTests
{
    private static EffectExecutionContext SingleOutputContext(EffectArgumentFieldType outType = EffectArgumentFieldType.Any) => new()
    {
        OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
        {
            [EffectProviderAnchorExtensions.OutputKey] = outType,
        },
    };

    [TestMethod]
    public void UnionAndHelperSupportReadOnlyArrayDelegate()
    {
        Func<int, ValueProviderFieldPayload> getter = i => i >= 0
            ? i * 10
            : ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

        ValueProviderFieldPayload payload = getter;
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(payload));
        Assert.IsFalse(ValueProviderFieldPayloadHelper.IsArray(payload, out _));
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsReadOnlyArray(payload, out var extracted));
        Assert.AreSame(getter, extracted);

        Assert.AreSame(getter, ValueProviderFieldPayloadHelper.FromObject(getter).Value);
        Assert.AreSame(getter, ValueProviderFieldPayloadHelper.ToObject(payload));
        Assert.AreSame(getter, ValueProviderFieldPayloadHelper.WrapAsArray(payload).Value);

        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryGetArrayElement(payload, 3, out var elem));
        Assert.AreEqual(30, elem.Value);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryGetArrayElement(payload, -1, out var negElem));
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(negElem));
    }

    [TestMethod]
    public void UnionAndHelperSupportReadOnlyDictionaryDelegate()
    {
        Func<string, ValueProviderFieldPayload> getter = k => k == "alpha"
            ? 42
            : ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput);

        ValueProviderFieldPayload payload = getter;
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsDictionary(payload));
        Assert.IsFalse(ValueProviderFieldPayloadHelper.IsDictionary(payload, out _));
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsReadOnlyDictionary(payload, out var extracted));
        Assert.AreSame(getter, extracted);

        Assert.AreSame(getter, ValueProviderFieldPayloadHelper.FromObject(getter).Value);
        Assert.AreSame(getter, ValueProviderFieldPayloadHelper.ToObject(payload));

        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryGetDictionaryValue(payload, "alpha", out var val));
        Assert.AreEqual(42, val.Value);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryGetDictionaryValue(payload, "missing", out var missingVal));
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(missingVal));
    }

    [TestMethod]
    public void WriteHelpersThrowNotSupportedExceptionForReadOnlyDelegates()
    {
        Func<int, ValueProviderFieldPayload> arrGetter = i => i;
        Func<string, ValueProviderFieldPayload> dictGetter = k => k;

        Assert.ThrowsExactly<NotSupportedException>(() =>
            ValueProviderFieldPayloadHelper.SetArrayElement(arrGetter, 0, 1));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ValueProviderFieldPayloadHelper.AppendToArray(arrGetter, [1, 2]));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ValueProviderFieldPayloadHelper.AppendToArray(null, [arrGetter], flatten: true));

        Assert.ThrowsExactly<NotSupportedException>(() =>
            ValueProviderFieldPayloadHelper.SetDictionaryValue(dictGetter, "k", 1));
        Assert.ThrowsExactly<NotSupportedException>(() =>
            ValueProviderFieldPayloadHelper.AppendToDictionary(dictGetter, [("k", 1)]));
    }

    [TestMethod]
    public void EffectFieldTypesRecognizeAndPreserveReadOnlyDelegates()
    {
        Func<int, ValueProviderFieldPayload> arrGetter = i => i;
        Func<string, ValueProviderFieldPayload> dictGetter = k => k;

        Assert.IsTrue(EffectFieldTypes.Accepts(EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array, arrGetter));
        Assert.IsFalse(EffectFieldTypes.Accepts(EffectArgumentFieldType.Integer | EffectArgumentFieldType.StringDictionary, arrGetter));
        Assert.AreEqual(EffectArgumentFieldType.Any | EffectArgumentFieldType.Array, EffectFieldTypes.InferValueType(arrGetter));
        Assert.AreSame(arrGetter, EffectFieldTypes.ConvertInput(EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array, arrGetter));

        Assert.IsTrue(EffectFieldTypes.Accepts(EffectArgumentFieldType.String | EffectArgumentFieldType.StringDictionary, dictGetter));
        Assert.IsFalse(EffectFieldTypes.Accepts(EffectArgumentFieldType.String | EffectArgumentFieldType.Array, dictGetter));
        Assert.AreEqual(EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary, EffectFieldTypes.InferValueType(dictGetter));
        Assert.AreSame(dictGetter, EffectFieldTypes.ConvertInput(EffectArgumentFieldType.String | EffectArgumentFieldType.StringDictionary, dictGetter));
    }

    [TestMethod]
    public void ArrayGetReadsDynamicallyAndFallsBackWhenInactive()
    {
        Func<int, ValueProviderFieldPayload> getter = i => i == 2
            ? "two"
            : ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput);

        var effect = new ArrayGetEffect();
        var hit = effect.Evaluate(SingleOutputContext(), [
            new(ArrayGetProvider.ArrayKey, EffectArgumentFieldType.Array, getter),
            new(ArrayGetProvider.IndexKey, EffectArgumentFieldType.Integer, 2),
        ]);
        Assert.AreEqual("two", hit[0].Payload.Value);

        var fallback = effect.Evaluate(SingleOutputContext(), [
            new(ArrayGetProvider.ArrayKey, EffectArgumentFieldType.Array, getter),
            new(ArrayGetProvider.IndexKey, EffectArgumentFieldType.Integer, 9),
            new(ArrayGetProvider.DefaultValueKey, EffectArgumentFieldType.String, "default"),
        ]);
        Assert.AreEqual("default", fallback[0].Payload.Value);
    }

    [TestMethod]
    public void DictionaryGetReadsDynamicallyAndFallsBackWhenInactive()
    {
        Func<string, ValueProviderFieldPayload> getter = k => k == "name"
            ? "framecut"
            : ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput);

        var effect = new DictionaryGetEffect();
        var hit = effect.Evaluate(SingleOutputContext(), [
            new(DictionaryGetProvider.DictionaryKey, EffectArgumentFieldType.StringDictionary, getter),
            new(DictionaryGetProvider.KeyName, EffectArgumentFieldType.String, "name"),
        ]);
        Assert.AreEqual("framecut", hit[0].Payload.Value);

        var fallback = effect.Evaluate(SingleOutputContext(), [
            new(DictionaryGetProvider.DictionaryKey, EffectArgumentFieldType.StringDictionary, getter),
            new(DictionaryGetProvider.KeyName, EffectArgumentFieldType.String, "unknown"),
            new(DictionaryGetProvider.DefaultValueKey, EffectArgumentFieldType.String, "fallback"),
        ]);
        Assert.AreEqual("fallback", fallback[0].Payload.Value);
    }

    [TestMethod]
    public void CollectionWriteEffectsFailOnReadOnlyDelegates()
    {
        Func<int, ValueProviderFieldPayload> arrGetter = i => i;
        Func<string, ValueProviderFieldPayload> dictGetter = k => k;

        var arraySet = new ArraySetEffect().Evaluate(SingleOutputContext(EffectArgumentFieldType.Array), [
            new(ArraySetProvider.ArrayKey, EffectArgumentFieldType.Array, arrGetter),
            new(ArraySetProvider.IndexKey, EffectArgumentFieldType.Integer, 0),
            new(ArraySetProvider.ValueKey, EffectArgumentFieldType.Integer, 99),
        ]);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(arraySet[0].Payload, out var arraySetErr));
        Assert.IsInstanceOfType<NotSupportedException>(arraySetErr.Exception);

        var arrayAppendBase = new ArrayAppendEffect().Evaluate(SingleOutputContext(EffectArgumentFieldType.Array), [
            new(ArrayAppendProvider.ArrayKey, EffectArgumentFieldType.Array, arrGetter),
            new("Item0", EffectArgumentFieldType.Integer, 1),
        ]);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(arrayAppendBase[0].Payload, out var appendBaseErr));
        Assert.IsInstanceOfType<NotSupportedException>(appendBaseErr.Exception);

        var arrayAppendFlatten = new ArrayAppendEffect().Evaluate(SingleOutputContext(EffectArgumentFieldType.Array), [
            new(ArrayAppendProvider.FlattenKey, EffectArgumentFieldType.Boolean, true),
            new("Item0", EffectArgumentFieldType.Array, arrGetter),
        ]);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(arrayAppendFlatten[0].Payload, out var appendFlattenErr));
        Assert.IsInstanceOfType<NotSupportedException>(appendFlattenErr.Exception);

        var dictSet = new DictionarySetEffect().Evaluate(SingleOutputContext(EffectArgumentFieldType.StringDictionary), [
            new(DictionarySetProvider.DictionaryKey, EffectArgumentFieldType.StringDictionary, dictGetter),
            new(DictionarySetProvider.KeyName, EffectArgumentFieldType.String, "k"),
            new(DictionarySetProvider.ValueKey, EffectArgumentFieldType.Integer, 99),
        ]);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(dictSet[0].Payload, out var dictSetErr));
        Assert.IsInstanceOfType<NotSupportedException>(dictSetErr.Exception);

        var dictAppend = new DictionaryAppendEffect().Evaluate(SingleOutputContext(EffectArgumentFieldType.StringDictionary), [
            new(DictionaryAppendProvider.DictionaryKey, EffectArgumentFieldType.StringDictionary, dictGetter),
            new("Key0", EffectArgumentFieldType.String, "k"),
            new("Value0", EffectArgumentFieldType.Integer, 1),
        ]);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(dictAppend[0].Payload, out var dictAppendErr));
        Assert.IsInstanceOfType<NotSupportedException>(dictAppendErr.Exception);
    }
}
