using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

internal static class FullDynamicEffectFactories
{
    public static IReadOnlyDictionary<EffectImplementationKey, Func<IEffect>> Add(Dictionary<EffectImplementationKey, Func<IEffect>> factories)
    {
        string[] values = ["IntConstant", "IntOverlay", "SplitPictureChannels", "IntArithmeticAdd", "IntArithmeticSubtract", "IntArithmeticMultiply",
            "IntArithmeticDivide", "ArrayGet", "ArraySet", "ArrayAppend", "DictionaryGet", "DictionarySet", "DictionaryAppend",
            "VideoFramesSource", "AudioSamplesSource",
            "RenderContextFramesSource", "RenderContextAudioSource",
            "ValueTypeConversionNode", "NumericComparisonNode", "EqualityComparisonNode",
            "AdvancedMath1", "AdvancedMath2", "AdvancedMath3", "LinearRangeFunctionNode", "MergePictureChannels", "CreatePictureFP16",
            "CreateHDRPictureFP16", "ReadPictureFP16Pixel", "WritePictureFP16Pixel", "PictureChannelAverage",
            "IfConditionNode", "IsUpstreamAvailableOrDefault", "ConditionComputeNode", "ConditionalLoopNode",
            "EffectVariableRead", "EffectVariableWrite"];
        foreach (string name in values)
        {
            var entry = factories.First(p => p.Key.TypeName == name);
            factories[new(name, EffectImplementType.FullDynamicValueProvider)] = () => name switch
            {
                "IntConstant" or "IntArithmeticAdd" or "IntArithmeticSubtract" or "IntArithmeticMultiply" or "IntArithmeticDivide"
                    or "ArrayGet" or "ArraySet" or "ArrayAppend" or "DictionaryGet" or "DictionarySet" or "DictionaryAppend"
                    or "VideoFramesSource" or "AudioSamplesSource"
                    or "RenderContextFramesSource" or "RenderContextAudioSource"
                    => entry.Value(),
                "IfConditionNode" => new FullDynamicSelectionEffect(entry.Value(), false),
                "IsUpstreamAvailableOrDefault" => new FullDynamicSelectionEffect(entry.Value(), true),
                "ConditionComputeNode" => new FullDynamicConditionEffect(entry.Value(), false),
                "ConditionalLoopNode" => new FullDynamicConditionEffect(entry.Value(), true),
                "EffectVariableRead" => new FullDynamicVariableEffect(entry.Value(), false),
                "EffectVariableWrite" => new FullDynamicVariableEffect(entry.Value(), true),
                "NumericComparisonNode" or "AdvancedMath1" or "AdvancedMath2" or "AdvancedMath3" => new FullDynamicValueEffect(entry.Value(), ["A", "B", "C"]),
                "LinearRangeFunctionNode" => new FullDynamicValueEffect(entry.Value(), ["Input"]),
                "EqualityComparisonNode" => new FullDynamicValueEffect(entry.Value(), ["A", "B"]),
                _ => new FullDynamicValueEffect(entry.Value()),
            };
            if (name is "IntConstant" or "IntArithmeticAdd" or "IntArithmeticSubtract" or "IntArithmeticMultiply" or "IntArithmeticDivide"
                or "ArrayGet" or "ArraySet" or "ArrayAppend" or "DictionaryGet" or "DictionarySet" or "DictionaryAppend")
            {
                var outputType = name switch
                {
                    "IntConstant" => EffectArgumentFieldType.Integer,
                    "ArrayGet" or "DictionaryGet" => EffectArgumentFieldType.Any,
                    "ArraySet" or "ArrayAppend" => EffectArgumentFieldType.Array,
                    "DictionarySet" or "DictionaryAppend" => EffectArgumentFieldType.StringDictionary,
                    _ => EffectArgumentFieldType.Numeric,
                };
                IReadOnlyDictionary<string, EffectArgumentFieldType>? wrapperInputTypes = name switch
                {
                    "ArrayGet" => new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                    {
                        [ArrayGetProvider.ArrayKey] = EffectArgumentFieldType.Any | EffectArgumentFieldType.Array,
                        [ArrayGetProvider.DefaultValueKey] = EffectArgumentFieldType.Any,
                    },
                    "DictionaryGet" => new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                    {
                        [DictionaryGetProvider.DictionaryKey] = EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary,
                        [DictionaryGetProvider.DefaultValueKey] = EffectArgumentFieldType.Any,
                    },
                    _ => null,
                };
                factories[new(name, EffectImplementType.StaticOrHalfDynamicValueProvider)] = () =>
                    new FullDynamicToStaticValueProviderWrapper(
                        (IFullDynamicValueProviderEffect)entry.Value(), outputType, "Value", wrapperInputTypes);
            }
        }
        return factories;
    }
}
