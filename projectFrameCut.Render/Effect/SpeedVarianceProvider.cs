using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;

namespace projectFrameCut.Render.Effect
{
    public sealed class ReverseSpeedVarianceProviderEffectProvider : EffectProviderBase
    {
        public ReverseSpeedVarianceProviderEffectProvider() => Name = "Reverse";
        public override string TypeName => "ReverseSpeedVarianceProvider";
        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public override EffectType TypeOfEffect => EffectType.SpeedVarianceProvider;
        public override EffectTarget Target => EffectTarget.SpeedVariance;
        public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.SpeedVariance];
        public override bool IsDeterministic => true;
        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields()
            => new Dictionary<string, EffectArgumentFieldDescriptor>
            {
                [CustomSpeedVarianceProvider.UpstreamKey] = Field(CustomSpeedVarianceProvider.UpstreamKey, EffectArgumentFieldType.SpeedVariance | EffectArgumentFieldType.NotVisibleInEffectPanel, ""),
            };
        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
        protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];
    }

    /// <summary>
    /// The Render-side provider of the ClassicSpeedVarianceProvider.
    /// </summary>
    public class ClassicSpeedVarianceProviderEffectProvider : EffectProviderBase
    {
        public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.SpeedVariance];

        public override bool IsDeterministic => true;

        public ClassicSpeedVarianceProviderEffectProvider()
        {
            Name = "Classic Speed";
            SetField("Ratio", 1f);
        }

        public override string TypeName => "ClassicSpeedVarianceProvider";

        public override EffectType TypeOfEffect => EffectType.SpeedVarianceProvider;

        public override EffectTarget Target => EffectTarget.SpeedVariance;

        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
            new Dictionary<string, EffectArgumentFieldDescriptor>
            {
                [CustomSpeedVarianceProvider.UpstreamKey] = Field(CustomSpeedVarianceProvider.UpstreamKey, EffectArgumentFieldType.SpeedVariance | EffectArgumentFieldType.NotVisibleInEffectPanel, ""),
            };

        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields()
        {
            return
            [
                Field("Ratio", EffectArgumentFieldType.Numeric | EffectArgumentFieldType.CannotBeDynamic, "1", min: "0.05", max: "8")
            ];
        }

        protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];


    }
}
