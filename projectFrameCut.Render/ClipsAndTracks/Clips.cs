using projectFrameCut.Drawing.Text;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Text;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Text.Json;
using System.Text.Json.Serialization;
using projectFrameCut.Render.Effect;

namespace projectFrameCut.Render.ClipsAndTracks
{

    public class SolidColorClip : IImmutableContentClip
    {
        public required Guid Id { get; init; }
        public required string Name { get; init; }
        public uint LayerIndex { get; init; } = 0;
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public float FrameTime { get; init; }
        public float SecondPerFrameRatio { get => 1; init { } }

        public string? filePath { get; } = null;
        public ClipMode ClipType => ClipMode.SolidColorClip;
        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;
        public bool IsFrameIndependent => true;

        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Picture;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public bool NeedFilePath => false;
        public Dictionary<string, object> ExtraData { get; set; }
        public bool ExtendToWholeDraft { get; set; }

        public string BindedSoundTrack { get; init; } = "";


        string? IClip.FilePath { get => null; set => throw new InvalidOperationException("Set path is not supported by this type of clip."); }

        public ushort R { get; set; }
        public ushort G { get; set; }
        public ushort B { get; set; }
        public float? A { get; set; }

        private static readonly IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> fields =
            new Dictionary<string, ClipArgumentFieldDescriptor>(ClipArgumentHandler.DefaultFields)
            {
                [nameof(R)] = ClipArgumentHandler.Field(nameof(R), c => (int)((SolidColorClip)c).R,
                    (c, v) => ((SolidColorClip)c).R = (ushort)Math.Clamp((int)v, 0, ushort.MaxValue)),
                [nameof(G)] = ClipArgumentHandler.Field(nameof(G), c => (int)((SolidColorClip)c).G,
                    (c, v) => ((SolidColorClip)c).G = (ushort)Math.Clamp((int)v, 0, ushort.MaxValue)),
                [nameof(B)] = ClipArgumentHandler.Field(nameof(B), c => (int)((SolidColorClip)c).B,
                    (c, v) => ((SolidColorClip)c).B = (ushort)Math.Clamp((int)v, 0, ushort.MaxValue)),
                [nameof(A)] = ClipArgumentHandler.Field(nameof(A), c => ((SolidColorClip)c).A ?? 1f,
                    (c, v) => ((SolidColorClip)c).A = Math.Clamp((float)v, 0, 1), EffectArgumentFieldType.Numeric, "1"),
                [nameof(UseFixedOutputSize)] = ClipArgumentHandler.Field(nameof(UseFixedOutputSize),
                    c => ((SolidColorClip)c).EffectiveUseFixedOutputSize, (c, v) => c.ExtraData["SolidColorUseFixedOutputSize"] = v,
                    EffectArgumentFieldType.Boolean, "True"),
                [nameof(OutputWidth)] = ClipArgumentHandler.Field(nameof(OutputWidth),
                    c => ((SolidColorClip)c).EffectiveOutputWidth, (c, v) => c.ExtraData["SolidColorOutputWidth"] = Math.Max(1, (int)v)),
                [nameof(OutputHeight)] = ClipArgumentHandler.Field(nameof(OutputHeight),
                    c => ((SolidColorClip)c).EffectiveOutputHeight, (c, v) => c.ExtraData["SolidColorOutputHeight"] = Math.Max(1, (int)v)),
            };

        [JsonIgnore] public IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields => fields;

        public bool UseFixedOutputSize { get; init; } = true;
        public int OutputWidth { get; init; } = 1920;
        public int OutputHeight { get; init; } = 1080;

        [JsonIgnore]
        public bool EffectiveUseFixedOutputSize => ResolveConfiguredBool("SolidColorUseFixedOutputSize", UseFixedOutputSize);

        [JsonIgnore]
        public int EffectiveOutputWidth => ResolveConfiguredInt("SolidColorOutputWidth", OutputWidth > 0 ? OutputWidth : targetWidth);

        [JsonIgnore]
        public int EffectiveOutputHeight => ResolveConfiguredInt("SolidColorOutputHeight", OutputHeight > 0 ? OutputHeight : targetHeight);

        [JsonIgnore]
        public bool ShouldUseFixedOutputSize => EffectiveUseFixedOutputSize && TargetWidth <= 0 && TargetHeight <= 0;

        public int targetWidth { get; init; } = 1920;
        public int targetHeight { get; init; } = 1080;
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }
        public IMixture? MixtureInstance { get; set; }
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        public IPicture GetContent(int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB)
        {
            IPicture result = targetPPB.Value switch
            {
                116 => PictureFP16.GenerateSolidColor(ShouldUseFixedOutputSize ? EffectiveOutputWidth : Math.Max(1, targetWidth), ShouldUseFixedOutputSize ? EffectiveOutputHeight : Math.Max(1, targetHeight), (Half)(R / 65535f), (Half)(G / 65535f), (Half)(B / 65535f), (Half?)A),
                16 => Picture16bpp.GenerateSolidColor(ShouldUseFixedOutputSize ? EffectiveOutputWidth : Math.Max(1, targetWidth), ShouldUseFixedOutputSize ? EffectiveOutputHeight : Math.Max(1, targetHeight), R, G, B, (Half?)A),
                8 => Picture8bpp.GenerateSolidColor(ShouldUseFixedOutputSize ? EffectiveOutputWidth : Math.Max(1, targetWidth), ShouldUseFixedOutputSize ? EffectiveOutputHeight : Math.Max(1, targetHeight), (byte)(R / 257), (byte)(G / 257), (byte)(B / 257), (Half?)A),
                _ => throw new NotSupportedException($"Unsupported target pixel mode {targetPPB}.")
            };
            result.CanBeDisposed = false;
            return result;
        }

        public IPicture GetFrameRelativeToStartPointOfSource(uint frameIndex)
            => PictureFP16.GenerateSolidColor(EffectiveOutputWidth, EffectiveOutputHeight, (Half)(R / 65535f), (Half)(G / 65535f), (Half)(B / 65535f), (Half?)A);

        public IClip CopyForFrame()
        {
            var copy = (SolidColorClip)ClipArgumentHandler.Copy(this);
            copy.ExtraData = ExtraData is null ? new() : new(ExtraData);
            return copy;
        }

        public SolidColorClip()
        {
           EffectHelper.ResolveClipEffects(this);

        }

        public void ReInit()
        {
            ClipInitializationFailure.Clear(this);
           EffectHelper.ResolveClipEffects(this);

        }

        public void Dispose()
        {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this);

        }

        public uint? GetClipLength() => Duration;


        public void ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ReInit();
        }

        private int ResolveConfiguredInt(string key, int fallback)
        {
            if (ExtraData != null && ExtraData.TryGetValue(key, out var raw) && raw is not null)
            {
                if (raw is int i)
                {
                    return Math.Max(1, i);
                }

                if (raw is long l)
                {
                    return Math.Max(1, (int)Math.Min(int.MaxValue, l));
                }

                if (raw is JsonElement je)
                {
                    if (je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var jn))
                    {
                        return Math.Max(1, jn);
                    }

                    if (je.ValueKind == JsonValueKind.String && int.TryParse(je.GetString(), out var js))
                    {
                        return Math.Max(1, js);
                    }
                }

                if (int.TryParse(raw.ToString(), out var parsed))
                {
                    return Math.Max(1, parsed);
                }
            }

            return Math.Max(1, fallback);
        }

        private bool ResolveConfiguredBool(string key, bool fallback)
        {
            if (ExtraData != null && ExtraData.TryGetValue(key, out var raw) && raw is not null)
            {
                if (raw is bool b)
                {
                    return b;
                }

                if (raw is JsonElement je)
                {
                    if (je.ValueKind == JsonValueKind.True) return true;
                    if (je.ValueKind == JsonValueKind.False) return false;
                    if (je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out var jb)) return jb;
                }

                if (bool.TryParse(raw.ToString(), out var parsed))
                {
                    return parsed;
                }
            }

            return fallback;
        }

    }

    public class MarkingClip : IClip
    {
        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;

        public virtual ClipMode ClipType => ClipMode.MarkingClip;

        public Guid Id { get; init; }
        public string Name { get; init; }
        public string BindedSoundTrack { get; init; }
        public uint LayerIndex { get; init; }
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public virtual uint? SourceFrameCount => null;
        public float FrameTime { get; init; }
        public float SecondPerFrameRatio { get => 1; init { } }
        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Picture;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public string? FilePath { get; set; }
        public Dictionary<string, object> ExtraData { get; set; }
        public bool ExtendToWholeDraft { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public virtual bool ContributesToTimelineDuration => false;


        public bool NeedFilePath => false;

        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }
        public IMixture? MixtureInstance { get; set; }
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        public string? MarkData;
        public Guid MarkID;

        public virtual void Dispose()
        {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this);
        }

        public uint? GetClipLength() => null;

        public IPicture GetFrameRelativeToStartPointOfSource(uint frameIndex)
        {
            throw new NotImplementedException();
        }


        public void ReInit()
        {
        }

        public virtual void ReInit(IPicture.PicturePixelMode targetPPB)
        {
            throw new NotImplementedException();
        }

        public virtual IPicture GetFrameRelativeToStartPointOfSource(uint frameIndex, int requiredWidth, int requiredHeight, IPicture.PicturePixelMode targetPPB)
        {
            throw new NotImplementedException();
        }
    }

}
