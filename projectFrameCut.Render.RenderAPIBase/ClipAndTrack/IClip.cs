using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.RenderAPIBase.ClipAndTrack
{
    public interface IClip : projectFrameCut.Render.RenderAPIBase.Plugins.IExtensibleObject, IDisposable
    {
        /// <summary>
        /// Gets the ID of the plugin that provided this value.
        /// </summary>
        public new string FromPlugin { get; }
        /// <summary>
        /// Mode of this clip. Mostly for compatibility purpose.
        /// </summary>
        public ClipMode ClipType { get; }
        /// <summary>
        /// The type name of this clip. You must override it when you're creating a new clip type in plugin.
        /// </summary>
        public new virtual string TypeName => ClipType != ClipMode.ExtendClip ? ClipType.ToString() : throw new InvalidOperationException("ClipType is ExtendClip, and you must override it when you're creating a new clip type in plugin.");

        /// <summary>
        /// The unique identifier of this clip.
        /// </summary>
        public new Guid Id { get; init; }

        /// <summary>
        /// The name of this clip. Mostly used for display purpose.
        /// </summary>
        public string Name { get; init; }

        /// <summary>
        /// Represent which sound track's id is binded to this clip.
        /// </summary>
        public string BindedSoundTrack { get; init; }

        /// <summary>
        /// Indicate which layer this clip is in. Higher index means upper layer.
        /// </summary>
        public uint LayerIndex { get; init; }
        /// <summary>
        /// Indicate which sub-layer this clip is in. Higher index means upper sub-layer.
        /// </summary>
        public uint SubLayerIndex { get; init; }

        /// <summary>
        /// Where this clip starts in the whole draft, in frames.
        /// </summary>
        public uint StartFrame { get; init; }
        /// <summary>
        /// The in-point offset on the draft timeline, in frames.
        /// The render system maps this timeline offset to source-frame index by FrameTime and project FPS.
        /// </summary>
        public uint RelativeStartFrame { get; init; } // in-point within timeline
        /// <summary>
        /// The original (in 1x speed ratio) duration of this clip in the draft.
        /// </summary>
        public uint Duration { get; set; }

        /// <summary>Finite source length in native source frames; null for unbounded or unknown sources.</summary>
        [JsonIgnore]
        public virtual uint? SourceFrameCount => null;

        /// <summary>
        /// Whether this clip's own source content (excluding the Effect pipeline) is invariant across frames.
        /// Effect / provider frame-dependence is analyzed separately by the renderer.
        /// </summary>
        [JsonIgnore]
        public bool IsFrameIndependent => false;

        public uint? GetAvailableSourceLength()
        {
            if (SourceFrameCount is not { } count) return null;
            return ClipTiming.AvailableSourceLength(count, ClipType == ClipMode.VideoClip ? FrameTime : 0,
                TryResolveProjectFrameRate(this, out var fps) ? fps : 0, RelativeStartFrame);
        }

        /// <summary>
        /// The target width of this clip. Related to <see cref="Project.ProjectJSONStructure.RelativeWidth"/>.
        /// </summary>
        public int TargetWidth { get; set; }
        /// <summary>
        /// The target height of this clip. Related to <see cref="Project.ProjectJSONStructure.RelativeHeight"/>.
        /// </summary>
        public int TargetHeight { get; set; }
        /// <summary>
        /// The target X-axis position of this clip in left-top corner. Related to <see cref="Project.ProjectJSONStructure.RelativeWidth"/>.
        /// </summary>
        public int TargetX { get; set; }
        /// <summary>
        /// The target Y-axis position of this clip in left-top corner. Related to <see cref="Project.ProjectJSONStructure.RelativeHeight"/>.
        /// </summary>
        public int TargetY { get; set; }
        /// <summary>Clockwise rotation in degrees, applied by the compositor around the target rectangle's center.</summary>
        public float Rotation { get; set; }
        /// <summary>Opacity from 0 to 1, applied by the compositor.</summary>
        public float Opacity { get; set; }
        /// <summary>
        /// The starting X-axis position of this clip in the source. Related to <see cref="Project.ProjectJSONStructure.RelativeWidth"/>.
        /// </summary>
        /// <remarks>
        /// Used for decoder-side cropping.
        /// </remarks>
        public int StartingX { get; set; }
        /// <summary>
        /// The starting Y-axis position of this clip in the source. Related to <see cref="Project.ProjectJSONStructure.RelativeWidth"/>.
        /// </summary>
        /// <remarks>
        /// Used for decoder-side cropping.
        /// </remarks>
        public int StartingY { get; set; }

        /// <summary>
        /// The source's frame time (1 / frame rate) of this clip, in seconds.
        /// </summary>
        public float FrameTime { get; init; }

        /// <summary>
        /// The ISpeedVarianceProvider for this clip. If this property is not null, the system will use it to get the actual speed ratio for each frame instead of using the SecondPerFrameRatio property. This allows more flexible speed variance effect, such as variable speed or speed ramping.
        /// </summary>
        [JsonIgnore]
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }

        /// <summary>
        /// The IMixture for this clip. If not null, used for compositing this clip's frames onto the accumulated result.
        /// If null, the renderer falls back to <see cref="ClassicOverlayMixture"/>.
        /// </summary>
        [JsonIgnore]
        public IMixture? MixtureInstance { get; set; }

        /// <summary>
        /// The ISourceReplacementEffect for this clip. If not null, used for replacing the source of this clip with a new source, such as an enhanced or modified version of the original source. The system will call this effect's Compute method to get the new source frame instead of calling GetFrameRelativeToStartPointOfSource.
        /// </summary>
        [JsonIgnore]
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        /// <summary>
        /// Set which this clip should be extended to the whole draft. 
        /// </summary>
        /// <remarks>
        /// If this property is true, the system will ignore the StartFrame and Duration properties, and treat this clip as if it starts at frame 0 and ends at the last frame of the draft. 
        /// Also when this property is true, the system will always place this clip at the top.
        /// This option is only available to clips in SubTrack (<see cref="LayerIndex"/> >= 10000).
        /// </remarks>
        public bool ExtendToWholeDraft { get; set; }

        /// <summary>
        /// Whether this clip contributes to the timeline duration. UI-only markers override this to false.
        /// </summary>
        [JsonIgnore]
        public bool ContributesToTimelineDuration => true;

        /// <summary>
        /// The effects applied to this clip's Data.
        /// Used in serialization and deserialization.
        /// </summary>
        public EffectAndMixtureJSONStructure[]? Effects { get; init; }

        /// <summary>
        /// The effect providers used to create the effects applied to this clip's Data.
        /// Used in serialization and deserialization.
        /// </summary>
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }

        /// <summary>
        /// The stages that this clip supports.
        /// </summary>
        [JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages { get; }

        /// <summary>
        /// The effect stage plan for this clip. It defines the order and dependencies of the effects applied to this clip.
        /// </summary>
        [JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }

        /// <summary>
        /// The actual effects applied to this clip.
        /// </summary>
        [JsonIgnore]
        public IEffect[]? EffectsInstances { get; set; }

        /// <summary>
        /// The actual effect providers used to create the effects applied to this clip.
        /// </summary>
        [JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }

        [JsonIgnore]
        public virtual IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields => ClipArgumentHandler.DefaultFields;

        public virtual object ReadArgumentValue(string id) => ArgumentFields[id].ReadValue(this);

        public virtual string? ReadArgumentBinding(string id) =>
            EffectProvidersInstances?.OfType<ClipArgumentProvider>().FirstOrDefault() is { } provider
                && provider.TryGetFieldBinding(id, out var binding) ? binding : null;

        public virtual void WriteArgumentValue(string id, object value) => ClipArgumentHandler.Apply(this, ArgumentFields[id], value);

        public virtual void WriteArgumentBinding(string id, string? source)
        {
            ClipArgumentHandler.SetBinding(this, id, source);
        }

        /// <summary>Creates a frame-local copy that borrows this clip's resources; do not dispose it separately.</summary>
        public virtual IClip CopyForFrame() => ClipArgumentHandler.Copy(this);

        /// <summary>Applies evaluated arguments to the clip used for the rest of this frame.</summary>
        public virtual IClip HandleArguments(IReadOnlyDictionary<string, object> arguments) => ClipArgumentHandler.Handle(this, arguments);

        /// <summary>
        /// Get the path of the source file for this clip. May be null when <see cref="NeedFilePath"/> is false.
        /// </summary>
        public string? FilePath { get; set; }

        /// <summary>
        /// Indicates whether this clip need a source file path to work. If this property is false, the system will not check the file path and directly call the GetFrame function. Otherwise, the system will check the file path before calling GetFrame, and if the file path is null or invalid, it will throw an exception instead of calling GetFrame.
        /// </summary>
        public bool NeedFilePath { get; }

        /// <summary>
        /// The ExtraData/Metadata from the <see cref="projectFrameCut.Render.RenderAPIBase.Project.ClipDraftDTO.MetaData"/>
        /// </summary>
        public Dictionary<string, object> ExtraData { get; set; }


        /// <summary>
        /// Get the frame at the specified index relative to the start of the clip's source with the specific size.
        /// This is the ONLY method you need to implement.
        /// </summary>
        /// <remarks>
        /// <b>DON'T DO any frame index mapping, AND PLEASE MAKE SURE result <see cref="IPicture"/> has the correct size and format defined in parameters.</b>
        /// If you don't do these, it may cause an unexcepted result.
        /// </remarks>
        /// <param name="frameIndex">frame index related to the source.</param>
        /// <returns>the frame (<paramref name="frameIndex"/>) in <b>SOURCE, WITH SPECIFIC SIZE IN <paramref name="requiredWidth"/> * <paramref name="requiredHeight"/>.</b></returns>
        public IPicture GetFrameRelativeToStartPointOfSource(uint frameIndex, int requiredWidth, int requiredHeight, IPicture.PicturePixelMode targetPPB);

        /// <summary>
        /// Re-initialize the clip. Call this function when the source file is changed and you want to reload it.
        /// </summary>
        /// <param name="targetPPB">
        /// The PicturePixelMode used when rendering.
        /// </param>
        public void ReInit(IPicture.PicturePixelMode targetPPB);

        /// <summary>
        /// Gets a frame at draft-global frame index.
        /// </summary>
        [DebuggerNonUserCode()]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IPicture GetFrame(uint targetFrame, int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB)
            => VectorPictureEffectProcessing.ReadFrameAtTarget(this, targetFrame, targetWidth, targetHeight, targetPPB);

        /// <summary>
        /// Gets the effective timeline duration for this clip after applying speed ratio/profile.
        /// </summary>
        [DebuggerNonUserCode()]
        public uint GetEffectiveDuration() => SpeedVarianceMapCache.GetOrBuild(this).EffectiveDurationFrames;

        /// <summary>
        /// Get a <see cref="ClipPositionTuple"/> of this clip.
        /// </summary>
        public ClipPositionTuple PositionTuple => new(TargetX, TargetY, TargetWidth, TargetHeight, false, Rotation, Opacity);

        /// <summary>
        /// Returns true if the given draft-global frame is inside this clip's visible range.
        /// </summary>
        [DebuggerNonUserCode()]
        public bool ContainsFrame(uint targetFrame)
        {
            if (ExtendToWholeDraft)
            {
                return true;
            }

            if (targetFrame < StartFrame)
            {
                return false;
            }

            uint effectiveDuration = GetEffectiveDuration();
            if (effectiveDuration == 0)
            {
                return false;
            }

            ulong endExclusive = (ulong)StartFrame + effectiveDuration;
            return (ulong)targetFrame < endExclusive;
        }


        /// <summary>
        /// Get the frame index relative to the source clip for the specified target frame in the draft.
        /// </summary>
        /// <param name="targetFrame">the frame index in the whole clip you'd like to get</param>
        /// <returns>the index of frame relative to the source, or null if the frame you want is not available (probably because of little overlap caused by rounding) </returns>
        /// <exception cref="IndexOutOfRangeException">Frame is not exist in this clip.</exception>
        [DebuggerNonUserCode()]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint? GetRelativeFrameIndex(uint targetFrame)
            => TryGetRelativeFrameIndex(targetFrame, null) ?? throw new IndexOutOfRangeException($"Frame #{targetFrame} is not in clip [{StartFrame}, {StartFrame + GetEffectiveDuration()}).");

        [DebuggerNonUserCode()]
        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public uint? TryGetRelativeFrameIndex(uint targetFrame, uint? onFail)
        {
            long offsetFromClipStart = (long)targetFrame - StartFrame;
            var profile = SpeedVarianceMapCache.GetOrBuild(this);
            uint effectiveDuration = profile.EffectiveDurationFrames;

            if (offsetFromClipStart == effectiveDuration)
            {
                return null;
            }

            if (offsetFromClipStart < 0 || offsetFromClipStart >= effectiveDuration)
            {
                return onFail;
            }

            ulong mappedOffset = profile.MapTimelineOffsetToSourceOffset((uint)offsetFromClipStart);
            ulong timelineIndexLong = (ulong)RelativeStartFrame + mappedOffset;
            ulong sourceIndexLong = ConvertTimelineFrameToSourceFrame(this, timelineIndexLong);
            if (sourceIndexLong > uint.MaxValue)
            {
                return onFail;
            }

            return (uint)sourceIndexLong;
        }

        private static ulong ConvertTimelineFrameToSourceFrame(IClip clip, ulong timelineFrame)
        {
            if (timelineFrame == 0)
            {
                return 0;
            }

            if (clip.ClipType != ClipMode.VideoClip)
            {
                return timelineFrame;
            }

            if (!TryResolveProjectFrameRate(clip, out var projectFrameRate) || projectFrameRate <= 0d)
            {
                return timelineFrame;
            }

            if (clip.FrameTime <= 0f || float.IsNaN(clip.FrameTime) || float.IsInfinity(clip.FrameTime))
            {
                return timelineFrame;
            }

            double seconds = timelineFrame / projectFrameRate;
            double sourceFrame = seconds / clip.FrameTime;
            if (double.IsNaN(sourceFrame) || double.IsInfinity(sourceFrame) || sourceFrame <= 0d)
            {
                return 0;
            }

            if (sourceFrame >= ulong.MaxValue)
            {
                return ulong.MaxValue;
            }

            return (ulong)Math.Floor(sourceFrame + 1e-9d);
        }

        private static bool TryResolveProjectFrameRate(IClip clip, out double frameRate)
        {
            frameRate = 0d;
            if (clip.ExtraData is null
                || !clip.ExtraData.TryGetValue(ClipDraftDTO.ProjectFrameRateMetaKey, out var raw)
                || raw is null)
            {
                return false;
            }

            switch (raw)
            {
                case int i:
                    frameRate = i;
                    return i > 0;
                case uint ui:
                    frameRate = ui;
                    return ui > 0;
                case long l:
                    frameRate = l;
                    return l > 0;
                case ulong ul:
                    frameRate = ul;
                    return ul > 0;
                case float f when !float.IsNaN(f) && !float.IsInfinity(f):
                    frameRate = f;
                    return f > 0f;
                case double d when !double.IsNaN(d) && !double.IsInfinity(d):
                    frameRate = d;
                    return d > 0d;
                case JsonElement je:
                    return TryResolveProjectFrameRateFromJsonElement(je, out frameRate);
                default:
                    if (double.TryParse(raw.ToString(), out var parsed) && parsed > 0d)
                    {
                        frameRate = parsed;
                        return true;
                    }
                    return false;
            }
        }

        private static bool TryResolveProjectFrameRateFromJsonElement(JsonElement value, out double frameRate)
        {
            frameRate = 0d;
            if (value.ValueKind == JsonValueKind.Number)
            {
                if (value.TryGetDouble(out var number) && number > 0d)
                {
                    frameRate = number;
                    return true;
                }
                return false;
            }

            if (value.ValueKind == JsonValueKind.String
                && double.TryParse(value.GetString(), out var parsed)
                && parsed > 0d)
            {
                frameRate = parsed;
                return true;
            }

            return false;
        }



    }



    internal sealed class SpeedVarianceProfile
    {
        public uint Duration { get; init; }
        public ISpeedVarianceProvider? Provider { get; init; }
        public uint EffectiveDurationFrames { get; init; }
        public uint? SourceLength { get; init; }
        public SpeedVarianceFrameMap? FrameMap { get; init; }

        public ulong MapTimelineOffsetToSourceOffset(uint timelineOffset) =>
            FrameMap is { } map ? map.GetSourceFrame(timelineOffset)
                : ClipTiming.SourceOffset(timelineOffset, Duration, Provider, EffectiveDurationFrames, SourceLength);
    }

    internal static class SpeedVarianceMapCache
    {
        private sealed class CacheSlot { public SpeedVarianceProfile? Profile; }
        private static readonly ConditionalWeakTable<IClip, CacheSlot> Cache = new();
        public static SpeedVarianceProfile GetOrBuild(IClip clip)
        {
            var slot = Cache.GetValue(clip, _ => new CacheSlot());
            lock (slot)
            {
                uint? sourceLength = clip.SpeedVarianceProviderInstance is not null ? clip.GetAvailableSourceLength() : null;
                if (slot.Profile is { } cached && cached.Provider == clip.SpeedVarianceProviderInstance
                    && cached.Duration == clip.Duration && cached.SourceLength == sourceLength) return cached;
                return slot.Profile = Build(clip, sourceLength);
            }
        }

        private static SpeedVarianceProfile Build(IClip clip, uint? sourceLength)
        {
            uint duration = clip.Duration;
            var provider = clip.SpeedVarianceProviderInstance;

            if (provider is IDirectSpeedVarianceProvider direct)
            {
                var map = direct.GetFrameMap(duration, sourceLength);
                return new SpeedVarianceProfile
                {
                    Duration = duration, Provider = provider, EffectiveDurationFrames = map.Length, FrameMap = map, SourceLength = sourceLength,
                };
            }

            if (duration == 0)
            {
                return new SpeedVarianceProfile
                {
                    Duration = 0,
                    Provider = provider,
                    EffectiveDurationFrames = 0,
                };
            }

            if (provider is null)
            {
                return new SpeedVarianceProfile
                {
                    Duration = duration,
                    Provider = null,
                    EffectiveDurationFrames = duration,
                };
            }

            uint effectiveDuration = ClipTiming.EffectiveDuration(duration, provider, sourceLength);
            return new SpeedVarianceProfile
            {
                Duration = duration,
                Provider = provider,
                EffectiveDurationFrames = effectiveDuration,
                SourceLength = sourceLength,
            };
        }
    }

    public class ClipEquabilityComparer : IEqualityComparer<IClip>
    {
        public bool Equals(IClip? x, IClip? y) => x?.Id == y?.Id;

        public int GetHashCode([DisallowNull] IClip obj)
        {
            return obj.Id.GetHashCode();
        }
    }

    /// <summary>
    /// Represents a group of clips.
    /// </summary>
    public class ClipGroup
    {
        public string Id { get; set; }

        public string GroupDisplayName { get; set; }

        public Guid[] ChildrenClips { get; set; }

        public string[] ChildrenSoundTracks { get; set; }
    }

}
