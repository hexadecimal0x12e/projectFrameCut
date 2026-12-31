using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

/// <summary>
/// Executes one module command against the connected editing and rendering channels. All project
/// mutations are prepared as a complete draft and validated/saved by the editing server.
/// </summary>
internal sealed partial class ProjectSession
{
    private readonly Connection _connection;
    private readonly CancellationToken _token;
    private readonly string _reason;
    private readonly bool _isWrite;
    private readonly Action<int>? _progress;
    private JsonObject _p = new();
    private string? _changeReason;
    private ContentCatalog? _catalog;
    private ProjectDocument Document => _connection.Current;
    private string EffectiveChangeReason => string.IsNullOrWhiteSpace(_changeReason) ? _reason : _changeReason;

    internal ProjectSession(Connection connection, CancellationToken token, string commandName, bool isWrite, Action<int>? progress = null)
    {
        _connection = connection;
        _token = token;
        _reason = commandName;
        _isWrite = isWrite;
        _progress = progress;
    }

    internal object? Execute(GuiProjectOperation operation, JsonObject parameters, bool isWrite, string? changeReason)
    {
        _p = parameters;
        _changeReason = string.IsNullOrWhiteSpace(changeReason) ? null : changeReason.Trim();
        var backup = isWrite && _connection.Batch is not null ? _connection.Batch.Document.Copy() : null;
        try
        {
            if (!isWrite || _connection.Batch is null) _connection.Refresh(_token);
            return operation switch
            {
                GuiProjectOperation.GetInfo => Info(),
                GuiProjectOperation.Save => SaveProject(changeReason),
                GuiProjectOperation.GetClip => GetClips(),
                GuiProjectOperation.AddClip => AddClip(),
                GuiProjectOperation.SetClip => SetClip(),
                GuiProjectOperation.RemoveClip => RemoveClip(),
                GuiProjectOperation.CopyClip => CopyClip(),
                GuiProjectOperation.GetTrack => GetTracks(),
                GuiProjectOperation.AddTrack => AddTrack(subTrack: false),
                GuiProjectOperation.AddSubTrack => AddTrack(subTrack: true),
                GuiProjectOperation.RemoveTrack => RemoveTrack(),
                GuiProjectOperation.GetAsset => GetAssets(),
                GuiProjectOperation.AddAsset => AddAsset(),
                GuiProjectOperation.RemoveAsset => RemoveAsset(),
                GuiProjectOperation.GetProjectHistory => _connection.GetHistory(_token),
                GuiProjectOperation.UndoProjectHistory => Navigate(EditingOperation.Undo),
                GuiProjectOperation.RedoProjectHistory => Navigate(EditingOperation.Redo),
                GuiProjectOperation.RestoreProjectHistory => Navigate(EditingOperation.RestoreSnapshot),
                GuiProjectOperation.GetSettings => GetSettings(),
                GuiProjectOperation.SetSettings => SetSettings(),
                GuiProjectOperation.GetAnnotation => GetAnnotations(),
                GuiProjectOperation.AddAnnotation => AddAnnotation(),
                GuiProjectOperation.SetAnnotation => SetAnnotation(),
                GuiProjectOperation.RemoveAnnotation => RemoveAnnotation(),
                GuiProjectOperation.SplitClip => SplitClip(),
                GuiProjectOperation.JoinClip => JoinClips(),
                GuiProjectOperation.SplitClipGroup => SplitClipGroup(),
                GuiProjectOperation.GetClipProperties => GetClipProperties(),
                GuiProjectOperation.SetClipProperties => SetClipProperties(),
                GuiProjectOperation.GetClipGeometry => GetClipGeometry(),
                GuiProjectOperation.SetClipGeometry => SetClipGeometry(),
                GuiProjectOperation.AddSolidColorClip => AddSourceClip(GuiProjectOperation.AddSolidColorClip),
                GuiProjectOperation.AddMaskClip => AddSourceClip(GuiProjectOperation.AddMaskClip),
                GuiProjectOperation.AddEmptyVideoClip => AddSourceClip(GuiProjectOperation.AddEmptyVideoClip),
                GuiProjectOperation.AddExternalSourceClip => AddExternalSourceClip(),
                GuiProjectOperation.GetMaskSourceType => GetMaskSourceTypes(),
                GuiProjectOperation.GetSubtitleClip => GetSubtitleClips(),
                GuiProjectOperation.AddSubtitleClip => AddSubtitleClip(),
                GuiProjectOperation.SetSubtitleClip => SetSubtitleClip(),
                GuiProjectOperation.GetSubtitleCue => GetSubtitleCues(),
                GuiProjectOperation.AddSubtitleCue => AddSubtitleCue(),
                GuiProjectOperation.SetSubtitleCue => SetSubtitleCue(),
                GuiProjectOperation.RemoveSubtitleCue => RemoveSubtitleCue(),
                GuiProjectOperation.GetTextStyle => GetTextStyles(),
                GuiProjectOperation.GetTextStyleField => GetTextStyleFields(),
                GuiProjectOperation.AddTextClip => AddTextClip(),
                GuiProjectOperation.SetTextClipStyle => SetTextClipStyle(),
                GuiProjectOperation.GetEffectProviderType => GetEffectProviderTypes(),
                GuiProjectOperation.GetEffectProviderField => GetEffectProviderFields(),
                GuiProjectOperation.GetVectorComponentType => GetVectorComponentTypes(),
                GuiProjectOperation.GetVectorClip => GetVectorClips(),
                GuiProjectOperation.GetVectorComponent => GetVectorComponents(),
                GuiProjectOperation.AddVectorCanvasClip => AddVectorClip(canvas: true),
                GuiProjectOperation.AddVectorComponentClip => AddVectorClip(canvas: false),
                GuiProjectOperation.ImportVectorFile => ImportVectorFileExternal(),
                GuiProjectOperation.SetVectorClip => SetVectorClip(),
                GuiProjectOperation.AddVectorComponent => AddVectorComponent(),
                GuiProjectOperation.SetVectorComponent => SetVectorComponent(),
                GuiProjectOperation.RemoveVectorComponent => RemoveVectorComponent(),
                GuiProjectOperation.GetClipEffectProvider => GetClipEffectProviders(),
                GuiProjectOperation.AddClipEffectProvider => AddClipEffectProvider(),
                GuiProjectOperation.SetClipEffectProvider => SetClipEffectProvider(),
                GuiProjectOperation.RemoveClipEffectProvider => RemoveClipEffectProvider(),
                GuiProjectOperation.CopyClipEffectStage => CopyClipEffectStage(),
                GuiProjectOperation.GetClipEffectGraph => GetClipEffectGraph(),
                GuiProjectOperation.GetClipEffectBinding => GetClipEffectBindings(),
                GuiProjectOperation.GetClipEffectBindingSource => GetClipEffectBindingSources(),
                GuiProjectOperation.SetClipEffectBinding => SetClipEffectBinding(),
                GuiProjectOperation.RemoveClipEffectBinding => RemoveClipEffectBinding(),
                GuiProjectOperation.ClearClipEffectBinding => ClearClipEffectBinding(),
                GuiProjectOperation.SetClipEffectOutput => SetClipEffectOutput(),
                GuiProjectOperation.GetClipArgument => GetClipArguments(),
                GuiProjectOperation.SetClipArgument => SetClipArguments(),
                GuiProjectOperation.GetClipEffectStep => GetClipEffectSteps(),
                GuiProjectOperation.AddClipEffectStep => AddClipEffectStep(),
                GuiProjectOperation.SetClipEffectStep => SetClipEffectStep(),
                GuiProjectOperation.RemoveClipEffectStep => RemoveClipEffectStep(),
                GuiProjectOperation.GetClipValueEndpoint => GetClipValueEndpoints(),
                GuiProjectOperation.AddClipValueEndpoint => AddClipValueEndpoint(),
                GuiProjectOperation.SetClipValueEndpoint => SetClipValueEndpoint(),
                GuiProjectOperation.RemoveClipValueEndpoint => RemoveClipValueEndpoint(),
                GuiProjectOperation.GetClipEffectGroup => GetClipEffectGroups(),
                GuiProjectOperation.AddClipEffectGroup => AddClipEffectGroup(),
                GuiProjectOperation.SetClipEffectGroup => SetClipEffectGroup(),
                GuiProjectOperation.RemoveClipEffectGroup => RemoveClipEffectGroup(),
                GuiProjectOperation.GetClipEffectGroupTemplate => GetClipEffectGroupTemplate(),
                GuiProjectOperation.ImportClipEffectGroup => ImportClipEffectGroup(),
                GuiProjectOperation.GetEffectGroupTemplate => GetEffectGroupTemplate(),
                GuiProjectOperation.SaveClipEffectGroup => SaveClipEffectGroup(),
                GuiProjectOperation.GetTransformType => GetTransformTypes(),
                GuiProjectOperation.GetClipTransform => GetClipTransforms(),
                GuiProjectOperation.SetClipTransform => SetClipTransform(),
                GuiProjectOperation.RemoveClipTransform => RemoveClipTransform(),
                GuiProjectOperation.GetClipTransformPreview => GetClipTransformPreview(),
                GuiProjectOperation.GetExternalSource => GetExternalSources(),
                GuiProjectOperation.AddExternalSource => AddExternalSource(),
                GuiProjectOperation.SetExternalSource => SetExternalSource(),
                GuiProjectOperation.RemoveExternalSource => RemoveExternalSource(),
                GuiProjectOperation.StartBatch => StartBatch(changeReason),
                GuiProjectOperation.CompleteBatch => CompleteBatch(changeReason),
                GuiProjectOperation.StopBatch => StopBatch(),
                GuiProjectOperation.GetFramePreview => GetFramePreview(clipPreview: false),
                GuiProjectOperation.GetClipFramePreview => GetFramePreview(clipPreview: true),
                GuiProjectOperation.ExportFrameSequence => ExportFrameSequence(),
                GuiProjectOperation.ExportAudioSamples => ExportAudioSamples(),
                GuiProjectOperation.InvokeEffectTryout => InvokeEffectTryout(),
                GuiProjectOperation.InvokeEffectStepDebug => InvokeEffectStepDebug(),
                _ => throw new NotSupportedException($"The editing protocol does not expose {operation}."),
            };
        }
        catch
        {
            if (backup is not null && _connection.Batch is { } batch) batch.Document = backup;
            else if (isWrite && _connection.Batch is null) TryResync();
            throw;
        }
    }

    private void TryResync()
    {
        try { _connection.Refresh(_token); } catch (Exception) { }
    }

    private void Commit()
    {
        if (_connection.Batch is { } batch)
        {
            batch.OperationCount++;
            return;
        }
        _connection.Apply(Document, EffectiveChangeReason, _token);
    }

    /// <summary>Lets the editing server attach the generated soundtrack of a video clip.</summary>
    private void SyncGeneratedAudio(JsonObject clip)
    {
        if (_connection.Batch is not null || ProjectDocument.GetInt(clip, "ClipType") != (int)ClipType.VideoClip
            || string.IsNullOrWhiteSpace(ProjectDocument.GetString(clip, "FilePath"))) return;
        try
        {
            TryServerEdit(ProjectEditKind.PatchClip, new JsonObject { ["ClipId"] = ProjectDocument.GetGuid(clip, "Id").ToString("D") });
        }
        catch (RenderRpcException)
        {
            // Audio probing is best-effort; the clip itself has already been created.
        }
    }

    private EditingChange CreateChange() => new()
    {
        ChangeReason = EffectiveChangeReason,
        Detail = $"PowerShell {_connection.ClientId}",
        OperatorName = _connection.ClientId,
    };

    /// <summary>Runs a server-side project edit. Returns null while a script batch is active,
    /// because the whole draft is staged locally and committed once.</summary>
    private JsonNode? TryServerEdit(ProjectEditKind kind, JsonObject parameters)
    {
        if (_connection.Batch is not null) return null;
        var request = new ProjectEditRequest
        {
            Kind = kind,
            ParametersJson = parameters.ToJsonString(ProjectDocument.Options),
            Tracks = Document.TrackIds().ToList(),
            SessionId = _connection.EditingSessionId,
            ExpectedRevision = kind is ProjectEditKind.SetSettings or ProjectEditKind.RelinkAsset ? _connection.EditingRevision : 0,
            Change = CreateChange(),
        };
        var result = _connection.Editing.ExecuteProjectEditAsync(request, _token).AsTask().GetAwaiter().GetResult();
        _connection.RefreshAfterWrite(result.State?.Version, _token);
        return string.IsNullOrWhiteSpace(result.ResultJson) ? null : ProjectDocument.Parse(result.ResultJson);
    }

    private ContentCatalog Catalog()
    {
        try
        {
            return _catalog ??= _connection.Render.GetContentCatalogAsync(_token).AsTask().GetAwaiter().GetResult();
        }
        catch (RenderRpcException)
        {
            _connection.EnsureRenderSession(_token);
            return _catalog ??= _connection.Render.GetContentCatalogAsync(_token).AsTask().GetAwaiter().GetResult();
        }
    }

    #region parameter helpers

    private bool Has(string name) => _p.ContainsKey(name);
    private string? S(string name) => ProjectDocument.GetString(_p, name);
    private string ReqS(string name) => S(name) ?? throw new ArgumentException($"{name} is required.");
    private int I(string name, int fallback = 0) => ProjectDocument.GetInt(_p, name, fallback);
    private int? INull(string name) => Has(name) ? I(name) : null;
    private uint U(string name, uint fallback = 0) => ProjectDocument.GetUInt(_p, name, fallback);
    private uint? UNull(string name) => Has(name) ? U(name) : null;
    private long L(string name, long fallback = 0) => ProjectDocument.GetLong(_p, name, fallback);
    private long? LNull(string name) => Has(name) ? L(name) : null;
    private bool B(string name, bool fallback = false) => ProjectDocument.GetBool(_p, name, fallback);
    private double D(string name, double fallback = 0) => ProjectDocument.GetDouble(_p, name, fallback);
    private Guid G(string name) => ProjectDocument.GetGuid(_p, name);
    private Guid? GNull(string name) => Has(name) ? G(name) : null;
    private string? T(params string[] names) => names.Length == 0 ? throw new ArgumentException("Type name is required.") : S(names[0]);

    private JsonObject? Fields(string name = "Fields") => ProjectDocument.GetObject(_p, name);

    private Guid[] GuidArray(string name) => GuidArray(_p, name);

    private static Guid[] GuidArray(JsonObject obj, string name)
        => ProjectDocument.GetArray(obj, name)?.Select(node => Guid.TryParse(node?.ToString(), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToArray() ?? [];

    private int[] IntArray(string name)
        => ProjectDocument.GetArray(_p, name)?.Select(node => ProjectDocument.GetInt(new JsonObject { ["v"] = node?.DeepClone() }, "v")).ToArray() ?? [];

    private Dictionary<string, JsonNode?> FieldMap(string name = "Fields")
    {
        var fields = Fields(name);
        return fields is null ? new(StringComparer.Ordinal)
            : fields.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone(), StringComparer.Ordinal);
    }

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        _ => JsonSerializer.SerializeToNode(value, ProjectDocument.Options),
    };

    #endregion

    #region project

    private object Info() => new
    {
        SessionId = _connection.EditingSessionId,
        Name = Document.ProjectName(),
        WidthPixels = Document.ProjectWidth(),
        HeightPixels = Document.ProjectHeight(),
        FrameRate = Document.FrameRate(),
        DurationFrames = Document.RenderDuration(),
        ClipCount = Document.AllClips().Count(),
        TrackCount = Document.TrackIds().Count(),
        AssetCount = Document.Assets.Count,
        WorkingPath = Document.ProjectRoot,
        CurrentFrame = 0u,
        CurrentSnapshotId = _connection.SnapshotId,
        Revision = _connection.EditingRevision,
    };

    private object SaveProject(string? changeReason)
    {
        if (_connection.Batch is not null) throw new InvalidOperationException("Complete or stop the project batch before saving.");
        var revision = _connection.Save(Document, string.IsNullOrWhiteSpace(changeReason) ? "Save" : changeReason.Trim(), _token);
        return new { Saved = true, SnapshotId = revision.SnapshotId, Revision = revision.Revision };
    }

    private object Navigate(EditingOperation operation)
    {
        if (_connection.Batch is not null) throw new InvalidOperationException("Complete or stop the project batch before using project history.");
        var revision = _connection.Navigate(operation, G("SnapshotId"), _token);
        var history = _connection.GetHistory(_token);
        var state = history.State;
        return new
        {
            CurrentSnapshotId = revision.SnapshotId,
            CanUndo = state.CanUndo,
            CanRedo = state.CanRedo,
        };
    }

    #endregion

    #region clips and tracks

    private object GetClips()
    {
        var clipId = GNull("ClipId");
        var trackId = INull("TrackId");
        var name = S("Name");
        return Document.AllClips()
            .Where(clip => clipId is null || ProjectDocument.GetGuid(clip, "Id") == clipId)
            .Where(clip => trackId is null || ProjectDocument.GetInt(clip, "LayerIndex") == trackId)
            .Where(clip => string.IsNullOrEmpty(name) || (ProjectDocument.GetString(clip, "Name") ?? "")
                .Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(ProjectDocument.ClipSnapshot).ToArray();
    }

    private object AddClip()
    {
        var track = I("TrackId");
        RequireTrack(track);
        var filePath = S("FilePath");
        var assetId = S("AssetId");
        if (!string.IsNullOrWhiteSpace(filePath) && !string.IsNullOrWhiteSpace(assetId))
            throw new ArgumentException("Choose FilePath or AssetId.");
        if (!string.IsNullOrWhiteSpace(assetId))
        {
            var asset = Document.RequireAsset(assetId);
            if (ProjectDocument.AssetTypeName(asset) == "Subtitle" && !Has("DurationFrames"))
            {
                _p["FilePath"] = ProjectDocument.GetString(asset, "Path") ?? "";
                _p.Remove("AssetId");
                return AddSubtitleClip();
            }
            if (ProjectDocument.AssetTypeName(asset) == "VectorComposition")
                return AddVectorClipFromAsset(asset, track);
            var clip = CreateClipFromAsset(asset, track);
            ApplyClipParameters(clip);
            var stored = AddCreatedClip(clip);
            Commit();
            SyncGeneratedAudio(stored);
            return ProjectDocument.ClipSnapshot(Document.RequireClip(ProjectDocument.GetGuid(stored, "Id")));
        }
        if (!string.IsNullOrWhiteSpace(filePath) && !File.Exists(filePath) && !filePath.StartsWith('#'))
            throw new FileNotFoundException("Source file not found.", filePath);
        if (!string.IsNullOrWhiteSpace(filePath) && GuessClipType(filePath) == "VectorComponentClip")
            return AddVectorClip(canvas: false);
        var created = CreateEmptyClip(S("Name") ?? "New Clip", ProjectDocument.ClipTypeFromKind(GuessClipType(filePath)), track);
        if (!string.IsNullOrWhiteSpace(filePath)) created["FilePath"] = filePath;
        ApplyClipParameters(created);
        var createdStored = AddCreatedClip(created);
        Commit();
        SyncGeneratedAudio(createdStored);
        return ProjectDocument.ClipSnapshot(Document.RequireClip(ProjectDocument.GetGuid(createdStored, "Id")));
    }

    private string? GuessClipType(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Special";
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" => "VideoClip",
            ".mp3" or ".wav" or ".aac" or ".flac" or ".ogg" => "AudioClip",
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" => "PhotoClip",
            ".svg" or ".pjfcvec" => "VectorComponentClip",
            ".srt" or ".vtt" or ".ass" or ".ssa" => "SubtitleClip",
            _ => "Special",
        };
    }

    private JsonObject CreateEmptyClip(string name, int clipType, int track)
    {
        var clip = ProjectDocument.NewClip(name, clipType, track, U("StartFrame"), U("DurationFrames", 300),
            I("WidthPixels", Document.ProjectWidth()), I("HeightPixels", Document.ProjectHeight()), Document.FrameRate());
        return clip;
    }

    private JsonObject CreateClipFromAsset(JsonObject asset, int track)
    {
        var assetId = ProjectDocument.GetString(asset, "AssetId")!;
        var clip = ProjectDocument.NewClip(ProjectDocument.GetString(asset, "Name") ?? "New Clip",
            ProjectDocument.AssetClipType(asset), track, U("StartFrame"), 300,
            I("WidthPixels", ProjectDocument.GetInt(asset, "Width", Document.ProjectWidth())),
            I("HeightPixels", ProjectDocument.GetInt(asset, "Height", Document.ProjectHeight())), Document.FrameRate());
        bool infinite = ProjectDocument.IsInfiniteAsset(asset);
        uint length = ProjectDocument.AssetLengthFrames(asset, Document.FrameRate());
        clip["FilePath"] = "$" + assetId;
        clip["IsInfiniteLength"] = infinite;
        clip["SourceDuration"] = infinite ? null : length;
        if (ProjectDocument.GetDouble(asset, "SecondPerFrame", -1) > 0)
            clip["FrameTime"] = (float)ProjectDocument.GetDouble(asset, "SecondPerFrame");
        clip["Duration"] = Has("DurationFrames") ? U("DurationFrames") : infinite ? 300u : Math.Max(1, length);
        return clip;
    }

    private JsonObject AddCreatedClip(JsonObject clip)
    {
        if (ProjectDocument.GetInt(clip, "ClipType") != (int)ClipType.AudioClip)
        {
            Document.AddClip(clip);
            return clip;
        }
        var track = new JsonObject
        {
            ["FromPlugin"] = ProjectDocument.GetString(clip, "FromPlugin") ?? ProjectDocument.InternalPluginId,
            ["TrackType"] = 0,
            ["TypeName"] = "NormalTrack",
            ["Id"] = ProjectDocument.GetGuid(clip, "Id").ToString("D"),
            ["Name"] = ProjectDocument.GetString(clip, "Name") ?? "Audio",
            ["FilePath"] = ProjectDocument.GetString(clip, "FilePath"),
            ["LayerIndex"] = ProjectDocument.GetUInt(clip, "LayerIndex"),
            ["SubLayerIndex"] = ProjectDocument.GetUInt(clip, "SubLayerIndex"),
            ["StartFrame"] = ProjectDocument.GetUInt(clip, "StartFrame"),
            ["RelativeStartFrame"] = ProjectDocument.GetUInt(clip, "RelativeStartFrame"),
            ["Duration"] = ProjectDocument.GetUInt(clip, "Duration"),
            ["SecondPerFrameRatio"] = 1,
            ["ShouldDisplayInUI"] = true,
            ["Effects"] = new JsonArray(),
            ["EffectProviders"] = new JsonArray(),
            ["MetaData"] = new JsonObject { ["Enabled"] = true, ["Volume"] = 1f },
        };
        Document.SoundTracks.Add(track);
        Document.ExtraTracks.Add(ProjectDocument.GetInt(track, "LayerIndex"));
        return ProjectDocument.WrapSoundtrack(track);
    }

    private void ApplyClipParameters(JsonObject clip)
    {
        if (Has("Name")) clip["Name"] = ReqS("Name");
        if (Has("TrackId"))
        {
            int track = I("TrackId");
            RequireTrack(track);
            clip["LayerIndex"] = track;
            clip["SubLayerIndex"] = track;
        }
        if (Has("StartFrame")) clip["StartFrame"] = U("StartFrame");
        if (Has("DurationFrames"))
        {
            uint duration = U("DurationFrames");
            if (duration == 0) throw new ArgumentException("DurationFrames must be greater than zero.");
            clip["Duration"] = duration;
        }
        if (Has("SourceStartFrame")) clip["RelativeStartFrame"] = U("SourceStartFrame");
        if (Has("FilePath")) clip["FilePath"] = ReqS("FilePath");
        if (Has("WidthPixels")) clip["TargetWidth"] = I("WidthPixels");
        if (Has("HeightPixels")) clip["TargetHeight"] = I("HeightPixels");
        ValidateClipTiming(clip);
    }

    private void ValidateClipTiming(JsonObject clip)
    {
        var start = ProjectDocument.GetUInt(clip, "StartFrame");
        var duration = ProjectDocument.GetUInt(clip, "Duration");
        if (duration == 0 || (ulong)start + duration > int.MaxValue)
            throw new ArgumentException("Clip exceeds the timeline range.");
        if (!string.IsNullOrEmpty(ProjectDocument.GetString(clip, "FilePath")) && !Document.HasTrack(ProjectDocument.GetInt(clip, "LayerIndex")))
            throw new ArgumentException("Track not found.");
    }

    private object SetClip()
    {
        if (_connection.Batch is null)
        {
            TryServerEdit(ProjectEditKind.PatchClip, _p);
            return ProjectDocument.ClipSnapshot(Document.RequireClip(G("ClipId")));
        }
        var clip = Document.RequireClip(G("ClipId"));
        var audio = Document.SoundTracks.OfType<JsonObject>()
            .FirstOrDefault(track => ProjectDocument.GetGuid(track, "Id") == ProjectDocument.GetGuid(clip, "Id"));
        ApplyClipParameters(audio ?? clip);
        Commit();
        return ProjectDocument.ClipSnapshot(Document.RequireClip(ProjectDocument.GetGuid(clip, "Id")));
    }

    private object? RemoveClip()
    {
        if (_connection.Batch is null)
        {
            TryServerEdit(ProjectEditKind.RemoveClip, _p);
            return null;
        }
        var id = G("ClipId");
        for (int i = Document.SoundTracks.Count - 1; i >= 0; i--)
            if (Document.SoundTracks[i] is JsonObject track && ProjectDocument.GetGuid(track, "Id") == id)
                Document.SoundTracks.RemoveAt(i);
        var clip = Document.RequireClip(id);
        RemoveClipCore(clip);
        Commit();
        return null;
    }

    private void RemoveClipCore(JsonObject clip)
    {
        var id = ProjectDocument.GetGuid(clip, "Id");
        var metadata = clip;
        if (ProjectDocument.GetInt(clip, "ClipType") == (int)ClipType.MarkingClip
            && ProjectDocument.GetArray(clip, "GroupedClipIds") is { } members)
        {
            Document.RemoveClip(id);
            foreach (var member in Document.Clips.OfType<JsonObject>())
                if (members.Any(node => ProjectDocument.GetGuid(new JsonObject { ["Id"] = node }, "Id") == ProjectDocument.GetGuid(member, "Id")))
                {
                    member["ShouldDisplayInUI"] = true;
                    if (member["SubLayerIndex"] is not null) member["LayerIndex"] = member["SubLayerIndex"]!.DeepClone();
                }
            return;
        }
        var bound = ProjectDocument.GetString(clip, "BindedSoundTrack");
        if (!string.IsNullOrWhiteSpace(bound))
        {
            for (int i = Document.SoundTracks.Count - 1; i >= 0; i--)
                if (Document.SoundTracks[i] is JsonObject track
                    && string.Equals(ProjectDocument.GetString(track, "Id"), bound, StringComparison.OrdinalIgnoreCase))
                    Document.SoundTracks.RemoveAt(i);
        }
        Document.RemoveClip(id);
        _ = metadata;
    }

    private object CopyClip()
    {
        var source = Document.RequireClip(G("ClipId"));
        if (ProjectDocument.GetInt(source, "ClipType") == (int)ClipType.AudioClip)
        {
            var original = Document.SoundTracks.OfType<JsonObject>()
                .FirstOrDefault(track => ProjectDocument.GetGuid(track, "Id") == ProjectDocument.GetGuid(source, "Id"))
                ?? throw new KeyNotFoundException("Clip not found.");
            var copy = (JsonObject)original.DeepClone();
            copy["Id"] = Guid.NewGuid().ToString("D");
            copy["Name"] = S("Name") ?? $"Copy of {ProjectDocument.GetString(original, "Name")}";
            copy["StartFrame"] = U("StartFrame", ProjectDocument.GetUInt(original, "StartFrame") + ProjectDocument.GetUInt(original, "Duration"));
            if (Has("TrackId")) { RequireTrack(I("TrackId")); copy["LayerIndex"] = I("TrackId"); copy["SubLayerIndex"] = I("TrackId"); }
            Document.SoundTracks.Add(copy);
            Commit();
            return ProjectDocument.ClipSnapshot(Document.RequireClip(ProjectDocument.GetGuid(copy, "Id")));
        }
        var clip = (JsonObject)source.DeepClone();
        clip["Id"] = Guid.NewGuid().ToString("D");
        clip["Name"] = S("Name") ?? $"Copy of {ProjectDocument.GetString(source, "Name")}";
        clip["BindedSoundTrack"] = "";
        clip["StartFrame"] = U("StartFrame", ProjectDocument.GetUInt(source, "StartFrame") + ProjectDocument.GetUInt(source, "Duration"));
        clip["LayerIndex"] = U("TrackId", ProjectDocument.GetUInt(source, "LayerIndex"));
        clip["SubLayerIndex"] = clip["LayerIndex"]!.DeepClone();
        RemoveMetadata(clip, "AudioProbeSource");
        RemoveMetadata(clip, "AudioProbeHasStream");
        if (Has("TrackId")) RequireTrack(I("TrackId"));
        ApplyClipParameters(clip);
        Document.AddClip(clip);
        Commit();
        SyncGeneratedAudio(clip);
        return ProjectDocument.ClipSnapshot(Document.RequireClip(ProjectDocument.GetGuid(clip, "Id")));
    }

    private static void RemoveMetadata(JsonObject clip, string key)
    {
        if (clip.ContainsKey(key)) clip.Remove(key);
    }

    private object GetTracks()
    {
        var trackId = INull("TrackId");
        return Document.TrackIds()
            .Where(track => trackId is null || track == trackId)
            .Select(track => new
            {
                TrackId = track,
                ClipCount = Document.AllClips().Count(clip => ProjectDocument.GetInt(clip, "LayerIndex") == track),
            }).ToArray();
    }

    private object AddTrack(bool subTrack)
    {
        int id = I("TrackId", Document.TrackIds().Where(track => (track >= ProjectDocument.SubTrackOffset) == subTrack)
            .DefaultIfEmpty(subTrack ? ProjectDocument.SubTrackOffset - 1 : -1).Max() + 1);
        if (id < 0 || (id >= ProjectDocument.SubTrackOffset) != subTrack)
            throw new ArgumentOutOfRangeException("TrackId", subTrack
                ? "Auxiliary track IDs must be 10000 or greater."
                : "Main track IDs must be between 0 and 9999.");
        if (Document.HasTrack(id)) throw new ArgumentException("Track already exists.", "TrackId");
        Document.ExtraTracks.Add(id);
        _connection.SessionTracks.Add(id);
        Commit();
        return new { TrackId = id };
    }

    private void RequireTrack(int track)
    {
        if (!Document.HasTrack(track)) throw new ArgumentException("Track not found.");
    }

    private object RemoveTrack()
    {
        if (_connection.Batch is null)
        {
            var node = TryServerEdit(ProjectEditKind.RemoveTrack, _p);
            _connection.SessionTracks.Clear();
            foreach (var remaining in Document.TrackIds()) _connection.SessionTracks.Add(remaining);
            return node is null ? null : ProjectDocument.ReadNode(node)!;
        }
        int track = I("TrackId");
        if (!Document.HasTrack(track)) throw new KeyNotFoundException("Track not found.");
        var removed = Document.Clips.OfType<JsonObject>().Where(clip => ProjectDocument.GetInt(clip, "LayerIndex") == track)
            .Select(clip => ProjectDocument.GetGuid(clip, "Id")).ToArray();
        for (int i = Document.Clips.Count - 1; i >= 0; i--)
            if (Document.Clips[i] is JsonObject clip && ProjectDocument.GetInt(clip, "LayerIndex") == track)
                Document.Clips.RemoveAt(i);
        for (int i = Document.SoundTracks.Count - 1; i >= 0; i--)
            if (Document.SoundTracks[i] is JsonObject soundTrack && ProjectDocument.GetInt(soundTrack, "LayerIndex") == track)
                Document.SoundTracks.RemoveAt(i);
        Document.ExtraTracks.Remove(track);
        _connection.SessionTracks.Remove(track);
        ReindexTracks(track);
        Commit();
        return new { TrackId = track, RemovedClipIds = removed, Tracks = Document.TrackIds().ToArray() };
    }

    private void ReindexTracks(int removed)
    {
        var remaining = Document.TrackIds().Where(track => track != removed).ToArray();
        var map = new Dictionary<int, int>();
        int main = 0, sub = ProjectDocument.SubTrackOffset;
        foreach (var track in remaining)
            map[track] = track >= ProjectDocument.SubTrackOffset ? sub++ : main++;
        uint Map(uint value) => map.TryGetValue((int)value, out var mapped) ? (uint)mapped : value;
        foreach (var clip in Document.Clips.OfType<JsonObject>())
        {
            clip["LayerIndex"] = Map(ProjectDocument.GetUInt(clip, "LayerIndex"));
            clip["SubLayerIndex"] = Map(ProjectDocument.GetUInt(clip, "SubLayerIndex"));
        }
        foreach (var track in Document.SoundTracks.OfType<JsonObject>())
        {
            track["LayerIndex"] = Map(ProjectDocument.GetUInt(track, "LayerIndex"));
            track["SubLayerIndex"] = Map(ProjectDocument.GetUInt(track, "SubLayerIndex"));
        }
        if (ProjectDocument.GetArray(Document.Timeline, "MutedTracks") is { } muted)
        {
            var values = muted.Where(node => node is not null).Select(node => ProjectDocument.GetUInt(new JsonObject { ["v"] = node!.DeepClone() }, "v"))
                .Where(value => value != removed).Select(Map).Distinct().Order().ToArray();
            muted.Clear();
            foreach (var value in values) muted.Add(value);
        }
        Document.ExtraTracks.Clear();
        foreach (var track in Document.TrackIds()) Document.ExtraTracks.Add(track);
        RemapAnnotations(map);
    }

    #endregion

    #region timeline editing

    private object SplitClip()
    {
        if (_connection.Batch is null)
        {
            var ids = TryServerEdit(ProjectEditKind.SplitClip, _p)?.Deserialize<Guid[]>() ?? [];
            return ids.Select(id => ProjectDocument.ClipSnapshot(Document.RequireClip(id))).ToArray();
        }
        var clip = Document.RequireClip(G("ClipId"));
        uint frame = U("FrameIndex");
        uint start = ProjectDocument.GetUInt(clip, "StartFrame");
        uint duration = ProjectDocument.GetUInt(clip, "Duration");
        if (frame <= start || frame >= start + duration) throw new ArgumentException("FrameIndex must be inside the clip.");
        if (ProjectDocument.GetInt(clip, "ClipType") == (int)ClipType.MarkingClip)
            throw new ArgumentException("A clip group or a full-draft clip cannot be split.");
        var right = (JsonObject)clip.DeepClone();
        right["Id"] = Guid.NewGuid().ToString("D");
        right["Name"] = (ProjectDocument.GetString(clip, "Name") ?? "") + " (2)";
        right["BindedSoundTrack"] = "";
        uint leftDuration = frame - start;
        right["StartFrame"] = frame;
        right["Duration"] = duration - leftDuration;
        right["RelativeStartFrame"] = ProjectDocument.GetUInt(clip, "RelativeStartFrame") + leftDuration;
        clip["Duration"] = leftDuration;
        RemoveMetadata(clip, "TransformSide");
        RemoveMetadata(right, "TransformNextClipId");
        Document.AddClip(right);
        Commit();
        return new[] { ProjectDocument.ClipSnapshot(clip), ProjectDocument.ClipSnapshot(right) };
    }

    private object JoinClips()
    {
        if (_connection.Batch is null)
        {
            var node = TryServerEdit(ProjectEditKind.JoinClips, _p);
            var id = node is not null && Guid.TryParse(node.ToString().Trim('"'), out var parsed) ? parsed : Guid.Empty;
            return ProjectDocument.ClipSnapshot(Document.RequireClip(id));
        }
        var ids = GuidArray("ClipIds");
        if (ids.Length < 2) throw new ArgumentException("At least two distinct clips are required.");
        var clips = ids.Select(Document.RequireClip).ToArray();
        if (clips.Any(clip => !ProjectDocument.GetBool(clip, "ShouldDisplayInUI", true)
            || ProjectDocument.GetInt(clip, "ClipType") == (int)ClipType.MarkingClip))
            throw new ArgumentException("Only visible, ungrouped clips can be joined.");
        if (clips.Any(clip => ProjectDocument.GetInt(clip, "LayerIndex") < ProjectDocument.SubTrackOffset)
            && clips.Any(clip => ProjectDocument.GetInt(clip, "LayerIndex") >= ProjectDocument.SubTrackOffset))
            throw new ArgumentException("Main-track and subtrack clips cannot be joined in the same group.");
        uint start = clips.Min(clip => ProjectDocument.GetUInt(clip, "StartFrame"));
        uint end = clips.Max(clip => (uint)Math.Min(uint.MaxValue,
            (ulong)ProjectDocument.GetUInt(clip, "StartFrame") + ProjectDocument.GetUInt(clip, "Duration")));
        int track = clips.Min(clip => ProjectDocument.GetInt(clip, "LayerIndex"));
        var marker = ProjectDocument.NewClip(S("Name") ?? "Group", (int)ClipType.MarkingClip, track, start, end - start,
            Document.ProjectWidth(), Document.ProjectHeight(), Document.FrameRate());
        marker["IsInfiniteLength"] = true;
        marker["GroupedClipIds"] = new JsonArray(ids.Select(id => (JsonNode)id.ToString("D")).ToArray());
        marker["IsGroupingMarker"] = true;
        foreach (var clip in clips)
        {
            clip["SubLayerIndex"] = clip["LayerIndex"]!.DeepClone();
            clip["LayerIndex"] = track;
            clip["ShouldDisplayInUI"] = false;
        }
        Document.AddClip(marker);
        Commit();
        return ProjectDocument.ClipSnapshot(marker);
    }

    private object SplitClipGroup()
    {
        if (_connection.Batch is null)
        {
            var ids = TryServerEdit(ProjectEditKind.UngroupClips, _p)?.Deserialize<Guid[]>() ?? [];
            return ids.Select(id => ProjectDocument.ClipSnapshot(Document.RequireClip(id))).ToArray();
        }
        var marker = Document.RequireClip(G("ClipId"));
        if (ProjectDocument.GetInt(marker, "ClipType") != (int)ClipType.MarkingClip
            || ProjectDocument.GetArray(marker, "GroupedClipIds") is not { } members)
            throw new ArgumentException("Clip is not a timeline clip group.");
        var memberIds = members.Select(node => Guid.TryParse(node?.ToString(), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToHashSet();
        var restored = new List<object>();
        foreach (var clip in Document.Clips.OfType<JsonObject>().Where(clip => memberIds.Contains(ProjectDocument.GetGuid(clip, "Id"))))
        {
            var subLayer = ProjectDocument.GetInt(clip, "SubLayerIndex");
            clip["LayerIndex"] = Document.HasTrack(subLayer) ? subLayer : ProjectDocument.GetInt(marker, "LayerIndex");
            clip["ShouldDisplayInUI"] = true;
            restored.Add(ProjectDocument.ClipSnapshot(clip));
        }
        Document.RemoveClip(ProjectDocument.GetGuid(marker, "Id"));
        Commit();
        return restored.ToArray();
    }

    internal static void GroupNewBatchClips(ProjectBatch batch)
    {
        var document = batch.Document;
        var clips = document.Clips.OfType<JsonObject>()
            .Where(clip => ProjectDocument.GetBool(clip, "ShouldDisplayInUI", true)
                && ProjectDocument.GetInt(clip, "ClipType") != (int)ClipType.MarkingClip
                && !batch.InitialClipIds.Contains(ProjectDocument.GetGuid(clip, "Id"))).ToArray();
        if (clips.Length < 2) return;
        uint start = clips.Min(clip => ProjectDocument.GetUInt(clip, "StartFrame"));
        uint end = clips.Max(clip => (uint)Math.Min(uint.MaxValue,
            (ulong)ProjectDocument.GetUInt(clip, "StartFrame") + ProjectDocument.GetUInt(clip, "Duration")));
        int track = clips.Min(clip => ProjectDocument.GetInt(clip, "LayerIndex"));
        var marker = ProjectDocument.NewClip("Group", (int)ClipType.MarkingClip, track, start, end - start,
            document.ProjectWidth(), document.ProjectHeight(), document.FrameRate());
        marker["IsInfiniteLength"] = true;
        marker["GroupedClipIds"] = new JsonArray(clips.Select(clip => (JsonNode)ProjectDocument.GetGuid(clip, "Id").ToString("D")).ToArray());
        marker["IsGroupingMarker"] = true;
        foreach (var clip in clips)
        {
            clip["SubLayerIndex"] = clip["LayerIndex"]!.DeepClone();
            clip["LayerIndex"] = track;
            clip["ShouldDisplayInUI"] = false;
        }
        document.AddClip(marker);
    }

    #endregion

    #region assets

    private object GetAssets()
    {
        var assetId = S("AssetId");
        var name = S("Name");
        return Document.Assets.OfType<JsonObject>()
            .Where(asset => string.IsNullOrEmpty(assetId) || string.Equals(ProjectDocument.GetString(asset, "AssetId"), assetId, StringComparison.Ordinal))
            .Where(asset => string.IsNullOrEmpty(name) || (ProjectDocument.GetString(asset, "Name") ?? "")
                .Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(ProjectDocument.AssetSnapshot).ToArray();
    }

    private object AddAsset()
    {
        var path = GetUnresolvedPath(ReqS("FilePath"));
        if (!File.Exists(path)) throw new FileNotFoundException("Asset file not found.", path);
        AssetLibraryResponse response = _connection.IsRemote
            ? UploadAsset(path)
            : _connection.Editing.ManageAssetsAsync(new AssetLibraryRequest
            {
                Operation = AssetLibraryOperation.Import,
                Project = true,
                SourcePath = path,
                Name = S("Name") ?? "",
                Copy = B("CopyToProject"),
                EditingSessionId = _connection.EditingSessionId,
                Change = CreateChange(),
            }, _token).AsTask().GetAwaiter().GetResult();
        var asset = ProjectDocument.ParseObject(response.Json, "asset");
        if (_connection.Batch is not null) _connection.Batch.Document.Assets.Add(asset.DeepClone());
        else _connection.RefreshAfterWrite(response.Version, _token);
        return new
        {
            AssetId = ProjectDocument.GetString(asset, "AssetId"),
            Name = ProjectDocument.GetString(asset, "Name"),
            Path = ProjectDocument.GetString(asset, "Path"),
        };
    }

    /// <summary>
    /// Uploads a local file to the remote editing service and imports it as a project asset.
    /// HTTP endpoints reject server-local source paths, so the content is transferred in
    /// chunks using the asset upload operations supported by the editing RPC protocol.
    /// </summary>
    private AssetLibraryResponse UploadAsset(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
        long length = file.Length;
        AssetLibraryResponse begin = _connection.Editing.ManageAssetsAsync(new AssetLibraryRequest
        {
            Operation = AssetLibraryOperation.BeginUpload,
            Project = true,
            Name = Path.GetFileName(path),
            Length = length,
        }, _token).AsTask().GetAwaiter().GetResult();
        try
        {
            var buffer = new byte[AssetLibraryRequest.ChunkBytes];
            long offset = 0;
            int count;
            while ((count = file.Read(buffer, 0, buffer.Length)) > 0)
            {
                _connection.Editing.ManageAssetsAsync(new AssetLibraryRequest
                {
                    Operation = AssetLibraryOperation.AppendUpload,
                    Project = true,
                    UploadId = begin.UploadId,
                    Offset = offset,
                    Content = count == buffer.Length ? buffer : buffer[..count],
                }, _token).AsTask().GetAwaiter().GetResult();
                offset += count;
            }
            return _connection.Editing.ManageAssetsAsync(new AssetLibraryRequest
            {
                Operation = AssetLibraryOperation.Import,
                Project = true,
                UploadId = begin.UploadId,
                Name = S("Name") ?? "",
                Copy = B("CopyToProject"),
                EditingSessionId = _connection.EditingSessionId,
                Change = CreateChange(),
            }, _token).AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                _connection.Editing.ManageAssetsAsync(new AssetLibraryRequest
                {
                    Operation = AssetLibraryOperation.CancelUpload,
                    Project = true,
                    UploadId = begin.UploadId,
                }, cleanup.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception) { }
            throw;
        }
    }

    private string GetUnresolvedPath(string path) => Path.GetFullPath(path);

    private object? RemoveAsset()
    {
        var assetId = ReqS("AssetId");
        var response = _connection.Editing.ManageAssetsAsync(new AssetLibraryRequest
        {
            Operation = AssetLibraryOperation.Remove,
            Project = true,
            AssetId = assetId,
            EditingSessionId = _connection.EditingSessionId,
            Change = CreateChange(),
        }, _token).AsTask().GetAwaiter().GetResult();
        if (_connection.Batch is { } batch)
        {
            for (int i = batch.Document.Assets.Count - 1; i >= 0; i--)
                if (batch.Document.Assets[i] is JsonObject asset
                    && string.Equals(ProjectDocument.GetString(asset, "AssetId"), assetId, StringComparison.Ordinal))
                    batch.Document.Assets.RemoveAt(i);
        }
        else
        {
            _connection.RefreshAfterWrite(response.Version, _token);
        }
        return null;
    }

    #endregion

    #region batch

    private object StartBatch(string? changeReason)
    {
        if (_connection.Batch is not null) throw new InvalidOperationException("A project batch is already active.");
        _connection.BeginBatch(_token);
        return new { BatchId = _connection.Batch!.Id, OperationCount = 0 };
    }

    private object CompleteBatch(string? changeReason)
    {
        if (_connection.Batch is null) throw new InvalidOperationException("No project batch is active.");
        var result = _connection.CompleteBatch(string.IsNullOrWhiteSpace(changeReason) ? "Complete project batch" : changeReason.Trim(),
            B("AsClipGroup"), _token);
        return new { BatchId = result.BatchId, OperationCount = result.OperationCount, CurrentSnapshotId = result.SnapshotId };
    }

    private object StopBatch()
    {
        var id = _connection.Batch?.Id ?? throw new InvalidOperationException("No project batch is active.");
        _connection.CancelBatch();
        return new { BatchId = id, Cancelled = true, Saved = false };
    }

    #endregion
}
