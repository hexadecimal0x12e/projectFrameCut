using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.Sources;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.ClipsAndTracks
{
    public static class SoundTrackMetadata
    {
        public const string SourceClipIdKey = "SourceClipId";
        public const string GeneratedFromVideoKey = "GeneratedFromVideo";
        public const string EnabledKey = "Enabled";
        public const string VolumeKey = "Volume";

        internal static ClipArgumentFieldDescriptor VolumeArgument => ClipArgumentHandler.Field(VolumeKey,
            clip => ReadVolume(clip.ExtraData), (clip, value) => clip.ExtraData[VolumeKey] = (float)value,
            EffectArgumentFieldType.Numeric, "1", "General_Audio_Volume");
        public const string DetachedKey = "AudioDetached";
        public const string ProbeSourceKey = "AudioProbeSource";
        public const string ProbeHasStreamKey = "AudioProbeHasStream";

        public static bool ReadBool(IReadOnlyDictionary<string, object>? data, string key, bool fallback = false)
        {
            if (data is null || !data.TryGetValue(key, out var value) || value is null) return fallback;
            if (value is bool result) return result;
            if (value is JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.True) return true;
                if (element.ValueKind == JsonValueKind.False) return false;
                if (element.ValueKind == JsonValueKind.String && bool.TryParse(element.GetString(), out result)) return result;
            }
            return bool.TryParse(value.ToString(), out result) ? result : fallback;
        }

        public static float ReadVolume(IReadOnlyDictionary<string, object>? data, float fallback = 1f)
        {
            if (data is null || !data.TryGetValue(VolumeKey, out var value) || value is null) return fallback;
            if (value is double doubleValue) return (float)doubleValue;
            if (value is float floatValue) return floatValue;
            if (value is JsonElement element && element.TryGetDouble(out var jsonValue)) return (float)jsonValue;
            return float.TryParse(value.ToString(), System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : fallback;
        }

        public static Guid? ReadSourceClipId(IReadOnlyDictionary<string, object>? data)
        {
            if (data is null || !data.TryGetValue(SourceClipIdKey, out var value) || value is null) return null;
            if (value is JsonElement element && element.ValueKind == JsonValueKind.String)
                return Guid.TryParse(element.GetString(), out var jsonGuid) ? jsonGuid : null;
            return Guid.TryParse(value.ToString(), out var guid) ? guid : null;
        }

        private static float ReadRatio(IClip clip)
        {
            var value = clip.GetType().GetProperty("SecondPerFrameRatio")?.GetValue(clip);
            if (value is float ratio && ratio > 0) return ratio;
            if (value is double doubleRatio && doubleRatio > 0) return (float)doubleRatio;
            return 1f;
        }

        public static NormalSoundTrack CreateLegacyTrack(IClip clip)
        {
            var data = clip.ExtraData is null
                ? new Dictionary<string, object>()
                : new Dictionary<string, object>(clip.ExtraData);
            data[SourceClipIdKey] = clip.Id.ToString("D");
            if (clip is TtsClip tts)
            {
                data[TtsClip.SourceKey] = tts.SourceId;
                if (!string.IsNullOrWhiteSpace(tts.EffectiveTimbreIdentifier))
                    data[TtsClip.TimbreKey] = tts.EffectiveTimbreIdentifier;
                if (!string.IsNullOrWhiteSpace(tts.ProviderPlugin))
                    data[TtsClip.PluginKey] = tts.ProviderPlugin;
            }
            if (clip is VirtualSourceAudioClip virtualAudio) VirtualSourceAudioClip.WriteMetadata(data, virtualAudio);
            data[GeneratedFromVideoKey] = clip.ClipType == ClipMode.VideoClip;
            data[EnabledKey] = ReadBool(data, EnabledKey, true);
            data[VolumeKey] = ReadVolume(data);
            return new NormalSoundTrack
            {
                Id = string.IsNullOrWhiteSpace(clip.BindedSoundTrack) ? $"legacy-audio-{clip.Id:N}" : clip.BindedSoundTrack,
                Name = $"{clip.Name}'s Audio",
                LayerIndex = clip.LayerIndex,
                SubLayerIndex = clip.SubLayerIndex,
                StartFrame = clip.StartFrame,
                RelativeStartFrame = clip.RelativeStartFrame,
                Duration = clip.Duration,
                Ratio = ReadRatio(clip),
                Volume = ReadVolume(data),
                FilePath = clip.FilePath,
                Effects = clip.Effects,
                EffectProviders = clip.ClipType == ClipMode.AudioClip ? clip.EffectProviders : null,
                ExtraData = data
            };
        }

        public static void ReInit(ISoundTrack track)
        {
            ReleaseEffects(track);
            ClipInitializationFailure.Clear(track.ExtraData);
            try { track.ReInit(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                track.ExtraData ??= new();
                ClipInitializationFailure.Mark(track.ExtraData,
                    ex is FileNotFoundException or DirectoryNotFoundException ? "SourceNotFound" : "Initialization", ex);
                Log(ex, $"Initialize soundtrack {track.Id}; using silence", nameof(SoundTrackMetadata));
            }
            if (IsSourceUnavailable(track.ExtraData)) return;
            if (track.ExtraData?.ContainsKey(TtsClip.TimbreKey) == true || track.ExtraData?.ContainsKey(TtsClip.SourceKey) == true) return;
            var clip = new SoundTrackToClipWrapper
            {
                Id = Guid.TryParse(track.Id, out var id) ? id : ReadSourceClipId(track.ExtraData) ?? Guid.NewGuid(),
                Name = track.Name, LayerIndex = track.LayerIndex, SubLayerIndex = track.SubLayerIndex,
                StartFrame = track.StartFrame, Duration = track.Duration, RelativeStartFrame = track.RelativeStartFrame,
                ExtraData = track.ExtraData,
                SoundTrack = track,
                Effects = track.Effects,
                EffectProviders = track.EffectProviders
            };
            try
            {
                track.EffectsInstances = EffectHelper.GetClipEffectsInstances(clip, syncClipState: false);
                clip.EffectsInstances = track.EffectsInstances;
                track.EffectStagePlan = clip.EffectStagePlan;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 一个音轨的 Effect 配置不合规不应阻止整个项目初始化，降级为无 Effect 音轨。
                track.ExtraData ??= new();
                ClipInitializationFailure.Mark(track.ExtraData, "ResolveEffect", ex);
                EffectHelper.ReleaseClipEffects(clip);
                track.EffectsInstances = [];
                track.EffectStagePlan = null;
                Log(ex, $"Initialize effects for soundtrack {track.Id}; ignoring effects", nameof(SoundTrackMetadata));
            }
            if (track is NormalSoundTrack normal) normal.OwnerClip = clip;
        }

        internal static bool IsSourceUnavailable(Dictionary<string, object>? data)
            => ClipInitializationFailure.GetStage(data) is "SourceNotFound" or "SourceReading" or "SourceNotMatch" or "ExternalSourceUnavailable";

        internal static IClip? FindOwner(ISoundTrack track, IEnumerable<IClip> clips)
            => clips.FirstOrDefault(c => c.BindedSoundTrack == track.Id || c.Id.ToString() == track.Id)
                ?? clips.FirstOrDefault(c => c.Id == ReadSourceClipId(track.ExtraData) && !ReadBool(c.ExtraData, DetachedKey));

        public static void ReleaseEffects(ISoundTrack track)
        {
            if (track is NormalSoundTrack { OwnerClip: { } owner })
            {
                (owner.MixtureInstance as IDisposable)?.Dispose();
                owner.MixtureInstance = null;
            }
            if (track is NormalSoundTrack ownerTrack) ownerTrack.OwnerClip = null;
            (track.EffectStagePlan?.Owner.SpeedVarianceProviderInstance as IDisposable)?.Dispose();
            track.EffectStagePlan?.Dispose();
            track.EffectStagePlan = null;
            foreach (var effect in (track.EffectsInstances ?? []).OfType<IDisposable>().Distinct(ReferenceEqualityComparer.Instance))
                ((IDisposable)effect).Dispose();
            track.EffectsInstances = null;
        }

        public static void AddMissingLegacyTracks(IEnumerable<IClip> clips, ICollection<ISoundTrack> tracks, Action<string>? log = null,
            bool initialize = true, CancellationToken cancellationToken = default)
            => AddMissingLegacyTracks(null, clips, tracks, log, initialize, cancellationToken);

        public static void AddMissingLegacyTracks(DraftStructureJSON? draft, IEnumerable<IClip> clips, ICollection<ISoundTrack> tracks,
            Action<string>? log = null, bool initialize = true, CancellationToken cancellationToken = default)
        {
            var mutedTracks = draft?.MutedTracks is { Count: > 0 }
                ? draft.SoundTracks?.Where(t => draft.IsTrackMuted(t.LayerIndex)).ToArray() : null;
            foreach (var clip in clips.Where(c => c.ClipType is ClipMode.AudioClip or ClipMode.VideoClip))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (draft?.IsTrackMuted(clip.LayerIndex) == true
                    || mutedTracks?.Any(t => (!string.IsNullOrWhiteSpace(clip.BindedSoundTrack) && t.Id == clip.BindedSoundTrack)
                        || ReadSourceClipId(t.MetaData) == clip.Id) == true)
                    continue;
                if (EmptyVideoSource.IsPath(clip.FilePath)) continue;
                if (EmptyAudioSource.IsPath(clip.FilePath) && clip.ClipType != ClipMode.AudioClip) continue;
                if (ReadBool(clip.ExtraData, DetachedKey)) continue;
                if (clip.ExtraData?.ContainsKey(ProbeHasStreamKey) == true
                    && !ReadBool(clip.ExtraData, ProbeHasStreamKey)) continue;
                if ((!string.IsNullOrWhiteSpace(clip.BindedSoundTrack) && tracks.Any(t => t.Id == clip.BindedSoundTrack))
                    || tracks.Any(t => ReadSourceClipId(t.ExtraData) == clip.Id))
                    continue;

                ISoundTrack track;
                if (clip is ReferencePartClip reference && ProjectReferencePart.Read(clip.ExtraData) is { } part)
                {
                    var dto = reference.Dto;
                    track = ProjectReferenceRuntime.CreateDetachedTrack(new()
                    {
                        Id = clip.Id.ToString(), Name = clip.Name, LayerIndex = clip.LayerIndex, SubLayerIndex = clip.SubLayerIndex,
                        StartFrame = clip.StartFrame, RelativeStartFrame = clip.RelativeStartFrame, Duration = clip.Duration,
                        FilePath = clip.FilePath, Effects = dto.Effects, EffectProviders = dto.EffectProviders, MetaData = clip.ExtraData,
                    }, part);
                    track.ExtraData[SourceClipIdKey] = clip.Id.ToString();
                }
                else track = CreateLegacyTrack(clip);
                try
                {
                    if (initialize)
                    {
                        ReInit(track);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (track.SamplePerSecond <= 0 && !IsSourceUnavailable(track.ExtraData))
                            throw new InvalidOperationException("The media has no readable audio stream.");
                    }
                    tracks.Add(track);
                    log?.Invoke($"Migrated legacy clip audio {clip.Id} to soundtrack {track.Id}.");
                }
                catch (OperationCanceledException)
                {
                    track.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    track.Dispose();
                    log?.Invoke($"Clip {clip.Id}/{clip.Name} has no readable audio stream: {ex.Message}");
                }
            }
        }
    }

    public class NormalSoundTrack : ISoundTrack
    {
        [JsonIgnore] public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Audio;
        [JsonIgnore] public IEffectStagePlan? EffectStagePlan { get; set; }
        private bool disposedValue;
        private ProjectExternalSourceHost? externalSourceHost;

        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;

        public TrackMode TrackType => TrackMode.NormalTrack;

        public string Id { get; init; }
        public string Name { get; init; }
        public uint LayerIndex { get; init; }
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; init; }
        public float Ratio { get; set; } = 1f;
        public float Volume { get; set; } = 1f;
        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        [JsonIgnore]
        public IEffect[]? EffectsInstances { get; set; }
        [JsonIgnore]
        public IClip? OwnerClip { get; set; }
        public Dictionary<string, object> ExtraData { get; set; }

        private bool IsTts => ExtraData?.ContainsKey(TtsClip.TimbreKey) == true || ExtraData?.ContainsKey(TtsClip.SourceKey) == true;
        private bool IsVirtual => VirtualSource is not null || ExtraData?.ContainsKey(VirtualSourceAudioClip.TypeKey) == true;
        public bool NeedFilePath => !IsTts && !IsVirtual;
        public string? FilePath { get; set; }

        [JsonIgnore]
        public IAudioSource? AudioSource { get; set; }
        [JsonIgnore]
        public IVirtualAudioSource? VirtualSource { get; set; }
        [JsonIgnore]
        public IReadOnlyDictionary<string, object> SourceArguments { get; set; } = new Dictionary<string, object>();
        [JsonIgnore]
        public IReadOnlyDictionary<string, object>? VirtualInitializationArguments { get; set; }

        private bool IsEmpty => EmptyAudioSource.IsPath(FilePath);
        private int virtualSamplePerSecond;
        public int SamplePerSecond => IsVirtual ? (VirtualSource is null ? 0 : virtualSamplePerSecond)
            : IsTts || IsEmpty ? 48000 : AudioSource?.SamplePerSecond ?? 0;


        public IAudioSamples GetAudioSamplesRelatedToStartPointOfSource(uint startIndex, int length)
        {
            if (IsVirtual)
                return VirtualSource?.Generate(startIndex, length, SourceArguments)
                    ?? throw new InvalidOperationException("Virtual audio source is not initialized.");
            return IsTts || IsEmpty
                ? new FloatAudioSamples { Channels = [new float[length]], SampleCount = length, SamplePerSecond = SamplePerSecond }
                : AudioSource?.GetSample(startIndex, length) ?? throw new InvalidOperationException("AudioSource is not set.");
        }

        /// <summary>Pushes the current <c>Source.*</c> values into the external audio decoder.</summary>
        internal void ApplySourceArguments(IReadOnlyDictionary<string, object> arguments)
        {
            if (AudioSource is RemoteRpcAudioSource source) source.SourceArguments = arguments;
            if (VirtualSource is not null) SourceArguments = arguments;
        }

        public void ReInit()
        {
            ClipInitializationFailure.Clear(ExtraData);
            if (IsVirtual)
            {
                AudioSource?.Dispose();
                AudioSource = null;
                ReInitVirtualSource();
                return;
            }
            VirtualSource?.Dispose();
            VirtualSource = null;
            AudioSource?.Dispose();
            AudioSource = null;
            if (IsTts || IsEmpty) return;
            if (ProjectExternalAudioSource.IsPath(FilePath)) externalSourceHost ??= ProjectExternalSourceRuntime.Current;
            using var sourceScope = ProjectExternalSourceRuntime.Use(externalSourceHost ?? ProjectExternalSourceRuntime.Current);
            try
            {
                AudioSource = FilePath is not null ? PluginManager.CreateAudioSource(FilePath) : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ExtraData ??= new();
                ClipInitializationFailure.Mark(ExtraData, RemoteRpcAudioSource.IsExternalPath(FilePath) ? "ExternalSourceUnavailable"
                    : ex is FileNotFoundException or DirectoryNotFoundException ? "SourceNotFound" : "SourceReading", ex);
                Log(ex, $"Initialize audio track {Id}; using silence", this);
            }
        }

        private void ReInitVirtualSource()
        {
            ExtraData ??= new();
            try
            {
                if (VirtualSource is null)
                {
                    var type = ExtraData.GetValueOrDefault(VirtualSourceAudioClip.TypeKey)?.ToString();
                    if (string.IsNullOrWhiteSpace(type))
                        throw new InvalidOperationException($"Virtual audio source type is not set for track '{Name}' ({Id}).");
                    VirtualSource = PluginManager.CreateVirtualAudioSource(type,
                        ExtraData.GetValueOrDefault(VirtualSourceAudioClip.PluginKey)?.ToString());
                }

                virtualSamplePerSecond = ReadInt(ExtraData, VirtualSourceAudioClip.SamplePerSecondKey, 48000);
                if (virtualSamplePerSecond <= 0) throw new InvalidOperationException($"Invalid virtual audio sample rate {virtualSamplePerSecond}.");
                int channels = Math.Max(1, ReadInt(ExtraData, VirtualSourceAudioClip.ChannelCountKey, 2));
                var extraArguments = ReadExtraSourceArguments(ExtraData);
                var initialization = VirtualInitializationArguments;
                if (initialization is null)
                {
                    var runtime = new Dictionary<string, object>(extraArguments, StringComparer.Ordinal);
                    var init = new Dictionary<string, object>(extraArguments, StringComparer.Ordinal);
                    if (VirtualSource.ArgumentFields.Count > 0)
                    {
                        var host = new VirtualSourceAudioClip
                        {
                            Id = Guid.TryParse(Id, out var trackId) ? trackId : Guid.Empty,
                            Name = Name,
                            Duration = Duration,
                            ExtraData = ExtraData,
                            VirtualSource = VirtualSource,
                            VirtualSamplePerSecond = virtualSamplePerSecond,
                            VirtualChannelCount = channels,
                        };
                        foreach (var (key, value) in VirtualSourceAudioClip.ReadSourceArguments(host, initialization: true)) init[key] = value;
                        foreach (var (key, value) in VirtualSourceAudioClip.ReadSourceArguments(host, initialization: false)) runtime[key] = value;
                    }
                    initialization = init;
                    SourceArguments = runtime;
                }
                if (VirtualSource is IResourceBoundVirtualSource resourceSource)
                {
                    var binding = ExtraData.TryGetValue(VirtualSourceAudioClip.BoundResourceKey, out var raw)
                        && ProjectResourceBinding.TryParse(raw, out var parsed)
                        ? parsed
                        : null;
                    ProjectResourceSourceRuntime.ApplyBinding(resourceSource, binding);
                }
                VirtualSource.Init(virtualSamplePerSecond, channels, GetVirtualDurationSamples(virtualSamplePerSecond), initialization);
                Logger.Log($"Initialized virtual audio source '{VirtualSource.TypeName}' for track '{Name}' ({Id}).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                VirtualSource?.Dispose();
                VirtualSource = null;
                virtualSamplePerSecond = 0;
                ClipInitializationFailure.Mark(ExtraData, "SourceReading", ex);
                Log(ex, $"Initialize virtual audio track {Id}; using silence", this);
            }
        }

        private uint GetVirtualDurationSamples(int samplePerSecond)
        {
            double fps = 30;
            if (ExtraData?.GetValueOrDefault(ClipDraftDTO.ProjectFrameRateMetaKey) is { } raw
                && double.TryParse(raw.ToString(), System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out double parsed) && parsed > 0)
                fps = parsed;
            double samples = (double)Duration / fps * samplePerSecond;
            if (samples <= 0) return 1;
            return samples >= uint.MaxValue ? uint.MaxValue : (uint)Math.Max(1, Math.Ceiling(samples));
        }

        private static int ReadInt(IReadOnlyDictionary<string, object> data, string key, int fallback)
            => data.TryGetValue(key, out var raw) && EffectParamConvert.TryConvertToInt(raw, out int value) ? value : fallback;

        private static Dictionary<string, object> ReadExtraSourceArguments(IReadOnlyDictionary<string, object> data)
        {
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (key, value) in data)
                if (key.StartsWith(VirtualSourceAudioClip.SourcePrefix, StringComparison.Ordinal))
                    result[key[VirtualSourceAudioClip.SourcePrefix.Length..]] = EffectParamConvert.Normalize(value) ?? value;
            return result;
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    SoundTrackMetadata.ReleaseEffects(this);
                    AudioSource?.Dispose();
                    VirtualSource?.Dispose();
                }

                disposedValue = true;
            }
        }


        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }

    public class SoundTrackToClipWrapper : IClip
    {
        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;

        public ClipMode ClipType => ClipMode.AudioClip;
        public virtual string TypeName => ClipType.ToString();

        [JsonIgnore]
        public virtual IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields
        {
            get
            {
                string? path = FilePath;
                if (argumentFields is not null && string.Equals(argumentFieldsSourcePath, path, StringComparison.Ordinal))
                    return argumentFields;
                argumentFieldsSourcePath = path;
                return argumentFields = BuildArgumentFields(path);
            }
        }

        private IReadOnlyDictionary<string, ClipArgumentFieldDescriptor>? argumentFields;
        private string? argumentFieldsSourcePath;

        private static IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> BuildArgumentFields(string? path)
        {
            var fields = new Dictionary<string, ClipArgumentFieldDescriptor>(ClipArgumentHandler.DefaultFields)
            {
                [SoundTrackMetadata.VolumeKey] = SoundTrackMetadata.VolumeArgument,
            };
            if (ExternalSourceClipArguments.GetAudioSourceFields(path) is { Count: > 0 } source)
                foreach (var (id, descriptor) in ExternalSourceClipArguments.CreateFields(source))
                    fields[id] = descriptor;
            return fields;
        }

        /// <summary>Pushes the current <c>Source.*</c> values into the external audio source.</summary>
        internal void ApplySourceArguments(IReadOnlyDictionary<string, object> arguments)
        {
            if (SoundTrack is NormalSoundTrack normal
                && (this is VirtualSourceAudioClip || normal.VirtualSource is null))
                normal.ApplySourceArguments(arguments);
        }

        public IClip CopyForFrame()
        {
            var copy = (SoundTrackToClipWrapper)ClipArgumentHandler.Copy(this);
            copy.ExtraData = ExtraData is null ? new() : new(ExtraData);
            return copy;
        }

        public Guid Id { get; init; }
        public string Name { get; init; }
        public string BindedSoundTrack { get; init; }
        public uint LayerIndex { get; init; }
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public float FrameTime { get; init; }
        public float SecondPerFrameRatio { get; init; }
        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Audio;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public string? FilePath { get; set; }
        public virtual bool NeedFilePath => true;
        public Dictionary<string, object> ExtraData { get; set; }
        public bool ExtendToWholeDraft { get; set; }
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }


        [JsonIgnore]
        public virtual uint? SourceFrameCount => SoundTrack is NormalSoundTrack { AudioSource.DurationSeconds: { } seconds }
            && ExtraData?.GetValueOrDefault(ClipDraftDTO.ProjectFrameRateMetaKey) is { } raw
            && double.TryParse(raw.ToString(), out var fps) && fps > 0
                ? (uint)Math.Clamp(Math.Ceiling(seconds * fps - 1e-9d), 0, uint.MaxValue) : null;

        public ISoundTrack SoundTrack { get; set; }
        public TrackMode TrackType => TrackMode.NormalTrack;

        public IMixture? MixtureInstance { get; set; }
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        public virtual void Dispose()
        {
            EffectHelper.ReleaseClipEffects(this);
            SoundTrack?.Dispose();
        }

        public uint? GetClipLength() => null;

        public IPicture GetFrameRelativeToStartPointOfSource(uint frameIndex)
        {
            throw new NotSupportedException("It's impossible to get a Picture for a Soundtrack.");
        }

        public IPicture GetFrameRelativeToStartPointOfSource(uint frameIndex, int requiredWidth, int requiredHeight, IPicture.PicturePixelMode targetPPB)
        {
            throw new NotSupportedException("It's impossible to get a Picture for a Soundtrack.");
        }

        public virtual void ReInit()
        {
            ClipInitializationFailure.Clear(this);
            SoundTrack?.Dispose();
            ExtraData ??= new();
            SoundTrack = TrackType switch
            {
                TrackMode.NormalTrack => new NormalSoundTrack
                {
                    Id = BindedSoundTrack ?? Guid.NewGuid().ToString(),
                    Name = Name,
                    LayerIndex = LayerIndex,
                    SubLayerIndex = SubLayerIndex,
                    StartFrame = StartFrame,
                    RelativeStartFrame = RelativeStartFrame,
                    Duration = Duration,
                    Ratio = SecondPerFrameRatio,
                    Volume = 1.0f,
                    Effects = Effects,
                    EffectProviders = EffectProviders,
                    FilePath = FilePath,
                    ExtraData = ExtraData
                },
                _ => throw new NotSupportedException($"Unsupported track type {TrackType}."),
            };

            SoundTrack.ReInit();
            EffectHelper.ResolveClipEffects(this);
        }

        public void ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ClipInitializationFailure.Clear(this);
            EffectHelper.ResolveClipEffects(this);
        }
    }
}
