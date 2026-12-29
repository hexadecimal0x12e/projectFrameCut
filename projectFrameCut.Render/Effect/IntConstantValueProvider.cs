using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect
{
    /// <summary>
    /// A value provider effect that exposes a constant integer value (<c>Value</c>).
    /// Implements <see cref="IFullDynamicValueProviderEffect"/>; wrap with
    /// <see cref="FullDynamicToStaticValueProviderWrapper"/> for the <c>StaticOrHalfDynamic</c> pipeline.
    /// </summary>
    public class IntConstantValueProviderEffect : IFullDynamicValueProviderEffect
    {
        public bool IsDeterministic => true;
        public bool IsFrameIndependent => true;

        public bool Enabled { get; set; } = true;
        public int Index { get; set; }
        public string Name { get; set; } = "Int Constant";
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string TypeName { get; set; } = "IntConstant";
        public string? BindedEffectProvidingSystemID { get; set; }
        public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
        public bool IsReorderable => false;
        public int RelativeWidth { get; set; }
        public int RelativeHeight { get; set; }

        /// <summary>
        /// The constant integer value to provide.
        /// </summary>
        public int Value { get; set; }

        public Dictionary<string, object> Parameters { get; set; } = new();

        public static IEffect FromParametersDictionary(string typeName, Dictionary<string, object> parameters)
        {
            return new IntConstantValueProviderEffect
            {
                TypeName = typeName,
                Parameters = parameters ?? new Dictionary<string, object>(),
                Value = ResolveInt(parameters, "Value"),
                Name = typeName,
            };
        }

        public IEffect WithParameters(Dictionary<string, object> parameters) => FromParametersDictionary(TypeName, parameters);

        public void Initialize() { }

        public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string outKey = context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
            if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Value", out var input))
            {
                if (ValueProviderFieldPayloadHelper.IsFailed(input.Payload, out var failed))
                    return [new(outKey, EffectArgumentFieldType.Integer, failed)];
                if (ValueProviderFieldPayloadHelper.IsInactive(input.Payload, out var inactive))
                {
                    if (inactive.Reason == DynamicValueProviderInactiveReason.Unconnected)
                        return [new(outKey, EffectArgumentFieldType.Integer, ResolveInt(Parameters, "Value"))];
                    return [new(outKey, EffectArgumentFieldType.Integer, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive))];
                }
                int val = EffectParamConvert.TryConvertToInt(ValueProviderFieldPayloadHelper.ToObject(input.Payload), out var parsed) ? parsed : 0;
                return [new(outKey, EffectArgumentFieldType.Integer, val)];
            }
            return [new(outKey, EffectArgumentFieldType.Integer, ResolveInt(Parameters, "Value"))];
        }

        private static int ResolveInt(Dictionary<string, object>? parameters, string key)
        {
            if (parameters is not null && parameters.TryGetValue(key, out var raw) && raw is not null)
            {
                if (raw is Func<object> func) raw = func();
                if (EffectParamConvert.TryConvertToInt(raw, out var v)) return v;
            }
            return 0;
        }
    }

    /// <summary>
    /// The Render-side provider of the constant integer value source (<c>IntConstant</c>).
    /// </summary>
    public class IntConstantValueProviderProvider : EffectProviderBase
    {
        public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;

        public override bool IsDeterministic => true;
        public override bool IsFrameIndependent => true;

        public IntConstantValueProviderProvider()
        {
            Name = "Int Constant";
            SetField("Value", 0);
        }

        public override string TypeName => "IntConstant";

        public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;

        public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;

        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields()
        {
            return new Dictionary<string, EffectArgumentFieldDescriptor>();
        }

        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
            SingleOutput(new EffectArgumentFieldDescriptor
            {
                Id = OutputAnchorKey,
                TypeName = "int",
                FromPlugin = FromPlugin,
                FieldType = EffectArgumentFieldType.Integer,
                DefaultValue = "0",
            });

        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields()
        {
            return
            [
                Field("Value", EffectArgumentFieldType.Integer | EffectArgumentFieldType.CannotBeDynamic, "0", remarks: "The constant integer to provide."),
            ];
        }

        protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];
    }
}
