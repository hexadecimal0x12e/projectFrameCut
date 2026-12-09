using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using projectFrameCut.Editing;

namespace projectFrameCut.PowerShell;

/// <summary>
/// Local editable copy of the project state owned by the editing server. Every write builds a new
/// document and hands it back to the editing server with <c>ApplyDraftState</c>, so the server keeps
/// ownership of validation, saving and history.
/// </summary>
internal sealed class ProjectDocument
{
    internal const int SubTrackOffset = 10000;
    internal const string InternalPluginId = "projectFrameCut.Render.Plugins.InternalPluginBase";
    internal const string ProjectFrameRateKey = "__ProjectFrameRate";
    internal const string FrameSemanticVersionKey = "__ClipFrameSemanticVersion";
    internal const int FrameSemanticVersion = 2;

    internal static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        PropertyNameCaseInsensitive = true,
    };

    internal static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };
    internal static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    internal ProjectDocument(JsonObject project, JsonObject timeline, JsonArray assets)
    {
        Project = project;
        Timeline = timeline;
        Assets = assets;
    }

    internal JsonObject Project { get; }
    internal JsonObject Timeline { get; }
    internal JsonArray Assets { get; }
    internal string ProjectRoot { get; set; } = "";
    internal Guid SnapshotId { get; set; }
    internal long Revision { get; set; }
    internal Guid EditingSessionId { get; set; }
    internal bool IsDirty { get; set; }
    internal HashSet<int> ExtraTracks { get; } = [];

    internal static ProjectDocument Load(EditingProjectState state)
    {
        var document = new ProjectDocument(ParseObject(state.ProjectJson, "project"),
            ParseObject(state.TimelineJson, "timeline"), ParseArray(state.AssetsJson, "assets"))
        {
            ProjectRoot = state.ProjectRoot,
            SnapshotId = state.Version?.SnapshotId ?? Guid.Empty,
            Revision = state.Version?.Revision ?? 0,
            EditingSessionId = state.Version?.SessionId ?? Guid.Empty,
            IsDirty = state.Version?.IsDirty ?? false,
        };
        foreach (var clip in document.Clips.OfType<JsonObject>()) document.ExtraTracks.Add(GetInt(clip, "LayerIndex"));
        foreach (var track in document.SoundTracks.OfType<JsonObject>()) document.ExtraTracks.Add(GetInt(track, "LayerIndex"));
        return document;
    }

    internal ProjectDocument Copy() => new(
        (JsonObject)Project.DeepClone(), (JsonObject)Timeline.DeepClone(), (JsonArray)Assets.DeepClone())
    {
        ProjectRoot = ProjectRoot,
        SnapshotId = SnapshotId,
        Revision = Revision,
        EditingSessionId = EditingSessionId,
        IsDirty = IsDirty,
    };

    internal void UpdateFrom(EditingProjectState state)
    {
        Project.Clear();
        foreach (var pair in ParseObject(state.ProjectJson, "project")) Project[pair.Key] = pair.Value?.DeepClone();
        Timeline.Clear();
        foreach (var pair in ParseObject(state.TimelineJson, "timeline")) Timeline[pair.Key] = pair.Value?.DeepClone();
        Assets.Clear();
        foreach (var asset in ParseArray(state.AssetsJson, "assets")) Assets.Add(asset?.DeepClone());
        ProjectRoot = state.ProjectRoot;
        SnapshotId = state.Version?.SnapshotId ?? SnapshotId;
        Revision = state.Version?.Revision ?? Revision;
        EditingSessionId = state.Version?.SessionId ?? EditingSessionId;
        IsDirty = state.Version?.IsDirty ?? IsDirty;
        ExtraTracks.Clear();
        foreach (var clip in Clips.OfType<JsonObject>()) ExtraTracks.Add(GetInt(clip, "LayerIndex"));
        foreach (var track in SoundTracks.OfType<JsonObject>()) ExtraTracks.Add(GetInt(track, "LayerIndex"));
        NormalizeTransformStages();
    }

    internal void NormalizeTransformStages()
    {
        foreach (var clip in AllClips())
        {
            if (GetArray(clip, "EffectProviders") is not { } providers) continue;
            foreach (var provider in providers.OfType<JsonObject>())
            {
                if (GetObject(provider, "MetaData") is not { } metadata || !metadata.ContainsKey("TransformSide")) continue;
                var typeName = GetString(provider, "TypeName") ?? "";
                provider["Stage"] = typeName.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) ? 103 : 104;
            }
        }
    }

    internal void UpdateFrom(ProjectEditResponse response)
    {
        if (response.State is { } state) UpdateFrom(state);
    }

    internal string EncodeTimeline() => Timeline.ToJsonString(Options);
    internal string EncodeProject() => Project.ToJsonString(Options);
    internal string EncodeAssets() => Assets.ToJsonString(Options);

    internal void RefreshDerivedState()
    {
        NormalizeTransformStages();
        uint visual = 0, audio = 0;
        foreach (var clip in Clips.OfType<JsonObject>())
        {
            uint start = GetUInt(clip, "StartFrame"), duration = GetUInt(clip, "Duration");
            uint end = (uint)Math.Min((ulong)start + duration, uint.MaxValue);
            int type = GetInt(clip, "ClipType");
            if (type == (int)ClipType.AudioClip) audio = Math.Max(audio, end);
            else if (type != (int)ClipType.MarkingClip) visual = Math.Max(visual, end);
        }
        foreach (var track in SoundTracks.OfType<JsonObject>())
            audio = Math.Max(audio, (uint)Math.Min((ulong)GetUInt(track, "StartFrame") + GetUInt(track, "Duration"), uint.MaxValue));
        Timeline["Duration"] = visual;
        Timeline["AudioDuration"] = audio;
    }

    internal ApplyDraftStateRequest CreateDraft(string changeReason, string clientName, bool noSave, bool autoSave = false)
    {
        RefreshDerivedState();
        return new ApplyDraftStateRequest
        {
        ProjectJson = EncodeProject(),
        TimelineJson = EncodeTimeline(),
        AssetsJson = EncodeAssets(),
        NoSave = noSave,
        AutoSave = autoSave,
        UseServerAssets = true,
        RenderDuration = RenderDuration(),
            Change = string.IsNullOrWhiteSpace(changeReason) ? null : new EditingChange
            {
                ChangeReason = changeReason.Trim(),
                Detail = $"PowerShell {clientName}",
                OperatorName = clientName,
            },
        };
    }

    internal uint RenderDuration()
    {
        ulong duration = 0;
        foreach (var clip in Clips.OfType<JsonObject>())
        {
            if (GetInt(clip, "ClipType") == (int)ClipType.MarkingClip) continue;
            duration = Math.Max(duration, (ulong)GetUInt(clip, "StartFrame") + GetUInt(clip, "Duration"));
        }
        return (uint)Math.Min(duration, uint.MaxValue);
    }

    internal uint FrameRate()
    {
        uint fps = GetUInt(Project, "TargetFrameRate", 0);
        return fps > 0 ? fps : 30;
    }

    internal int ProjectWidth() => Math.Max(1, GetInt(Project, "RelativeWidth", 1920));
    internal int ProjectHeight() => Math.Max(1, GetInt(Project, "RelativeHeight", 1080));
    internal string ProjectName() => GetString(Project, "ProjectName") ?? Path.GetFileName(ProjectRoot.TrimEnd('\\', '/'));

    internal JsonArray Clips => GetArray(Timeline, "Clips") ?? (JsonArray)(Timeline["Clips"] = new JsonArray());
    internal JsonArray SoundTracks => GetArray(Timeline, "SoundTracks") ?? (JsonArray)(Timeline["SoundTracks"] = new JsonArray());

    internal IEnumerable<JsonObject> AllClips()
    {
        foreach (var clip in Clips.OfType<JsonObject>()) yield return clip;
        foreach (var track in SoundTracks.OfType<JsonObject>())
            if (Guid.TryParse(GetString(track, "Id"), out _)) yield return WrapSoundtrack(track);
    }

    internal static JsonObject WrapSoundtrack(JsonObject track)
    {
        var wrapper = new JsonObject();
        foreach (var (key, value) in track) wrapper[key] = value?.DeepClone();
        wrapper["ClipType"] = (int)ClipType.AudioClip;
        wrapper["BindedSoundTrack"] = "";
        wrapper["IsInfiniteLength"] = true;
        return wrapper;
    }

    internal JsonObject? FindClip(Guid id) => Clips.OfType<JsonObject>().FirstOrDefault(clip => GetGuid(clip, "Id") == id)
        ?? SoundTracks.OfType<JsonObject>().Where(track => GetGuid(track, "Id") == id)
            .Select(WrapSoundtrack).FirstOrDefault();

    internal JsonObject RequireClip(Guid id) => FindClip(id) ?? throw new KeyNotFoundException("Clip not found.");

    internal JsonObject? FindRealClip(Guid id) => Clips.OfType<JsonObject>().FirstOrDefault(clip => GetGuid(clip, "Id") == id);

    internal JsonObject? FindRealSoundTrack(Guid id) => SoundTracks.OfType<JsonObject>().FirstOrDefault(track => GetGuid(track, "Id") == id);

    internal JsonObject RequireEditableClip(Guid id)
        => FindRealClip(id) ?? FindRealSoundTrack(id) ?? throw new KeyNotFoundException("Clip not found.");

    internal JsonObject AddClip(JsonObject clip)
    {
        Clips.Add(clip);
        ExtraTracks.Add(GetInt(clip, "LayerIndex"));
        return clip;
    }

    internal void RemoveClip(Guid id)
    {
        for (int i = Clips.Count - 1; i >= 0; i--)
            if (Clips[i] is JsonObject clip && GetGuid(clip, "Id") == id) Clips.RemoveAt(i);
    }

    internal IEnumerable<int> TrackIds() => ExtraTracks
        .Concat(Clips.OfType<JsonObject>().Select(c => GetInt(c, "LayerIndex")))
        .Concat(SoundTracks.OfType<JsonObject>().Select(c => GetInt(c, "LayerIndex")))
        .Where(t => t >= 0).Distinct().Order();

    internal bool HasTrack(int track) => TrackIds().Contains(track);

    internal JsonObject? FindAsset(string assetId) => Assets.OfType<JsonObject>()
        .FirstOrDefault(asset => string.Equals(GetString(asset, "AssetId"), assetId, StringComparison.Ordinal));

    internal JsonObject RequireAsset(string assetId) => FindAsset(assetId) ?? throw new KeyNotFoundException("Asset not found.");

    internal JsonObject? FindSoundTrack(Guid id) => SoundTracks.OfType<JsonObject>()
        .FirstOrDefault(track => Guid.TryParse(GetString(track, "Id"), out var value) && value == id);

    internal JsonObject? FindAudioClipLike(Guid id) => FindClip(id) ?? FindSoundTrack(id);

    internal static JsonObject NewClip(string name, int clipType, int trackId, uint startFrame, uint duration, int width, int height, uint frameRate)
    {
        var clip = new JsonObject
        {
            ["FromPlugin"] = InternalPluginId,
            ["ClipType"] = clipType,
            ["TypeName"] = "",
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["Name"] = name,
            ["BindedSoundTrack"] = "",
            ["LayerIndex"] = trackId,
            ["SubLayerIndex"] = trackId,
            ["StartFrame"] = startFrame,
            ["RelativeStartFrame"] = 0,
            ["Duration"] = duration,
            ["FrameTime"] = 1f / Math.Max(1, frameRate),
            ["SecondPerFrameRatio"] = 1,
            ["SourceDuration"] = null,
            ["IsInfiniteLength"] = true,
            ["ShouldDisplayInUI"] = true,
            ["TargetWidth"] = width,
            ["TargetHeight"] = height,
            ["TargetX"] = 0,
            ["TargetY"] = 0,
            ["Rotation"] = 0,
            ["Opacity"] = 1,
            ["StartingX"] = 0,
            ["StartingY"] = 0,
            ["Effects"] = new JsonArray(),
            ["EffectProviders"] = new JsonArray(),
            [ProjectFrameRateKey] = frameRate,
            [FrameSemanticVersionKey] = FrameSemanticVersion,
        };
        return clip;
    }

    internal static object? ReadNode(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => obj.ToDictionary(pair => pair.Key, pair => ReadNode(pair.Value)),
        JsonArray array => array.Select(ReadNode).ToArray(),
        JsonValue value => ReadValue(value),
        _ => node.ToJsonString(),
    };

    private static object? ReadValue(JsonValue value)
    {
        if (value.TryGetValue<bool>(out var boolean)) return boolean;
        if (value.TryGetValue<long>(out var integer) && integer is >= int.MinValue and <= int.MaxValue) return (int)integer;
        if (value.TryGetValue<long>(out integer)) return integer;
        if (value.TryGetValue<double>(out var number)) return number;
        if (value.TryGetValue<string>(out var text)) return text;
        return value.ToJsonString();
    }

    internal static JsonObject ParseObject(string json, string what)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException($"The editing server returned an empty {what} document.");
        return JsonNode.Parse(json, NodeOptions, DocumentOptions) as JsonObject
            ?? throw new InvalidDataException($"The editing server returned an invalid {what} document.");
    }

    internal static JsonArray ParseArray(string json, string what)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonArray();
        return JsonNode.Parse(json, NodeOptions, DocumentOptions) as JsonArray
            ?? throw new InvalidDataException($"The editing server returned an invalid {what} document.");
    }

    internal static T? Deserialize<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Options);

    internal static JsonNode? Parse(string json) => JsonNode.Parse(json, NodeOptions, DocumentOptions);

    internal static string? GetString(JsonObject? obj, string name) => obj is not null && obj.TryGetPropertyValue(name, out var node) ? AsString(node) : null;
    internal static string? AsString(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text;
            return value.ToJsonString().Trim('"');
        }
        return node.ToJsonString();
    }

    internal static int GetInt(JsonObject? obj, string name, int fallback = 0)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node)) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var integer)) return integer;
            if (value.TryGetValue<long>(out var longValue)) return checked((int)longValue);
            if (value.TryGetValue<double>(out var number)) return (int)number;
            if (value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return fallback;
    }

    internal static uint GetUInt(JsonObject? obj, string name, uint fallback = 0)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node)) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<uint>(out var integer)) return integer;
            if (value.TryGetValue<long>(out var longValue)) return (uint)Math.Clamp(longValue, 0, uint.MaxValue);
            if (value.TryGetValue<double>(out var number)) return (uint)Math.Clamp(number, 0, uint.MaxValue);
            if (value.TryGetValue<string>(out var text) && uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return fallback;
    }

    internal static long GetLong(JsonObject? obj, string name, long fallback = 0)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node)) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var integer)) return integer;
            if (value.TryGetValue<double>(out var number)) return (long)number;
            if (value.TryGetValue<string>(out var text) && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return fallback;
    }

    internal static double GetDouble(JsonObject? obj, string name, double fallback = 0)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node)) return fallback;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number)) return number;
            if (value.TryGetValue<long>(out var integer)) return integer;
            if (value.TryGetValue<string>(out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return fallback;
    }

    internal static bool GetBool(JsonObject? obj, string name, bool fallback = false)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node)) return fallback;
        return AsBool(node, fallback);
    }

    internal static bool AsBool(JsonNode? node, bool fallback = false)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var boolean)) return boolean;
            if (value.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed)) return parsed;
            if (value.TryGetValue<long>(out var integer)) return integer != 0;
        }
        return fallback;
    }

    internal static Guid GetGuid(JsonObject? obj, string name)
        => obj is not null && obj.TryGetPropertyValue(name, out var node) && Guid.TryParse(AsString(node), out var id) ? id : Guid.Empty;

    internal static JsonArray? GetArray(JsonObject? obj, string name)
        => obj is not null && obj.TryGetPropertyValue(name, out var node) ? node as JsonArray : null;

    internal static JsonObject? GetObject(JsonObject? obj, string name)
        => obj is not null && obj.TryGetPropertyValue(name, out var node) ? node as JsonObject : null;

    internal static string ClipTypeName(JsonObject clip) => GetInt(clip, "ClipType") switch
    {
        0 => "VideoClip",
        1 => "PhotoClip",
        2 => "SolidColorClip",
        3 => "TextClip",
        4 => "ExtendClip",
        5 => "AudioClip",
        6 => "SubtitleClip",
        7 => "MarkingClip",
        8 => "TransformClip",
        9 => "VectorCanvasClip",
        10 => "VectorComponentClip",
        11 => "MaskClip",
        12 => "ProjectReferenceClip",
        _ => "Special",
    };

    internal static int ClipTypeFromKind(string? kind, int fallback = 12) => kind switch
    {
        "VideoClip" => 0,
        "PhotoClip" => 1,
        "SolidColorClip" => 2,
        "TextClip" => 3,
        "ExtendClip" => 4,
        "AudioClip" => 5,
        "SubtitleClip" => 6,
        "MarkingClip" => 7,
        "TransformClip" => 8,
        "VectorCanvasClip" => 9,
        "VectorComponentClip" => 10,
        "MaskClip" => 11,
        "ProjectReferenceClip" => 12,
        "Special" => -1,
        _ => fallback,
    };

    internal static string AssetTypeName(JsonObject asset) => GetInt(asset, "AssetType") switch
    {
        0 => "Video",
        1 => "Audio",
        2 => "Image",
        3 => "Font",
        5 => "VectorComposition",
        6 => "Subtitle",
        _ => "Other",
    };

    internal static object ClipSnapshot(JsonObject clip) => new
    {
        ClipId = GetGuid(clip, "Id"),
        Name = GetString(clip, "Name"),
        Type = ClipTypeName(clip),
        TrackId = GetInt(clip, "LayerIndex"),
        StartFrame = GetUInt(clip, "StartFrame"),
        DurationFrames = GetUInt(clip, "Duration"),
        SourceStartFrame = GetUInt(clip, "RelativeStartFrame"),
        FilePath = GetString(clip, "FilePath"),
        WidthPixels = GetInt(clip, "TargetWidth"),
        HeightPixels = GetInt(clip, "TargetHeight"),
        XPixels = GetInt(clip, "TargetX"),
        YPixels = GetInt(clip, "TargetY"),
    };

    internal static object AssetSnapshot(JsonObject asset) => new
    {
        AssetId = GetString(asset, "AssetId"),
        Name = GetString(asset, "Name"),
        Path = GetString(asset, "Path"),
        Type = AssetTypeName(asset),
        Width = GetInt(asset, "Width"),
        Height = GetInt(asset, "Height"),
        Duration = GetLong(asset, "Duration"),
    };

    internal static bool IsInfiniteAsset(JsonObject asset)
    {
        long? duration = asset.TryGetPropertyValue("Duration", out var durationNode) ? GetLong(asset, "Duration") : null;
        float secondPerFrame = (float)GetDouble(asset, "SecondPerFrame", -1);
        return duration is null or <= 0 || secondPerFrame <= 0;
    }

    internal static uint AssetLengthFrames(JsonObject asset, uint frameRate)
    {
        if (IsInfiniteAsset(asset)) return 0;
        long duration = GetLong(asset, "Duration");
        return GetInt(asset, "AssetType") switch
        {
            0 => (uint)Math.Clamp(Math.Round((double)duration * GetDouble(asset, "SecondPerFrame", 1 / (double)frameRate) * frameRate), 1, uint.MaxValue),
            1 => (uint)Math.Clamp(Math.Round((double)duration * frameRate), 1, uint.MaxValue),
            _ => (uint)Math.Clamp(duration, 1, uint.MaxValue),
        };
    }

    internal static int AssetClipType(JsonObject asset)
    {
        int clipType = GetInt(asset, "ClipType", -1);
        if (clipType >= 0) return clipType;
        return GetInt(asset, "AssetType") switch
        {
            0 => 0,
            1 => 5,
            2 => 1,
            5 => 10,
            6 => 6,
            _ => 12,
        };
    }

    internal static void SetBoundSoundTrackGesture()
    {
        // Generated soundtracks are created by the editing server when patch/split edits sync audio.
        // Clip creation cannot probe the media here; video sources therefore stay visual-only.
    }
}

internal enum ClipType
{
    VideoClip = 0,
    PhotoClip = 1,
    SolidColorClip = 2,
    TextClip = 3,
    ExtendClip = 4,
    AudioClip = 5,
    SubtitleClip = 6,
    MarkingClip = 7,
    TransformClip = 8,
    VectorCanvasClip = 9,
    VectorComponentClip = 10,
    MaskClip = 11,
    ProjectReferenceClip = 12,
    Special = -1,
}
