using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

public static class TimelineEditing
{
    private const string GeneratedAudio = "GeneratedFromVideo";
    private const string AudioSource = "SourceClipId";
    private const string AudioDetached = "AudioDetached";
    private const string TransformSideKey = "TransformSide";
    private const string TransformNextKey = "TransformNextClipId";
    private const string GroupIds = "GroupedClipIds";
    private const string BuiltInPlugin = "projectFrameCut.Render.Plugins.InternalPluginBase";

    public static ClipDraftDTO Patch(ClipDraftDTO clip, JsonElement patch, IReadOnlySet<int> tracks)
    {
        var node = JsonSerializer.SerializeToNode(clip, Options)!;
        foreach (var (source, target) in new[] { ("Name", "Name"), ("TrackId", "LayerIndex"), ("StartFrame", "StartFrame"),
            ("DurationFrames", "Duration"), ("SourceStartFrame", "RelativeStartFrame"), ("WidthPixels", "TargetWidth"),
            ("HeightPixels", "TargetHeight"), ("XPixels", "TargetX"), ("YPixels", "TargetY"), ("FilePath", "FilePath"),
            ("SubLayerIndex", "SubLayerIndex") })
            if (patch.TryGetProperty(source, out var value)) node[target] = JsonNode.Parse(value.GetRawText());
        var changed = node.Deserialize<ClipDraftDTO>(Options)!;
        if (changed.Duration == 0 || changed.LayerIndex > int.MaxValue || !tracks.Contains((int)changed.LayerIndex)
            || (ulong)changed.StartFrame + changed.Duration > uint.MaxValue)
            throw new ArgumentException("Invalid clip track or timing.");
        foreach (string key in new[] { "WidthPixels", "HeightPixels" })
            if (patch.TryGetProperty(key, out var value) && value.GetInt32() <= 0)
                throw new ArgumentException($"Invalid {key}.");
        return changed;
    }

    public static ClipDraftDTO Move(ClipDraftDTO clip, JsonElement args, IReadOnlySet<int> tracks)
    {
        var changed = Clone(clip);
        bool any = false;
        if (args.TryGetProperty("TrackId", out var track)) { changed.LayerIndex = ReadUInt32(track, "TrackId"); any = true; }
        if (args.TryGetProperty("SubLayerIndex", out var subLayer)) { changed.SubLayerIndex = ReadUInt32(subLayer, "SubLayerIndex"); any = true; }
        if (args.TryGetProperty("StartFrame", out var start)) { changed.StartFrame = ReadUInt32(start, "StartFrame"); any = true; }
        if (!any) throw new ArgumentException("A clip move requires StartFrame, TrackId, or SubLayerIndex.");
        ValidateTiming(changed, tracks);
        return changed;
    }

    public static ClipDraftDTO Resize(ClipDraftDTO clip, JsonElement args, IReadOnlySet<int> tracks)
    {
        var changed = Clone(clip);
        bool any = false;
        if (args.TryGetProperty("DurationFrames", out var duration)) { changed.Duration = ReadUInt32(duration, "DurationFrames"); any = true; }
        if (args.TryGetProperty("StartFrame", out var start)) { changed.StartFrame = ReadUInt32(start, "StartFrame"); any = true; }
        if (args.TryGetProperty("SourceStartFrame", out var sourceStart)) { changed.RelativeStartFrame = ReadUInt32(sourceStart, "SourceStartFrame"); any = true; }
        if (!any) throw new ArgumentException("A clip resize requires DurationFrames, StartFrame, or SourceStartFrame.");
        ValidateTiming(changed, tracks);
        return changed;
    }

    public static ClipDraftDTO SetupTiming(ClipDraftDTO clip, JsonElement args, IReadOnlySet<int> tracks)
    {
        var changed = Clone(clip);
        bool any = false;
        if (args.TryGetProperty("TrackId", out var track)) { changed.LayerIndex = ReadUInt32(track, "TrackId"); any = true; }
        if (args.TryGetProperty("SubLayerIndex", out var subLayer)) { changed.SubLayerIndex = ReadUInt32(subLayer, "SubLayerIndex"); any = true; }
        if (args.TryGetProperty("StartFrame", out var start)) { changed.StartFrame = ReadUInt32(start, "StartFrame"); any = true; }
        if (args.TryGetProperty("DurationFrames", out var duration)) { changed.Duration = ReadUInt32(duration, "DurationFrames"); any = true; }
        else if (args.TryGetProperty("Duration", out duration)) { changed.Duration = ReadUInt32(duration, "Duration"); any = true; }
        if (args.TryGetProperty("SourceStartFrame", out var sourceStart)) { changed.RelativeStartFrame = ReadUInt32(sourceStart, "SourceStartFrame"); any = true; }
        else if (args.TryGetProperty("RelativeStartFrame", out sourceStart)) { changed.RelativeStartFrame = ReadUInt32(sourceStart, "RelativeStartFrame"); any = true; }
        if (!any) throw new ArgumentException("SetupClipTiming requires at least one of StartFrame, SourceStartFrame/RelativeStartFrame, DurationFrames/Duration, TrackId, or SubLayerIndex.");
        ValidateTiming(changed, tracks);
        return changed;
    }

    public static ClipDraftDTO SetupGeometry(ClipDraftDTO clip, JsonElement args)
    {
        var changed = Clone(clip);
        bool any = false;
        if (args.TryGetProperty("StartingX", out var startingX)) { changed.StartingX = ReadInt32(startingX, "StartingX"); any = true; }
        if (args.TryGetProperty("StartingY", out var startingY)) { changed.StartingY = ReadInt32(startingY, "StartingY"); any = true; }
        if (args.TryGetProperty("XPixels", out var x)) { changed.TargetX = ReadInt32(x, "XPixels"); any = true; }
        else if (args.TryGetProperty("TargetX", out x)) { changed.TargetX = ReadInt32(x, "TargetX"); any = true; }
        if (args.TryGetProperty("YPixels", out var y)) { changed.TargetY = ReadInt32(y, "YPixels"); any = true; }
        else if (args.TryGetProperty("TargetY", out y)) { changed.TargetY = ReadInt32(y, "TargetY"); any = true; }
        if (args.TryGetProperty("WidthPixels", out var width))
        {
            changed.TargetWidth = ReadInt32(width, "WidthPixels");
            if (changed.TargetWidth <= 0) throw new ArgumentException("Invalid WidthPixels.");
            any = true;
        }
        else if (args.TryGetProperty("TargetWidth", out width))
        {
            changed.TargetWidth = ReadInt32(width, "TargetWidth");
            if (changed.TargetWidth <= 0) throw new ArgumentException("Invalid TargetWidth.");
            any = true;
        }
        if (args.TryGetProperty("HeightPixels", out var height))
        {
            changed.TargetHeight = ReadInt32(height, "HeightPixels");
            if (changed.TargetHeight <= 0) throw new ArgumentException("Invalid HeightPixels.");
            any = true;
        }
        else if (args.TryGetProperty("TargetHeight", out height))
        {
            changed.TargetHeight = ReadInt32(height, "TargetHeight");
            if (changed.TargetHeight <= 0) throw new ArgumentException("Invalid TargetHeight.");
            any = true;
        }
        if (args.TryGetProperty("RotationDegrees", out var rawRot) || args.TryGetProperty("Rotation", out rawRot))
        {
            var angle = ReadSingle(rawRot, "RotationDegrees");
            if (!float.IsFinite(angle)) throw new ArgumentException("Invalid rotation angle.");
            changed.Rotation = NormalizeAngle(angle);
            any = true;
        }
        if (args.TryGetProperty("Opacity", out var rawOpacity))
        {
            var opacity = ReadSingle(rawOpacity, "Opacity");
            if (!float.IsFinite(opacity) || opacity < 0f || opacity > 1f) throw new ArgumentException("Invalid opacity.");
            changed.Opacity = opacity;
            any = true;
        }
        if (!any) throw new ArgumentException("SetupClipGeometry requires at least one of StartingX, StartingY, XPixels/TargetX, YPixels/TargetY, WidthPixels/TargetWidth, HeightPixels/TargetHeight, RotationDegrees/Rotation, or Opacity.");
        return changed;
    }

    public static ClipDraftDTO SetPosition(ClipDraftDTO clip, JsonElement args)
    {
        var changed = Clone(clip);
        bool any = false;
        if (args.TryGetProperty("XPixels", out var x)) { changed.TargetX = ReadInt32(x, "XPixels"); any = true; }
        if (args.TryGetProperty("YPixels", out var y)) { changed.TargetY = ReadInt32(y, "YPixels"); any = true; }
        if (!any) throw new ArgumentException("A clip position update requires XPixels or YPixels.");
        return changed;
    }

    public static ClipDraftDTO SetSize(ClipDraftDTO clip, JsonElement args)
    {
        var changed = Clone(clip);
        bool any = false;
        if (args.TryGetProperty("WidthPixels", out var width))
        {
            changed.TargetWidth = ReadInt32(width, "WidthPixels");
            if (changed.TargetWidth <= 0) throw new ArgumentException("Invalid WidthPixels.");
            any = true;
        }
        if (args.TryGetProperty("HeightPixels", out var height))
        {
            changed.TargetHeight = ReadInt32(height, "HeightPixels");
            if (changed.TargetHeight <= 0) throw new ArgumentException("Invalid HeightPixels.");
            any = true;
        }
        if (!any) throw new ArgumentException("A clip size update requires WidthPixels or HeightPixels.");
        return changed;
    }

    public static ClipDraftDTO SetRotation(ClipDraftDTO clip, JsonElement args)
    {
        if (!args.TryGetProperty("RotationDegrees", out var raw) && !args.TryGetProperty("Rotation", out raw))
            throw new ArgumentException("A clip rotation update requires RotationDegrees or Rotation.");
        var angle = ReadSingle(raw, "RotationDegrees");
        if (!float.IsFinite(angle)) throw new ArgumentException("Invalid rotation angle.");
        var changed = Clone(clip);
        changed.Rotation = NormalizeAngle(angle);
        return changed;
    }

    public static ClipDraftDTO SetOpacity(ClipDraftDTO clip, JsonElement args)
    {
        if (!args.TryGetProperty("Opacity", out var raw)) throw new ArgumentException("A clip opacity update requires Opacity.");
        var opacity = ReadSingle(raw, "Opacity");
        if (!float.IsFinite(opacity) || opacity < 0f || opacity > 1f) throw new ArgumentException("Invalid opacity.");
        var changed = Clone(clip);
        changed.Opacity = opacity;
        return changed;
    }

    public static ClipDraftDTO Rename(ClipDraftDTO clip, JsonElement args)
    {
        if (!args.TryGetProperty("Name", out var raw) || raw.ValueKind != JsonValueKind.String)
            throw new ArgumentException("A clip rename requires Name.");
        var changed = Clone(clip);
        changed.Name = raw.GetString() ?? string.Empty;
        return changed;
    }

    public static ClipDraftDTO SetFilePath(ClipDraftDTO clip, JsonElement args)
    {
        if (!args.TryGetProperty("FilePath", out var raw) || raw.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new ArgumentException("A clip source update requires FilePath.");
        var changed = Clone(clip);
        changed.FilePath = raw.GetString();
        return changed;
    }

    public static ClipDraftDTO SetBindedSoundTrack(ClipDraftDTO clip, JsonElement args)
    {
        if (!args.TryGetProperty("BindedSoundTrack", out var raw) || raw.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new ArgumentException("A clip soundtrack binding update requires BindedSoundTrack.");
        var changed = Clone(clip);
        changed.BindedSoundTrack = raw.GetString() ?? string.Empty;
        return changed;
    }

    public static ClipDraftDTO SetMetadata(ClipDraftDTO clip, JsonElement args)
    {
        var changed = Clone(clip);
        changed.MetaData ??= new();
        bool any = false;

        if (args.TryGetProperty("Key", out var keyProp) || args.TryGetProperty("FieldId", out keyProp))
        {
            if (keyProp.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(keyProp.GetString()))
                throw new ArgumentException("Invalid metadata Key.");
            var key = keyProp.GetString()!;
            bool removed = args.TryGetProperty("Removed", out var remProp)
                && remProp.ValueKind == JsonValueKind.True;
            if (removed)
            {
                changed.MetaData.Remove(key);
                any = true;
            }
            else if (args.TryGetProperty("Value", out var valProp))
            {
                changed.MetaData[key] = valProp.Clone();
                any = true;
            }
            else if (args.TryGetProperty("ValueJson", out var valJsonProp))
            {
                if (valJsonProp.ValueKind == JsonValueKind.Null)
                {
                    using var nullDoc = JsonDocument.Parse("null");
                    changed.MetaData[key] = nullDoc.RootElement.Clone();
                }
                else if (valJsonProp.ValueKind == JsonValueKind.String)
                {
                    using var doc = JsonDocument.Parse(valJsonProp.GetString()!);
                    changed.MetaData[key] = doc.RootElement.Clone();
                }
                else
                {
                    changed.MetaData[key] = valJsonProp.Clone();
                }
                any = true;
            }
            else
            {
                throw new ArgumentException("A clip metadata update requires Value, ValueJson, or Removed=true.");
            }
        }

        if (args.TryGetProperty("Entries", out var entriesProp) || args.TryGetProperty("MetaData", out entriesProp))
        {
            if (entriesProp.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Invalid metadata Entries.");
            foreach (var prop in entriesProp.EnumerateObject())
            {
                changed.MetaData[prop.Name] = prop.Value.Clone();
                any = true;
            }
        }

        if (args.TryGetProperty("RemoveKeys", out var removeKeysProp))
        {
            if (removeKeysProp.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("Invalid RemoveKeys.");
            foreach (var item in removeKeysProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(item.GetString()))
                    throw new ArgumentException("Invalid key in RemoveKeys.");
                changed.MetaData.Remove(item.GetString()!);
                any = true;
            }
        }

        if (!any) throw new ArgumentException("SetClipMetadata requires Key/FieldId, Entries/MetaData, or RemoveKeys.");
        return changed;
    }

    public static ClipDraftDTO ReorderEffectProviders(ClipDraftDTO clip, JsonElement args)
    {
        if (!args.TryGetProperty("ProviderOrder", out var orderProp) && !args.TryGetProperty("ProviderIds", out orderProp))
            throw new ArgumentException("ReorderClipEffectProviders requires ProviderOrder or ProviderIds.");
        if (orderProp.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Invalid ProviderOrder.");

        var order = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var item in orderProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id))
                throw new ArgumentException("Invalid provider id in ProviderOrder.");
            if (!seen.Add(id))
                throw new ArgumentException($"Duplicate provider id '{id}' in ProviderOrder.");
            order.Add(id);
        }

        var changed = Clone(clip);
        var current = changed.EffectProviders ?? [];
        if (current.Length != order.Count)
            throw new ArgumentException("ProviderOrder length must match the clip's EffectProviders count.");
        var byId = current.ToDictionary(p => p.Id);
        var reordered = new EffectProviderJSONStructure[order.Count];
        for (int i = 0; i < order.Count; i++)
        {
            if (!byId.TryGetValue(order[i], out var provider))
                throw new ArgumentException($"Effect provider '{order[i]}' was not found on clip.");
            reordered[i] = provider;
        }
        changed.EffectProviders = reordered;
        return changed;
    }

    private static ClipDraftDTO Clone(ClipDraftDTO clip) => Decode<ClipDraftDTO>(Encode(clip));

    private static void ValidateTiming(ClipDraftDTO clip, IReadOnlySet<int> tracks)
    {
        if (clip.Duration == 0 || clip.LayerIndex > int.MaxValue || !tracks.Contains((int)clip.LayerIndex)
            || (ulong)clip.StartFrame + clip.Duration > uint.MaxValue)
            throw new ArgumentException("Invalid clip track or timing.");
    }

    private static int ReadInt32(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number : throw new ArgumentException($"Invalid {name}.");

    private static uint ReadUInt32(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) && number >= 0 && number <= uint.MaxValue
            ? (uint)number : throw new ArgumentException($"Invalid {name}.");

    private static float ReadSingle(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)
            && Math.Abs(number) <= float.MaxValue ? (float)number : throw new ArgumentException($"Invalid {name}.");

    private static float NormalizeAngle(float angle)
    {
        angle %= 360f;
        return angle < 0 ? angle + 360f : angle;
    }

    public static uint? AvailableSourceLength(ClipDraftDTO clip, uint fps) => !clip.IsInfiniteLength && clip.SourceDuration is > 0 and <= uint.MaxValue
        ? ClipTiming.AvailableSourceLength((uint)clip.SourceDuration.Value, clip.ClipType == ClipMode.VideoClip ? clip.FrameTime : 0,
            fps, clip.RelativeStartFrame) : null;

    public static uint EffectiveDuration(ClipDraftDTO clip, uint fps, IProjectEditingRuntime? runtime)
    {
        var speed = runtime?.ResolveSpeed(clip);
        using var lifetime = speed as IDisposable;
        return ClipTiming.EffectiveDuration(clip.Duration, speed, AvailableSourceLength(clip, fps));
    }

    public static void NormalizeFrameSemantics(ClipDraftDTO clip, uint fps, double? secondsPerFrame = null)
    {
        fps = fps > 0 ? fps : 30;
        var data = clip.MetaData ??= new();
        data[ClipDraftDTO.ProjectFrameRateMetaKey] = fps;
        _ = long.TryParse(data.GetValueOrDefault(ClipDraftDTO.FrameSemanticVersionMetaKey)?.ToString(), out long version);
        data[ClipDraftDTO.FrameSemanticVersionMetaKey] = ClipDraftDTO.CurrentFrameSemanticVersion;
        var ratio = clip.FrameTime / (secondsPerFrame ?? 1d / fps);
        if (version >= ClipDraftDTO.CurrentFrameSemanticVersion || clip.ClipType != ClipMode.VideoClip
            || clip.SourceDuration is not (> 0 and <= uint.MaxValue) || !double.IsFinite(ratio) || ratio <= 0 || Math.Abs(ratio - 1) < 0.0001)
            return;
        uint maximum = Convert((uint)clip.SourceDuration.Value);
        clip.SourceDuration = maximum;
        clip.RelativeStartFrame = Math.Min(clip.RelativeStartFrame, maximum - 1);
        clip.Duration = Math.Min(Convert(Math.Max(1, clip.Duration)), maximum - clip.RelativeStartFrame);

        uint Convert(uint frames) =>
            (uint)Math.Clamp(Math.Round(frames * ratio, MidpointRounding.AwayFromZero), 1, uint.MaxValue);
    }

    public static IReadOnlyList<Guid> GroupMembers(object? value)
    {
        IEnumerable<string?> ids = value switch
        {
            null => [],
            JsonElement { ValueKind: JsonValueKind.Array } json =>
                json.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()),
            IEnumerable<Guid> guids => guids.Select(id => id.ToString()),
            IEnumerable<object> objects => objects.Select(item => item?.ToString()),
            _ => [value.ToString()]
        };
        return ids.Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
    }

    public static object? ReadPlacement(DraftStructureJSON draft, Guid id)
    {
        if (draft.Clips.FirstOrDefault(c => c.Id == id) is { } clip)
            return Describe(clip.LayerIndex, clip.SubLayerIndex, clip.StartFrame, clip.Duration, clip.RelativeStartFrame);
        var audio = draft.SoundTracks.FirstOrDefault(t => Guid.TryParse(t.Id, out var trackId) && trackId == id);
        return audio is null ? null : Describe(audio.LayerIndex, audio.SubLayerIndex, audio.StartFrame, audio.Duration, audio.RelativeStartFrame);

        object Describe(uint track, uint layer, uint start, uint duration, uint sourceStart)
            => new { ClipId = id, TrackId = track, SubLayerIndex = layer, StartFrame = start, DurationFrames = duration, SourceStartFrame = sourceStart };
    }

    internal static Guid[] Split(ProjectEditWorkspace workspace, ClipDraftDTO clip, uint frame, IProjectEditingRuntime? runtime,
        string root, IReadOnlyDictionary<string, AssetItem> globalAssets)
    {
        if (clip.ClipType == ClipMode.MarkingClip || Flag(clip.MetaData, "ExtendToWholeDraft"))
            throw new ArgumentException("A clip group or a full-draft clip cannot be split.");
        var speed = runtime?.ResolveSpeed(clip);
        using var speedLifetime = speed as IDisposable;
        var timing = TimelineTiming.Split(new(clip.StartFrame, clip.Duration, clip.RelativeStartFrame), frame,
            speed, AvailableSourceLength(clip, workspace.Project.TargetFrameRate));
        var right = Decode<ClipDraftDTO>(Encode(clip));
        right.Id = Guid.NewGuid();
        right.Name += " (2)";
        right.BindedSoundTrack = "";
        (clip.StartFrame, clip.Duration, clip.RelativeStartFrame) = (timing.Left.Start, timing.Left.Length, timing.Left.SourceStart);
        (right.StartFrame, right.Duration, right.RelativeStartFrame) = (timing.Right.Start, timing.Right.Length, timing.Right.SourceStart);
        right.EffectProviders = right.EffectProviders?.Where(p => OnSplitSide(p, TransformSide.Right)).ToArray();
        clip.EffectProviders = clip.EffectProviders?.Where(p => OnSplitSide(p, TransformSide.Left)).ToArray();
        workspace.Draft.Clips = [.. workspace.Draft.Clips, right];
        SyncAudio(workspace, clip, runtime, root, globalAssets);
        SyncAudio(workspace, right, runtime, root, globalAssets);
        return [clip.Id, right.Id];
    }

    internal static void Remove(ProjectEditWorkspace workspace, Guid id)
    {
        var clip = workspace.Clip(id);
        var draft = workspace.Draft;
        if (clip.ClipType == ClipMode.MarkingClip && clip.MetaData?.ContainsKey(GroupIds) == true)
        {
            _ = Ungroup(workspace, clip);
            return;
        }
        if (Guid.TryParse(clip.MetaData?.GetValueOrDefault(AudioSource)?.ToString(), out Guid videoId)
            && draft.Clips.FirstOrDefault(c => c.Id == videoId) is { } video)
        {
            video.BindedSoundTrack = "";
            (video.MetaData ??= new())[AudioDetached] = true;
        }
        Guid.TryParse(clip.BindedSoundTrack, out Guid bound);
        draft.Clips = draft.Clips.Where(c => c.Id != id && (bound == Guid.Empty || c.Id != bound)).ToArray();
        draft.SoundTracks = draft.SoundTracks.Where(t => t.Id != clip.BindedSoundTrack).ToArray();
        foreach (var current in draft.Clips)
            current.EffectProviders = current.EffectProviders?.Where(p =>
                !Guid.TryParse(p.MetaData?.GetValueOrDefault(TransformNextKey)?.ToString(), out Guid next) || next != id).ToArray();
    }

    internal static object RemoveTrack(ProjectEditWorkspace workspace, int track)
    {
        if (!workspace.Tracks.Remove(track)) throw new KeyNotFoundException("Track not found.");
        var draft = workspace.Draft;
        var removed = draft.Clips.Where(c => c.LayerIndex == track).OrderBy(c => c.ClipType == ClipMode.MarkingClip)
            .Select(c => c.Id).ToArray();
        var removedAudio = draft.SoundTracks.Where(t => t.LayerIndex == track && Guid.TryParse(t.Id, out _))
            .Select(t => Guid.Parse(t.Id)).ToArray();
        foreach (var id in removed)
            if (draft.Clips.Any(c => c.Id == id)) Remove(workspace, id);
        draft.SoundTracks = draft.SoundTracks.Where(t => t.LayerIndex != track).ToArray();
        var indices = TimelineTiming.TrackIndices(workspace.Tracks);
        foreach (var clip in draft.Clips)
        {
            clip.LayerIndex = Map(clip.LayerIndex);
            clip.SubLayerIndex = Map(clip.SubLayerIndex);
        }
        foreach (var audio in draft.SoundTracks)
        {
            audio.LayerIndex = Map(audio.LayerIndex);
            audio.SubLayerIndex = Map(audio.SubLayerIndex);
        }
        draft.MutedTracks = (draft.MutedTracks ?? []).Where(t => t != track).Select(Map).ToHashSet();
        ProjectAnnotations.RemapTracks(workspace.Project.Properties, indices);
        workspace.Tracks.Clear();
        workspace.Tracks.UnionWith(indices.Values);
        return new { TrackId = track, RemovedClipIds = removed.Concat(removedAudio).Distinct().ToArray(), Tracks = workspace.Tracks.Order().ToArray() };

        uint Map(uint index) => indices.TryGetValue((int)index, out int result) ? (uint)result : index;
    }

    internal static Guid Join(ProjectEditWorkspace workspace, IEnumerable<Guid> ids, string name, IProjectEditingRuntime? runtime)
    {
        var children = ids.Distinct().Select(workspace.Clip).ToArray();
        if (children.Length < 2 || children.Any(c => !c.ShouldDisplayInUI || c.ClipType == ClipMode.MarkingClip)
            || children.Select(c => c.LayerIndex >= ClipLayerOrder.SubTrackOffset).Distinct().Count() != 1)
            throw new ArgumentException("Select at least two visible clips on compatible tracks.");
        uint start = children.Min(c => c.StartFrame), track = children.Min(c => c.LayerIndex);
        uint end = checked((uint)children.Max(c => (ulong)c.StartFrame + EffectiveDuration(c, workspace.Project.TargetFrameRate, runtime)));
        var marker = new ClipDraftDTO
        {
            Id = Guid.NewGuid(), Name = name, FromPlugin = BuiltInPlugin, TypeName = nameof(ClipMode.MarkingClip),
            StartFrame = start, Duration = end - start, ClipType = ClipMode.MarkingClip, LayerIndex = track, SubLayerIndex = track,
            IsInfiniteLength = true, FrameTime = 1f / workspace.Project.TargetFrameRate, SecondPerFrameRatio = 1,
            TargetWidth = workspace.Project.RelativeWidth, TargetHeight = workspace.Project.RelativeHeight,
            MetaData = new() { [GroupIds] = children.Select(c => c.Id).ToArray(), ["IsGroupingMarker"] = true }
        };
        if (children.All(c => c.ClipType == ClipMode.VectorComponentClip) && runtime is not null)
        {
            var copies = Decode<ClipDraftDTO[]>(Encode(children.OrderBy(c => c.LayerIndex).ThenBy(c => c.SubLayerIndex).ToArray()));
            foreach (var child in copies) child.StartFrame -= start;
            marker.ClipType = ClipMode.VectorComponentClip;
            marker.TypeName = nameof(ClipMode.VectorComponentClip);
            marker.LayerIndex = marker.SubLayerIndex = children.Max(c => c.LayerIndex);
            marker.TargetX = children.Min(c => c.TargetX);
            marker.TargetY = children.Min(c => c.TargetY);
            marker.TargetWidth = Math.Max(1, children.Max(c => c.TargetX + c.TargetWidth) - marker.TargetX);
            marker.TargetHeight = Math.Max(1, children.Max(c => c.TargetY + c.TargetHeight) - marker.TargetY);
            int width = workspace.Project.RelativeWidth, height = workspace.Project.RelativeHeight;
            marker.MetaData = new()
            {
                ["VectorClip.Children"] = Encode(copies), ["VectorClip.SourceLength"] = marker.Duration,
                [VectorClipEditing.ViewportKey] = new[] { marker.TargetX, marker.TargetY, marker.TargetWidth, marker.TargetHeight },
                [VectorClipEditing.CanvasWidthKey] = width, [VectorClipEditing.CanvasHeightKey] = height
            };
            VectorClipEditing.SetDefinition(workspace.Project, marker, [runtime.CreateVectorGroup(name,
                (marker.TargetX + marker.TargetWidth / 2f) / width, (marker.TargetY + marker.TargetHeight / 2f) / height,
                marker.TargetWidth / (float)width, marker.TargetHeight / (float)height)], updateBounds: false, runtime);
            var childIds = children.Select(c => c.Id).ToHashSet();
            workspace.Draft.Clips = [.. workspace.Draft.Clips.Where(c => !childIds.Contains(c.Id)), marker];
            return marker.Id;
        }
        foreach (var clip in children)
        {
            clip.SubLayerIndex = clip.LayerIndex;
            clip.LayerIndex = track;
            clip.ShouldDisplayInUI = false;
            UpdateBoundTrackPlacement(workspace, clip);
        }
        workspace.Draft.Clips = [.. workspace.Draft.Clips, marker];
        return marker.Id;
    }

    internal static Guid[] Ungroup(ProjectEditWorkspace workspace, ClipDraftDTO marker, IProjectEditingRuntime? runtime = null,
        string root = "")
    {
        if (runtime is not null && marker.ClipType is ClipMode.VectorComponentClip or ClipMode.ProjectReferenceClip)
        {
            var detached = marker.ClipType == ClipMode.ProjectReferenceClip
                ? runtime.DetachProjectReference(marker, workspace.Project, root)
                : new DraftStructureJSON { Clips = runtime.ExpandVectorGroup(marker, workspace.Project).ToArray() };
            var existing = workspace.Draft.Clips.Where(c => c.Id != marker.Id).Select(c => c.Id).ToHashSet();
            foreach (var item in detached.Clips)
            {
                if (!existing.Add(item.Id))
                {
                    if (marker.ClipType == ClipMode.ProjectReferenceClip) throw new InvalidOperationException("Detached clip ID collision.");
                    item.Id = Guid.NewGuid();
                    existing.Add(item.Id);
                }
                workspace.Tracks.Add((int)item.LayerIndex);
            }
            foreach (var item in detached.SoundTracks)
            {
                if (workspace.Draft.SoundTracks.Any(t => t.Id == item.Id)
                    || Guid.TryParse(item.Id, out var id) && !existing.Add(id))
                    throw new InvalidOperationException("Detached soundtrack ID collision.");
                workspace.Tracks.Add((int)item.LayerIndex);
            }
            workspace.Draft.Clips = [.. workspace.Draft.Clips.Where(c => c.Id != marker.Id), .. detached.Clips];
            workspace.Draft.SoundTracks = [.. workspace.Draft.SoundTracks, .. detached.SoundTracks];
            return detached.Clips.Select(c => c.Id).Concat(detached.SoundTracks.Select(t => Guid.Parse(t.Id))).ToArray();
        }
        if (marker.ClipType != ClipMode.MarkingClip || marker.MetaData?.TryGetValue(GroupIds, out var members) != true)
            throw new ArgumentException("Clip is not a timeline clip group.");
        var ids = GroupMembers(members).ToHashSet();
        var restored = new List<Guid>();
        foreach (var clip in workspace.Draft.Clips.Where(c => ids.Contains(c.Id)))
        {
            clip.LayerIndex = workspace.Tracks.Contains((int)clip.SubLayerIndex) ? clip.SubLayerIndex : marker.LayerIndex;
            clip.ShouldDisplayInUI = true;
            UpdateBoundTrackPlacement(workspace, clip);
            restored.Add(clip.Id);
        }
        workspace.Draft.Clips = workspace.Draft.Clips.Where(c => c.Id != marker.Id).ToArray();
        return restored.ToArray();
    }

    internal static void SyncAudio(ProjectEditWorkspace workspace, ClipDraftDTO video, IProjectEditingRuntime? runtime,
        string root, IReadOnlyDictionary<string, AssetItem> globalAssets)
    {
        if (video.ClipType != ClipMode.VideoClip || Flag(video.MetaData, AudioDetached)) return;
        if (UpdateBoundTrackPlacement(workspace, video) || runtime is null || string.IsNullOrWhiteSpace(video.FilePath)
            || video.FilePath.StartsWith('#') || ProjectReferencePart.Read(video.MetaData) is not null) return;
        var source = video.FilePath.StartsWith('$')
            ? workspace.Assets.FirstOrDefault(a => a.AssetId == video.FilePath[1..])?.Path ?? globalAssets.GetValueOrDefault(video.FilePath[1..])?.Path
            : video.FilePath;
        if (string.IsNullOrWhiteSpace(source)) return;
        source = ProjectAssetFile.ResolvePath(source, root);
        source = workspace.PendingFiles.GetValueOrDefault(source, source);
        var data = video.MetaData ??= new();
        bool hasAudio = data.GetValueOrDefault("AudioProbeSource")?.ToString() == video.FilePath
            ? Flag(data, "AudioProbeHasStream") : File.Exists(source) && runtime.HasAudioStream(source);
        data["AudioProbeSource"] = video.FilePath;
        data["AudioProbeHasStream"] = hasAudio;
        if (!hasAudio) return;
        video.BindedSoundTrack = Guid.NewGuid().ToString();
        workspace.Draft.SoundTracks = [.. workspace.Draft.SoundTracks, new SoundtrackDTO
        {
            Id = video.BindedSoundTrack, Name = video.Name + "'s Audio", TrackType = TrackMode.NormalTrack, TypeName = "NormalTrack",
            FromPlugin = video.FromPlugin, FilePath = video.FilePath, StartFrame = video.StartFrame, RelativeStartFrame = video.RelativeStartFrame,
            Duration = video.Duration, LayerIndex = video.LayerIndex, SubLayerIndex = video.SubLayerIndex,
            ShouldDisplayInUI = video.ShouldDisplayInUI, SecondPerFrameRatio = 1,
            MetaData = new() { [GeneratedAudio] = true, [AudioSource] = video.Id.ToString(), ["Enabled"] = true, ["Volume"] = 1f }
        }];
    }

    private static bool UpdateBoundTrackPlacement(ProjectEditWorkspace workspace, ClipDraftDTO video)
    {
        if (string.IsNullOrWhiteSpace(video.BindedSoundTrack)) return false;
        var draft = workspace.Draft;
        if (Guid.TryParse(video.BindedSoundTrack, out Guid id) && draft.Clips.FirstOrDefault(c => c.Id == id) is { } wrapped)
        {
            if (Flag(wrapped.MetaData, GeneratedAudio))
            {
                wrapped.FilePath = video.FilePath;
                wrapped.StartFrame = video.StartFrame;
                wrapped.RelativeStartFrame = video.RelativeStartFrame;
                wrapped.Duration = video.Duration;
                wrapped.LayerIndex = video.LayerIndex;
                wrapped.SubLayerIndex = video.SubLayerIndex;
                wrapped.ShouldDisplayInUI = video.ShouldDisplayInUI;
            }
            return true;
        }
        int index = Array.FindIndex(draft.SoundTracks, t => t.Id == video.BindedSoundTrack);
        if (index < 0) return false;
        var audio = draft.SoundTracks[index];
        if (Flag(audio.MetaData, GeneratedAudio))
            draft.SoundTracks[index] = new()
            {
                Id = audio.Id, Name = audio.Name, FromPlugin = audio.FromPlugin, TrackType = audio.TrackType, TypeName = audio.TypeName,
                FilePath = video.FilePath, StartFrame = video.StartFrame, RelativeStartFrame = video.RelativeStartFrame, Duration = video.Duration,
                LayerIndex = video.LayerIndex, SubLayerIndex = video.SubLayerIndex, ShouldDisplayInUI = video.ShouldDisplayInUI,
                SecondPerFrameRatio = audio.SecondPerFrameRatio, EffectProviders = audio.EffectProviders, Effects = audio.Effects, MetaData = audio.MetaData
            };
        return true;
    }

    private static bool OnSplitSide(EffectProviderJSONStructure provider, TransformSide side) =>
        provider.MetaData?.TryGetValue(TransformSideKey, out var value) != true
        || Enum.TryParse<TransformSide>(value?.ToString(), true, out var actual) && actual == side;

    private static bool Flag(Dictionary<string, object>? data, string key) =>
        bool.TryParse(data?.GetValueOrDefault(key)?.ToString(), out bool flag) && flag;
}
