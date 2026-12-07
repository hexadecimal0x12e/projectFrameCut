using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

public interface IProjectEditingRuntime : IEffectEditingRuntime, IVectorEditingRuntime
{
    ISpeedVarianceProvider? ResolveSpeed(ClipDraftDTO clip);
    bool HasAudioStream(string path);
    IReadOnlyList<IVectorComponent> ReadComponents(string json);
    IVectorComponent CreateVectorGroup(string name, float x, float y, float width, float height);
    IReadOnlyList<ClipDraftDTO> ExpandVectorGroup(ClipDraftDTO clip, ProjectJSONStructure project);
    DraftStructureJSON DetachProjectReference(ClipDraftDTO clip, ProjectJSONStructure project, string root);
    AssetItem ProbeReplacement(ProjectAssetFile asset, string path);
}

internal sealed class ProjectEditWorkspace(ProjectJSONStructure project, DraftStructureJSON draft, List<AssetItem> assets,
    IEnumerable<int> tracks, Dictionary<string, string>? pendingFiles = null)
{
    internal ProjectJSONStructure Project { get; } = project;
    internal DraftStructureJSON Draft { get; } = draft;
    internal List<AssetItem> Assets { get; } = assets;
    internal HashSet<int> Tracks { get; } = new(tracks.Concat(draft.Clips.Select(c => (int)c.LayerIndex))
        .Concat(draft.SoundTracks.Select(t => (int)t.LayerIndex)).Where(t => t >= 0));
    internal Dictionary<string, string> PendingFiles { get; } = pendingFiles ?? [];

    internal ClipDraftDTO Clip(Guid id) => Draft.Clips.FirstOrDefault(c => c.Id == id)
        ?? throw new KeyNotFoundException($"Clip {id} was not found.");

    internal ProjectEditWorkspace Copy() => new(Decode<ProjectJSONStructure>(Encode(Project)), Decode<DraftStructureJSON>(Encode(Draft)),
        Decode<List<AssetItem>>(Encode(Assets)), Tracks, new(PendingFiles));

    internal ApplyDraftStateRequest Capture(EditingChange? change, int maximum, IProjectEditingRuntime? runtime)
    {
        Draft.ProjectSettings = ProjectSettingsSnapshot.Capture(Project);
        foreach (var clip in Draft.Clips) TimelineEditing.NormalizeFrameSemantics(clip, Project.TargetFrameRate);
        var ends = Draft.Clips.Select(c => (Clip: c, End: End(c))).ToArray();
        Draft.Duration = ends.Where(c => c.Clip.ClipType != ClipMode.AudioClip
                && !(c.Clip.ClipType == ClipMode.MarkingClip && string.Equals(c.Clip.TypeName, "RenderOutputClip", StringComparison.Ordinal)))
            .Select(c => c.End).DefaultIfEmpty().Max();
        Draft.AudioDuration = ends.Where(c => c.Clip.ClipType == ClipMode.AudioClip).Select(c => c.End)
            .Concat(Draft.SoundTracks.Select(t => AddFrames(t.StartFrame, t.Duration))).DefaultIfEmpty().Max();
        return new()
        {
            ProjectJson = Encode(Project), TimelineJson = Encode(Draft), AssetsJson = Encode(Assets),
            RenderDuration = ends.Where(c => c.Clip.ClipType is not (ClipMode.MarkingClip or ClipMode.AudioClip))
                .Select(c => c.End).DefaultIfEmpty().Max(),
            Change = change, MaximumSaveSlot = maximum
        };

        uint End(ClipDraftDTO clip) => AddFrames(clip.StartFrame, TimelineEditing.EffectiveDuration(clip, Project.TargetFrameRate, runtime));
    }

    internal void NormalizeSoundtracks()
    {
        var wrapped = Draft.Clips.Where(c => c.ClipType == ClipMode.AudioClip).ToArray();
        if (wrapped.Length == 0) return;
        var ids = wrapped.Select(c => c.Id).ToHashSet();
        Draft.Clips = Draft.Clips.Where(c => !ids.Contains(c.Id)).ToArray();
        Draft.SoundTracks = Draft.SoundTracks.Where(t => !Guid.TryParse(t.Id, out var id) || !ids.Contains(id))
            .Concat(wrapped.Select(c => new SoundtrackDTO
            {
                Id = c.Id.ToString(), Name = c.Name, FromPlugin = c.FromPlugin,
                TypeName = c.TypeName == "SoundTrackToClipWrapper" ? "NormalTrack" : c.TypeName, TrackType = TrackMode.NormalTrack,
                FilePath = c.FilePath, LayerIndex = c.LayerIndex, SubLayerIndex = c.SubLayerIndex, StartFrame = c.StartFrame,
                RelativeStartFrame = c.RelativeStartFrame, Duration = c.Duration, SecondPerFrameRatio = c.SecondPerFrameRatio,
                ShouldDisplayInUI = c.ShouldDisplayInUI, Effects = c.Effects, EffectProviders = c.EffectProviders, MetaData = c.MetaData
            })).ToArray();
    }

    internal void WrapSoundtracks()
    {
        var clips = Draft.Clips.ToList();
        var unwrapped = new List<SoundtrackDTO>();
        var ids = clips.Select(c => c.Id).ToHashSet();
        foreach (var track in Draft.SoundTracks)
        {
            if (!Guid.TryParse(track.Id, out var id) || !ids.Add(id))
            {
                unwrapped.Add(track);
                continue;
            }
            clips.Add(new()
            {
                Id = id, Name = track.Name, FromPlugin = track.FromPlugin, TypeName = track.TypeName,
                ClipType = ClipMode.AudioClip, FilePath = track.FilePath, LayerIndex = track.LayerIndex, SubLayerIndex = track.SubLayerIndex,
                StartFrame = track.StartFrame, RelativeStartFrame = track.RelativeStartFrame, Duration = track.Duration,
                ShouldDisplayInUI = track.ShouldDisplayInUI, SecondPerFrameRatio = track.SecondPerFrameRatio,
                EffectProviders = track.EffectProviders, Effects = track.Effects, MetaData = track.MetaData, IsInfiniteLength = true
            });
        }
        Draft.Clips = clips.ToArray();
        Draft.SoundTracks = unwrapped.ToArray();
    }

    private static uint AddFrames(uint start, uint length) => (uint)Math.Min((ulong)start + length, uint.MaxValue);

    internal object? Execute(ProjectEditKind kind, JsonElement args, string root, IProjectEditingRuntime? runtime,
        IReadOnlyDictionary<string, AssetItem> globalAssets, EffectEditingService effects)
    {
        Guid Id() => args.GetProperty("ClipId").GetGuid();
        switch (kind)
        {
            case ProjectEditKind.SplitClip:
                return TimelineEditing.Split(this, Clip(Id()), args.GetProperty("FrameIndex").GetUInt32(), runtime, root, globalAssets);
            case ProjectEditKind.PatchClip:
            {
                var clip = TimelineEditing.Patch(Clip(Id()), args, Tracks);
                Draft.Clips = Draft.Clips.Select(c => c.Id == clip.Id ? clip : c).ToArray();
                TimelineEditing.SyncAudio(this, clip, runtime, root, globalAssets);
                return clip.Id;
            }
            case ProjectEditKind.RemoveClip:
                TimelineEditing.Remove(this, Id());
                return null;
            case ProjectEditKind.RemoveTrack:
                return TimelineEditing.RemoveTrack(this, args.GetProperty("TrackId").GetInt32());
            case ProjectEditKind.JoinClips:
                return TimelineEditing.Join(this, args.GetProperty("ClipIds").Deserialize<Guid[]>()!,
                    args.TryGetProperty("Name", out var name) ? name.GetString() ?? "Group" : "Group", runtime);
            case ProjectEditKind.UngroupClips:
                return TimelineEditing.Ungroup(this, Clip(Id()), runtime, root);
            case ProjectEditKind.SetTrackMuted:
            {
                uint track = args.GetProperty("TrackId").GetUInt32();
                if (!Tracks.Contains(checked((int)track))) throw new KeyNotFoundException("Track not found.");
                Draft.MutedTracks ??= [];
                return args.GetProperty("Muted").GetBoolean() ? Draft.MutedTracks.Add(track) : Draft.MutedTracks.Remove(track);
            }
            case ProjectEditKind.SetSettings:
                ProjectSettingsEditing.Apply(Project, root, args, fps =>
                {
                    foreach (var clip in Draft.Clips.Where(c => c.ClipType == ClipMode.SubtitleClip))
                        if (clip.MetaData?.TryGetValue(SubtitleData.MetadataKey, out var data) == true)
                            foreach (var cue in SubtitleData.Restore(data).Cues) _ = SubtitleData.FrameAt(cue.EndMilliseconds, fps);
                }, PendingFiles);
                return ProjectSettingsEditing.Describe(Project);
            case ProjectEditKind.RelinkAsset:
            {
                string path = ProjectAssetFile.ResolvePath(args.GetProperty("Path").GetString()!, root);
                var file = ProjectAssetFile.Collect(Draft, Assets, root, globalAssets)
                    .FirstOrDefault(f => ProjectAssetFile.PathComparer.Equals(f.Path, path))
                    ?? throw new KeyNotFoundException("Project asset source not found.");
                if (runtime is null) throw new InvalidOperationException("The source probe runtime is unavailable.");
                var replacement = runtime.ProbeReplacement(file, args.GetProperty("ReplacementPath").GetString()!);
                if (args.TryGetProperty("ThumbnailPath", out var thumbnail) && thumbnail.ValueKind == JsonValueKind.String)
                    replacement.ThumbnailPath = thumbnail.GetString();
                file.Remap(Draft, Assets, replacement, root, globalAssets);
                return null;
            }
            case ProjectEditKind.SetVectorDefinition:
            {
                if (runtime is null) throw new InvalidOperationException("No vector editing runtime is available.");
                var clip = Clip(Id());
                if (clip.ClipType is not (ClipMode.VectorComponentClip or ClipMode.VectorCanvasClip))
                    throw new ArgumentException("Clip is not a vector clip.");
                VectorClipEditing.SetDefinition(Project, clip, runtime.ReadComponents(args.GetProperty("Components").GetString()!),
                    args.GetProperty("UpdateBounds").GetBoolean(), runtime);
                return clip;
            }
            case ProjectEditKind.SetEffectGraph:
                return effects.SetGraph(Clip(Id()), args);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
}
