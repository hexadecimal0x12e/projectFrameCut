using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System.Globalization;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect;

internal static class CollectionTypeResolutionHelper
{
    public static EffectArgumentFieldType UnifyElementTypes(IEnumerable<EffectArgumentFieldType> candidates)
    {
        EffectArgumentFieldType? unified = null;
        foreach (var raw in candidates)
        {
            if (raw.HasFlag(EffectArgumentFieldType.Any) || raw == EffectArgumentFieldType.Unknown)
                continue;
            var candidate = raw.IsCollection() ? raw : raw.BaseType();
            if (candidate == EffectArgumentFieldType.Unknown || candidate == EffectArgumentFieldType.Any)
                continue;
            if (unified is null)
            {
                unified = candidate;
                continue;
            }
            if (unified.Value == candidate)
                continue;
            if (!unified.Value.IsCollection() && !candidate.IsCollection()
                && IsNumeric(unified.Value) && IsNumeric(candidate))
            {
                unified = EffectArgumentFieldType.Numeric;
                continue;
            }
            if (EffectFieldTypes.AreCompatible(unified.Value, candidate)
                && EffectFieldTypes.AreCompatible(candidate, unified.Value))
                continue;
            return EffectArgumentFieldType.Unknown;
        }
        return unified ?? EffectArgumentFieldType.Unknown;
    }

    public static EffectArgumentFieldType ResolveCollectionOutput(
        EffectArgumentFieldType containerFlag,
        EffectFieldTypeContext context,
        string? baseCollectionKey,
        IEnumerable<string> itemKeys,
        bool flatten = false)
    {
        var candidates = new List<EffectArgumentFieldType>();
        if (baseCollectionKey is not null && IsConnected(context, baseCollectionKey))
        {
            var baseType = context.InputTypes.GetValueOrDefault(baseCollectionKey, EffectArgumentFieldType.Unknown);
            if (!baseType.HasFlag(EffectArgumentFieldType.Any))
            {
                var elem = baseType.IsCollection() ? baseType.ElementType() : baseType;
                if (elem.BaseType() == EffectArgumentFieldType.Unknown && baseType.IsCollection())
                    return containerFlag;
                if (elem != EffectArgumentFieldType.Unknown && !elem.HasFlag(EffectArgumentFieldType.Any))
                    candidates.Add(elem);
            }
        }
        foreach (var key in itemKeys)
        {
            if (!IsConnected(context, key)) continue;
            var itemType = context.InputTypes.GetValueOrDefault(key, EffectArgumentFieldType.Unknown);
            if (itemType.HasFlag(EffectArgumentFieldType.Any) || itemType == EffectArgumentFieldType.Unknown)
            {
                if (context.Parameters.TryGetValue(key, out var raw) && raw is not null)
                    itemType = EffectFieldTypes.InferValueType(raw);
            }
            if (flatten && itemType.IsArray())
            {
                var elem = itemType.ElementType();
                if (elem.BaseType() == EffectArgumentFieldType.Unknown)
                    return containerFlag;
                if (elem != EffectArgumentFieldType.Unknown && !elem.HasFlag(EffectArgumentFieldType.Any))
                    candidates.Add(elem);
            }
            else if (itemType != EffectArgumentFieldType.Unknown && !itemType.HasFlag(EffectArgumentFieldType.Any))
            {
                candidates.Add(itemType);
            }
        }
        if (candidates.Count == 0)
            return containerFlag;
        var unified = UnifyElementTypes(candidates);
        return unified == EffectArgumentFieldType.Unknown ? containerFlag : unified | containerFlag;
    }

    public static EffectArgumentFieldType ResolveElementOutput(
        EffectFieldTypeContext context,
        string collectionKey,
        string defaultKey)
    {
        if (IsConnected(context, collectionKey))
        {
            var colType = context.InputTypes.GetValueOrDefault(collectionKey, EffectArgumentFieldType.Any);
            if (!colType.HasFlag(EffectArgumentFieldType.Any))
            {
                var elem = colType.ElementType();
                if (elem.BaseType() != EffectArgumentFieldType.Unknown)
                    return elem;
            }
        }
        if (IsConnected(context, defaultKey))
        {
            var defType = context.InputTypes.GetValueOrDefault(defaultKey, EffectArgumentFieldType.Any);
            if (!defType.HasFlag(EffectArgumentFieldType.Any) && defType.BaseType() != EffectArgumentFieldType.Unknown)
                return defType;
        }
        if (context.Parameters.TryGetValue(defaultKey, out var raw) && raw is not null && raw is not "")
        {
            var inferred = EffectFieldTypes.InferValueType(raw);
            if (!inferred.HasFlag(EffectArgumentFieldType.Any) && inferred.BaseType() != EffectArgumentFieldType.Unknown)
                return inferred;
        }
        return EffectArgumentFieldType.Any;
    }

    public static bool IsConnected(EffectFieldTypeContext context, string key) =>
        context.State.Bindings.TryGetValue(key, out var src)
        && !string.IsNullOrWhiteSpace(src)
        && src != IEffectProvider.NoConnectionGUID.ToString();

    private static bool IsNumeric(EffectArgumentFieldType type) => type is EffectArgumentFieldType.Integer
        or EffectArgumentFieldType.UnsignedInteger or EffectArgumentFieldType.Long
        or EffectArgumentFieldType.UnsignedLong or EffectArgumentFieldType.Numeric;

    internal static bool TryReadInt(object? raw, out int value)
    {
        value = 0;
        switch (EffectParamConvert.Normalize(raw is Func<object> f ? f() : raw))
        {
            case int i: value = i; return true;
            case uint u when u <= int.MaxValue: value = (int)u; return true;
            case long l when l is >= int.MinValue and <= int.MaxValue: value = (int)l; return true;
            case ulong ul when ul <= int.MaxValue: value = (int)ul; return true;
            case short s: value = s; return true;
            case ushort us: value = us; return true;
            case byte b: value = b; return true;
            case sbyte sb: value = sb; return true;
            case float fl when float.IsFinite(fl): value = Convert.ToInt32(fl, CultureInfo.InvariantCulture); return true;
            case double d when double.IsFinite(d): value = Convert.ToInt32(d, CultureInfo.InvariantCulture); return true;
            case decimal m: value = Convert.ToInt32(m, CultureInfo.InvariantCulture); return true;
            case string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                value = parsed; return true;
            default:
                return false;
        }
    }

    internal static bool TryReadBool(object? raw, out bool value)
    {
        value = false;
        switch (EffectParamConvert.Normalize(raw is Func<object> f ? f() : raw))
        {
            case bool b: value = b; return true;
            case string text when bool.TryParse(text, out var parsed): value = parsed; return true;
            case int i: value = i != 0; return true;
            default: return false;
        }
    }

    internal static bool TryResolveInput(
        DynamicValueProviderEffectFieldDescriptor[] inputs,
        Dictionary<string, object> parameters,
        string key,
        out ValueProviderFieldPayload payload,
        out bool unconnected,
        out ValueProviderFieldPayload errorOrInactive)
    {
        if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, key, out var desc))
        {
            if (ValueProviderFieldPayloadHelper.IsFailed(desc.Payload))
            {
                payload = default;
                unconnected = false;
                errorOrInactive = desc.Payload;
                return false;
            }
            if (ValueProviderFieldPayloadHelper.IsInactive(desc.Payload, out var inactive))
            {
                if (inactive.Reason == DynamicValueProviderInactiveReason.Unconnected)
                {
                    payload = desc.Payload;
                    unconnected = true;
                    errorOrInactive = default;
                    return false;
                }
                payload = default;
                unconnected = false;
                errorOrInactive = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive);
                return false;
            }
            payload = desc.Payload;
            unconnected = false;
            errorOrInactive = default;
            return true;
        }
        if (parameters.TryGetValue(key, out var fallback) && fallback is not null)
        {
            payload = ValueProviderFieldPayloadHelper.FromObject(fallback is Func<object> fn ? fn() : fallback);
            unconnected = false;
            errorOrInactive = default;
            return true;
        }
        payload = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected);
        unconnected = true;
        errorOrInactive = default;
        return false;
    }

    internal static string OutputKey(EffectExecutionContext context) =>
        context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
}

public abstract class CollectionValueEffectBase : IFullDynamicValueProviderEffect
{
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public string Name { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public abstract string TypeName { get; }
    public string? BindedEffectProvidingSystemID { get; set; }
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public bool IsReorderable => false;
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();

    protected CollectionValueEffectBase(string name) => Name = name;

    public abstract IEffect WithParameters(Dictionary<string, object> parameters);
    public void Initialize() { }
    public abstract DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs);
}

#region ArrayGet

public sealed class ArrayGetEffect : CollectionValueEffectBase
{
    public ArrayGetEffect() : base("ArrayGet") { }
    public override string TypeName => "ArrayGet";
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new ArrayGetEffect { Parameters = parameters ?? new() };

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = CollectionTypeResolutionHelper.OutputKey(context);
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Any);

        if (!CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArrayGetProvider.ArrayKey, out var arrayPayload, out var arrayUnconnected, out var arrayErr))
            return [new(outKey, outType, arrayUnconnected ? ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected) : arrayErr)];

        int index = 0;
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArrayGetProvider.IndexKey, out var indexPayload, out var indexUnconnected, out var indexErr))
        {
            if (!CollectionTypeResolutionHelper.TryReadInt(ValueProviderFieldPayloadHelper.ToObject(indexPayload), out index))
                return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new FormatException("ArrayGet requires an integer Index.")))];
        }
        else if (!indexUnconnected)
            return [new(outKey, outType, indexErr)];

        var inactiveFallback = DynamicValueProviderInactiveReason.NullOutput;
        if (ValueProviderFieldPayloadHelper.TryGetArrayElement(arrayPayload, index, out var element))
        {
            if (!ValueProviderFieldPayloadHelper.IsInactive(element, out var elemInactive))
                return [new(outKey, outType, element)];
            inactiveFallback = elemInactive.Reason;
        }

        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArrayGetProvider.DefaultValueKey, out var defaultPayload, out var defUnconnected, out var defErr))
        {
            bool isEmptyStringPlaceholder = defaultPayload.Value is string { Length: 0 }
                && outType != EffectArgumentFieldType.Any
                && !outType.HasFlag(EffectArgumentFieldType.String);
            if (!isEmptyStringPlaceholder)
                return [new(outKey, outType, defaultPayload)];
        }
        else if (!defUnconnected)
            return [new(outKey, outType, defErr)];

        return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(inactiveFallback))];
    }
}

public sealed class ArrayGetProvider : EffectProviderBase
{
    public const string ArrayKey = "Array";
    public const string IndexKey = "Index";
    public const string DefaultValueKey = "DefaultValue";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public ArrayGetProvider() => Name = "ArrayGet";
    public override string TypeName => "ArrayGet";
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [ArrayKey] = Field(ArrayKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.Array | EffectArgumentFieldType.Mandatory, ""),
            [DefaultValueKey] = Field(DefaultValueKey, EffectArgumentFieldType.Any, ""),
        };

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(IndexKey, EffectArgumentFieldType.Integer, "0"),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Any, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];

    public override EffectArgumentFieldType ResolveFieldType(string fieldId, bool isInput, EffectFieldTypeContext context)
    {
        if (isInput) return base.ResolveFieldType(fieldId, true, context);
        return CollectionTypeResolutionHelper.ResolveElementOutput(context, ArrayKey, DefaultValueKey);
    }
}

#endregion

#region ArraySet

public sealed class ArraySetEffect : CollectionValueEffectBase
{
    public ArraySetEffect() : base("ArraySet") { }
    public override string TypeName => "ArraySet";
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new ArraySetEffect { Parameters = parameters ?? new() };

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = CollectionTypeResolutionHelper.OutputKey(context);
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Array);

        if (!CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArraySetProvider.ArrayKey, out var arrayPayload, out var arrayUnconnected, out var arrayErr))
        {
            if (!arrayUnconnected) return [new(outKey, outType, arrayErr)];
            arrayPayload = Array.Empty<ValueProviderFieldPayload>();
        }

        int index = 0;
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArraySetProvider.IndexKey, out var indexPayload, out var indexUnconnected, out var indexErr))
        {
            if (!CollectionTypeResolutionHelper.TryReadInt(ValueProviderFieldPayloadHelper.ToObject(indexPayload), out index))
                return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new FormatException("ArraySet requires an integer Index.")))];
        }
        else if (!indexUnconnected)
            return [new(outKey, outType, indexErr)];

        if (index < 0)
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new ArgumentOutOfRangeException(ArraySetProvider.IndexKey, index, "Array index must be non-negative.")))];

        if (!CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArraySetProvider.ValueKey, out var valuePayload, out var valueUnconnected, out var valueErr))
        {
            if (!valueUnconnected) return [new(outKey, outType, valueErr)];
            valuePayload = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput);
        }

        if (ValueProviderFieldPayloadHelper.IsReadOnlyArray(arrayPayload, out _))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new NotSupportedException("Cannot modify a read-only dynamic array provider (Func<int, ValueProviderFieldPayload>).")))];

        var updated = ValueProviderFieldPayloadHelper.SetArrayElement(arrayPayload, index, valuePayload);
        return [new(outKey, outType, updated)];
    }
}

public sealed class ArraySetProvider : EffectProviderBase
{
    public const string ArrayKey = "Array";
    public const string IndexKey = "Index";
    public const string ValueKey = "Value";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public ArraySetProvider() => Name = "ArraySet";
    public override string TypeName => "ArraySet";
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [ArrayKey] = Field(ArrayKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.Array, ""),
            [ValueKey] = Field(ValueKey, EffectArgumentFieldType.Any, ""),
        };

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(IndexKey, EffectArgumentFieldType.Integer, "0"),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.Array, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];

    public override EffectArgumentFieldType ResolveFieldType(string fieldId, bool isInput, EffectFieldTypeContext context)
    {
        if (isInput) return base.ResolveFieldType(fieldId, true, context);
        return CollectionTypeResolutionHelper.ResolveCollectionOutput(
            EffectArgumentFieldType.Array, context, ArrayKey, [ValueKey]);
    }
}

#endregion

#region ArrayAppend

public sealed class ArrayAppendEffect : CollectionValueEffectBase
{
    public ArrayAppendEffect() : base("ArrayAppend") { }
    public override string TypeName => "ArrayAppend";
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new ArrayAppendEffect { Parameters = parameters ?? new() };

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = CollectionTypeResolutionHelper.OutputKey(context);
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Array);

        ValueProviderFieldPayload? baseArray = null;
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArrayAppendProvider.ArrayKey, out var arrayPayload, out var arrayUnconnected, out var arrayErr))
            baseArray = arrayPayload;
        else if (!arrayUnconnected)
            return [new(outKey, outType, arrayErr)];

        bool flatten = false;
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, ArrayAppendProvider.FlattenKey, out var flattenPayload, out var flattenUnconnected, out var flattenErr))
            CollectionTypeResolutionHelper.TryReadBool(ValueProviderFieldPayloadHelper.ToObject(flattenPayload), out flatten);
        else if (!flattenUnconnected)
            return [new(outKey, outType, flattenErr)];

        if (baseArray is { } existingBase && ValueProviderFieldPayloadHelper.IsReadOnlyArray(existingBase, out _))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new NotSupportedException("Cannot append to a read-only dynamic array provider (Func<int, ValueProviderFieldPayload>).")))];

        var items = new List<ValueProviderFieldPayload>(ArrayAppendProvider.ItemKeys.Length);
        foreach (var itemKey in ArrayAppendProvider.ItemKeys)
        {
            if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, itemKey, out var itemPayload, out var itemUnconnected, out var itemErr))
            {
                if (flatten && ValueProviderFieldPayloadHelper.IsReadOnlyArray(itemPayload, out _))
                    return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new NotSupportedException("Cannot flatten a read-only dynamic array provider (Func<int, ValueProviderFieldPayload>) into an array.")))];
                items.Add(itemPayload);
            }
            else if (!itemUnconnected)
            {
                if (ValueProviderFieldPayloadHelper.IsFailed(itemErr))
                    return [new(outKey, outType, itemErr)];
            }
        }

        var result = ValueProviderFieldPayloadHelper.AppendToArray(baseArray, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items), flatten);
        return [new(outKey, outType, result)];
    }
}

public sealed class ArrayAppendProvider : EffectProviderBase
{
    public const string ArrayKey = "Array";
    public const string FlattenKey = "Flatten";
    public static readonly string[] ItemKeys = ["Item0", "Item1", "Item2", "Item3"];

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public ArrayAppendProvider() => Name = "ArrayAppend";
    public override string TypeName => "ArrayAppend";
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields()
    {
        var dict = new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [ArrayKey] = Field(ArrayKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.Array, ""),
        };
        foreach (var key in ItemKeys)
            dict[key] = Field(key, EffectArgumentFieldType.Any, "");
        return dict;
    }

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(FlattenKey, EffectArgumentFieldType.Boolean, "false"),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.Array, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];

    public override EffectArgumentFieldType ResolveFieldType(string fieldId, bool isInput, EffectFieldTypeContext context)
    {
        if (isInput) return base.ResolveFieldType(fieldId, true, context);
        bool flatten = CollectionTypeResolutionHelper.TryReadBool(context.Parameters.GetValueOrDefault(FlattenKey), out var f) && f;
        return CollectionTypeResolutionHelper.ResolveCollectionOutput(
            EffectArgumentFieldType.Array, context, ArrayKey, ItemKeys, flatten);
    }
}

#endregion

#region DictionaryGet

public sealed class DictionaryGetEffect : CollectionValueEffectBase
{
    public DictionaryGetEffect() : base("DictionaryGet") { }
    public override string TypeName => "DictionaryGet";
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new DictionaryGetEffect { Parameters = parameters ?? new() };

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = CollectionTypeResolutionHelper.OutputKey(context);
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Any);

        if (!CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, DictionaryGetProvider.DictionaryKey, out var dictPayload, out var dictUnconnected, out var dictErr))
            return [new(outKey, outType, dictUnconnected ? ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.Unconnected) : dictErr)];

        string key = string.Empty;
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, DictionaryGetProvider.KeyName, out var keyPayload, out var keyUnconnected, out var keyErr))
            key = ValueProviderFieldPayloadHelper.ToObject(keyPayload)?.ToString() ?? string.Empty;
        else if (!keyUnconnected)
            return [new(outKey, outType, keyErr)];

        if (ValueProviderFieldPayloadHelper.TryGetDictionaryValue(dictPayload, key, out var value)
            && !ValueProviderFieldPayloadHelper.IsInactive(value))
        {
            return [new(outKey, outType, value)];
        }

        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, DictionaryGetProvider.DefaultValueKey, out var defaultPayload, out var defUnconnected, out var defErr))
            return [new(outKey, outType, defaultPayload)];
        if (!defUnconnected)
            return [new(outKey, outType, defErr)];

        return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput))];
    }
}

public sealed class DictionaryGetProvider : EffectProviderBase
{
    public const string DictionaryKey = "Dictionary";
    public const string KeyName = "Key";
    public const string DefaultValueKey = "DefaultValue";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public DictionaryGetProvider() => Name = "DictionaryGet";
    public override string TypeName => "DictionaryGet";
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [DictionaryKey] = Field(DictionaryKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary | EffectArgumentFieldType.Mandatory, ""),
            [DefaultValueKey] = Field(DefaultValueKey, EffectArgumentFieldType.Any, ""),
        };

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(KeyName, EffectArgumentFieldType.String, ""),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Any, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];

    public override EffectArgumentFieldType ResolveFieldType(string fieldId, bool isInput, EffectFieldTypeContext context)
    {
        if (isInput) return base.ResolveFieldType(fieldId, true, context);
        return CollectionTypeResolutionHelper.ResolveElementOutput(context, DictionaryKey, DefaultValueKey);
    }
}

#endregion

#region DictionarySet

public sealed class DictionarySetEffect : CollectionValueEffectBase
{
    public DictionarySetEffect() : base("DictionarySet") { }
    public override string TypeName => "DictionarySet";
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new DictionarySetEffect { Parameters = parameters ?? new() };

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = CollectionTypeResolutionHelper.OutputKey(context);
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.StringDictionary);

        if (!CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, DictionarySetProvider.DictionaryKey, out var dictPayload, out var dictUnconnected, out var dictErr))
        {
            if (!dictUnconnected) return [new(outKey, outType, dictErr)];
            dictPayload = new Dictionary<string, ValueProviderFieldPayload>(StringComparer.Ordinal);
        }

        string key = string.Empty;
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, DictionarySetProvider.KeyName, out var keyPayload, out var keyUnconnected, out var keyErr))
            key = ValueProviderFieldPayloadHelper.ToObject(keyPayload)?.ToString() ?? string.Empty;
        else if (!keyUnconnected)
            return [new(outKey, outType, keyErr)];

        if (!CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, DictionarySetProvider.ValueKey, out var valuePayload, out var valueUnconnected, out var valueErr))
        {
            if (!valueUnconnected) return [new(outKey, outType, valueErr)];
            valuePayload = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.NullOutput);
        }

        if (ValueProviderFieldPayloadHelper.IsReadOnlyDictionary(dictPayload, out _))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new NotSupportedException("Cannot modify a read-only dynamic string dictionary provider (Func<string, ValueProviderFieldPayload>).")))];

        var updated = ValueProviderFieldPayloadHelper.SetDictionaryValue(dictPayload, key, valuePayload);
        return [new(outKey, outType, updated)];
    }
}

public sealed class DictionarySetProvider : EffectProviderBase
{
    public const string DictionaryKey = "Dictionary";
    public const string KeyName = "Key";
    public const string ValueKey = "Value";

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public DictionarySetProvider() => Name = "DictionarySet";
    public override string TypeName => "DictionarySet";
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [DictionaryKey] = Field(DictionaryKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary, ""),
            [ValueKey] = Field(ValueKey, EffectArgumentFieldType.Any, ""),
        };

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(KeyName, EffectArgumentFieldType.String, ""),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];

    public override EffectArgumentFieldType ResolveFieldType(string fieldId, bool isInput, EffectFieldTypeContext context)
    {
        if (isInput) return base.ResolveFieldType(fieldId, true, context);
        return CollectionTypeResolutionHelper.ResolveCollectionOutput(
            EffectArgumentFieldType.StringDictionary, context, DictionaryKey, [ValueKey]);
    }
}

#endregion

#region DictionaryAppend

public sealed class DictionaryAppendEffect : CollectionValueEffectBase
{
    public DictionaryAppendEffect() : base("DictionaryAppend") { }
    public override string TypeName => "DictionaryAppend";
    public override IEffect WithParameters(Dictionary<string, object> parameters) => new DictionaryAppendEffect { Parameters = parameters ?? new() };

    public override DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        string outKey = CollectionTypeResolutionHelper.OutputKey(context);
        var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.StringDictionary);

        ValueProviderFieldPayload? baseDict = null;
        if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, DictionaryAppendProvider.DictionaryKey, out var dictPayload, out var dictUnconnected, out var dictErr))
            baseDict = dictPayload;
        else if (!dictUnconnected)
            return [new(outKey, outType, dictErr)];

        if (baseDict is { } existingBase && ValueProviderFieldPayloadHelper.IsReadOnlyDictionary(existingBase, out _))
            return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(new NotSupportedException("Cannot append to a read-only dynamic string dictionary provider (Func<string, ValueProviderFieldPayload>).")))];

        var entries = new List<(string Key, ValueProviderFieldPayload Value)>(DictionaryAppendProvider.ValueKeys.Length);
        for (int i = 0; i < DictionaryAppendProvider.ValueKeys.Length; i++)
        {
            var keyField = DictionaryAppendProvider.KeyFields[i];
            var valueKey = DictionaryAppendProvider.ValueKeys[i];

            string entryKey = keyField;
            if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, keyField, out var kPayload, out var kUnconnected, out var kErr))
                entryKey = ValueProviderFieldPayloadHelper.ToObject(kPayload)?.ToString() ?? string.Empty;
            else if (!kUnconnected)
            {
                if (ValueProviderFieldPayloadHelper.IsFailed(kErr))
                    return [new(outKey, outType, kErr)];
            }

            if (CollectionTypeResolutionHelper.TryResolveInput(inputs, Parameters, valueKey, out var vPayload, out var vUnconnected, out var vErr))
            {
                entries.Add((entryKey, vPayload));
            }
            else if (!vUnconnected)
            {
                if (ValueProviderFieldPayloadHelper.IsFailed(vErr))
                    return [new(outKey, outType, vErr)];
            }
        }

        var result = ValueProviderFieldPayloadHelper.AppendToDictionary(baseDict, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entries));
        return [new(outKey, outType, result)];
    }
}

public sealed class DictionaryAppendProvider : EffectProviderBase
{
    public const string DictionaryKey = "Dictionary";
    public static readonly string[] KeyFields = ["Key0", "Key1", "Key2", "Key3"];
    public static readonly string[] ValueKeys = ["Value0", "Value1", "Value2", "Value3"];

    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public DictionaryAppendProvider() => Name = "DictionaryAppend";
    public override string TypeName => "DictionaryAppend";
    public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields()
    {
        var dict = new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [DictionaryKey] = Field(DictionaryKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary, ""),
        };
        foreach (var key in ValueKeys)
            dict[key] = Field(key, EffectArgumentFieldType.Any, "");
        return dict;
    }

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
        KeyFields.Select(k => Field(k, EffectArgumentFieldType.String, k)).ToArray();

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary, ""));

    protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];

    public override EffectArgumentFieldType ResolveFieldType(string fieldId, bool isInput, EffectFieldTypeContext context)
    {
        if (isInput) return base.ResolveFieldType(fieldId, true, context);
        return CollectionTypeResolutionHelper.ResolveCollectionOutput(
            EffectArgumentFieldType.StringDictionary, context, DictionaryKey, ValueKeys);
    }
}

#endregion
