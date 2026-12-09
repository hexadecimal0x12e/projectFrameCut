using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

internal sealed partial class ProjectSession
{
    private const string SubtitleDataKey = "SubtitleData";
    private const string TextEntriesKey = "TextEntries";
    private const string TextStyleFromKey = "TextStyleProvider_FromPlugin";
    private const string TextStyleTypeKey = "TextStyleProvider_TypeName";
    private const string TextStyleParametersKey = "TextStyleProvider_Parameters";
    private const string TextStyleTextKey = "TextStyleProvider_Text";
    private const string ClipArgumentsType = "ClipArguments";
    private const string VectorComponentsKey = "VectorCanvas.Components";
    private const string VectorViewportKey = "VectorClip.Viewport";
    private const string VectorCanvasWidthKey = "VectorClip.CanvasWidth";
    private const string VectorCanvasHeightKey = "VectorClip.CanvasHeight";
    private const string VectorSourceLengthKey = "VectorClip.SourceLength";
    private const string VectorAntiAliasKey = "VectorAntiAliasMode";

    #region clip properties and geometry

    private object GetClipProperties()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var type = ProjectDocument.GetInt(clip, "ClipType");
        var bound = ProjectDocument.GetString(clip, "BindedSoundTrack");
        var audio = !string.IsNullOrWhiteSpace(bound)
            ? Document.SoundTracks.OfType<JsonObject>().FirstOrDefault(track => string.Equals(ProjectDocument.GetString(track, "Id"), bound, StringComparison.OrdinalIgnoreCase))
            : type == (int)ClipType.AudioClip ? clip : null;
        return new
        {
            ClipId = ProjectDocument.GetGuid(clip, "Id"),
            Name = ProjectDocument.GetString(clip, "Name"),
            Type = ProjectDocument.ClipTypeName(clip),
            ClipColor = ProjectDocument.GetString(clip, "ClipColor"),
            FilePath = ProjectDocument.GetString(clip, "FilePath"),
            IsInfiniteLength = ProjectDocument.GetBool(clip, "IsInfiniteLength"),
            SourceDurationFrames = ProjectDocument.GetBool(clip, "IsInfiniteLength") ? (uint?)null : ProjectDocument.GetUInt(clip, "SourceDuration"),
            AllowFreeScaleResize = ProjectDocument.GetBool(clip, "AllowFreeScaleResize"),
            ExtendToWholeDraft = ProjectDocument.GetBool(clip, "ExtendToWholeDraft"),
            TargetDecoder = type == (int)ClipType.VideoClip
                ? ProjectDocument.GetString(clip, "TargetDecoder") ?? ProjectDocument.GetString(clip, "targetdecoder") ?? "auto" : null,
            ResolvedDecoder = (string?)null,
            VideoDecoderOptions = type == (int)ClipType.VideoClip
                ? new[] { "auto", "DecoderContextFP16", "DecoderContextHWFP16", "HDRDecoderContextFP16" } : null,
            HDRBrightnessOffset = type == (int)ClipType.VideoClip ? ProjectDocument.GetDouble(clip, "HDRBrightnessOffset") : (double?)null,
            AudioClipId = audio is null ? (Guid?)null : ProjectDocument.GetGuid(audio, "Id") is var id && id != Guid.Empty ? id
                : Guid.TryParse(ProjectDocument.GetString(audio, "Id"), out var parsed) ? parsed : null,
            AudioEnabled = audio is null ? (bool?)null : ProjectDocument.GetBool(audio, "Enabled", true),
            AudioVolume = audio is null ? (float?)null : (float)ProjectDocument.GetDouble(audio, "Volume", 1),
            AudioDetached = ProjectDocument.GetBool(clip, "AudioDetached"),
            DetachedAudioClipId = (Guid?)null,
            Red = type == (int)ClipType.SolidColorClip ? (double?)ProjectDocument.GetDouble(clip, "R", 65535) : null,
            Green = type == (int)ClipType.SolidColorClip ? (double?)ProjectDocument.GetDouble(clip, "G", 65535) : null,
            Blue = type == (int)ClipType.SolidColorClip ? (double?)ProjectDocument.GetDouble(clip, "B", 65535) : null,
            Alpha = type == (int)ClipType.SolidColorClip ? (double?)ProjectDocument.GetDouble(clip, "A", 1) : null,
            MaskSourceType = type == (int)ClipType.MaskClip ? ProjectDocument.GetString(clip, "MaskSourceType") ?? "Blur" : null,
            SourceArguments = type == (int)ClipType.MaskClip ? MaskArguments(clip) : null,
            AntiAliasMode = SupportsNativeEffects(clip) ? ProjectDocument.GetString(clip, VectorAntiAliasKey) is { Length: > 0 } mode ? mode : "Default" : null,
        };
    }

    private object? MaskArguments(JsonObject clip)
    {
        const string prefix = "__MaskSource_";
        var fields = clip.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(pair => new { FieldId = pair.Key[prefix.Length..], Value = ProjectDocument.ReadNode(pair.Value) }).ToArray();
        return fields.Length == 0 ? null : fields;
    }

    private static bool SupportsNativeEffects(JsonObject clip)
    {
        int type = ProjectDocument.GetInt(clip, "ClipType");
        return type is (int)ClipType.TextClip or (int)ClipType.SubtitleClip or (int)ClipType.VectorCanvasClip or (int)ClipType.VectorComponentClip
            || string.Equals(Path.GetExtension(ProjectDocument.GetString(clip, "FilePath") ?? ""), ".svg", StringComparison.OrdinalIgnoreCase);
    }

    private object SetClipProperties()
    {
        var id = G("ClipId");
        var clip = Document.RequireEditableClip(id);
        int type = Document.FindRealClip(id) is not null ? ProjectDocument.GetInt(clip, "ClipType") : (int)ClipType.AudioClip;
        if ((Has("TargetDecoder") || Has("HDRBrightnessOffset")) && type != (int)ClipType.VideoClip)
            throw new ArgumentException("Video source properties require a video clip.");
        if (new[] { "Red", "Green", "Blue", "Alpha" }.Any(Has) && type != (int)ClipType.SolidColorClip)
            throw new ArgumentException("Color channels require a solid color clip.");
        if ((Has("MaskSourceType") || Has("SourceArguments")) && type != (int)ClipType.MaskClip)
            throw new ArgumentException("Mask source properties require a mask clip.");
        if ((Has("AudioEnabled") || Has("AudioVolume") || Has("DetachAudio")) && AudioTarget(clip, type) is null)
            throw new ArgumentException("Clip has no audio track.");
        if (Has("Name")) clip["Name"] = ReqS("Name");
        if (Has("ClipColor"))
        {
            var color = S("ClipColor");
            if (string.IsNullOrWhiteSpace(color)) clip.Remove("ClipColor");
            else clip["ClipColor"] = color;
        }
        if (Has("AllowFreeScaleResize")) clip["AllowFreeScaleResize"] = B("AllowFreeScaleResize");
        if (Has("ExtendToWholeDraft"))
        {
            bool extend = B("ExtendToWholeDraft");
            if (extend)
            {
                if (!ProjectDocument.GetBool(clip, "IsInfiniteLength")
                    || ProjectDocument.GetInt(clip, "LayerIndex") < ProjectDocument.SubTrackOffset
                    || Document.Clips.OfType<JsonObject>().Any(other => ProjectDocument.GetGuid(other, "Id") != ProjectDocument.GetGuid(clip, "Id")
                        && ProjectDocument.GetInt(other, "LayerIndex") == ProjectDocument.GetInt(clip, "LayerIndex")
                        && ProjectDocument.GetBool(other, "ShouldDisplayInUI", true)))
                    throw new ArgumentException("Extending to the whole draft requires an infinite clip alone on a subtrack.");
            }
            clip["ExtendToWholeDraft"] = extend;
        }
        if (Has("TargetDecoder"))
        {
            var decoder = ReqS("TargetDecoder");
            clip["TargetDecoder"] = decoder;
            clip.Remove("targetdecoder");
        }
        if (Has("HDRBrightnessOffset"))
        {
            double offset = D("HDRBrightnessOffset");
            if (offset is < -1 or > 1) throw new ArgumentException("HDRBrightnessOffset must be between -1 and 1.");
            clip["HDRBrightnessOffset"] = offset;
        }
        foreach (var (parameter, key) in new[] { ("Red", "R"), ("Green", "G"), ("Blue", "B") })
            if (Has(parameter))
            {
                int value = I(parameter);
                if (value is < 0 or > 65535) throw new ArgumentException($"{parameter} must be between 0 and 65535.");
                clip[key] = (ushort)value;
            }
        if (Has("Alpha"))
        {
            double alpha = D("Alpha");
            if (alpha is < 0 or > 1) throw new ArgumentException("Alpha must be between 0 and 1.");
            clip["A"] = (float)alpha;
        }
        if (Has("AntiAliasMode"))
        {
            if (!SupportsNativeEffects(clip)) throw new ArgumentException("Clip does not support vector antialiasing.");
            var mode = ReqS("AntiAliasMode");
            var canonical = new[] { "Default", "None", "SSAA2x", "SSAA4x", "SSAA8x" }
                .FirstOrDefault(value => value.Equals(mode, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("Invalid AntiAliasMode.");
            clip[VectorAntiAliasKey] = canonical == "Default" ? "" : canonical;
        }
        if (Has("MaskSourceType")) clip["MaskSourceType"] = ReqS("MaskSourceType");
        if (Has("SourceArguments"))
            foreach (var (key, value) in FieldMap("SourceArguments"))
            {
                var name = "__MaskSource_" + key;
                if (value is null) clip.Remove(name);
                else clip[name] = value.DeepClone();
            }
        var audio = AudioTarget(clip, type);
        if (Has("AudioEnabled")) audio!["Enabled"] = B("AudioEnabled");
        if (Has("AudioVolume"))
        {
            double volume = D("AudioVolume");
            if (volume is < 0 or > 1) throw new ArgumentException("AudioVolume must be between 0 and 1.");
            audio!["Volume"] = (float)volume;
        }
        if (B("DetachAudio"))
        {
            if (type != (int)ClipType.VideoClip || audio is null || !ProjectDocument.GetBool(audio, "GeneratedFromVideo"))
                throw new ArgumentException("Only a generated video audio track can be detached.");
            clip["BindedSoundTrack"] = "";
            clip["AudioDetached"] = true;
            for (int i = Document.SoundTracks.Count - 1; i >= 0; i--)
                if (ReferenceEquals(Document.SoundTracks[i], audio)) Document.SoundTracks.RemoveAt(i);
        }
        Commit();
        return GetClipProperties();
    }

    private JsonObject? AudioTarget(JsonObject clip, int? typeOverride = null)
    {
        var bound = ProjectDocument.GetString(clip, "BindedSoundTrack");
        if (!string.IsNullOrWhiteSpace(bound))
            return Document.SoundTracks.OfType<JsonObject>().FirstOrDefault(track =>
                string.Equals(ProjectDocument.GetString(track, "Id"), bound, StringComparison.OrdinalIgnoreCase));
        int type = typeOverride ?? ProjectDocument.GetInt(clip, "ClipType");
        return type == (int)ClipType.AudioClip ? clip : null;
    }

    private object GetClipGeometry()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (ProjectDocument.GetInt(clip, "ClipType") is (int)ClipType.AudioClip or (int)ClipType.MarkingClip)
            throw new ArgumentException("Clip has no picture geometry.");
        return GeometrySnapshot(clip);
    }

    private object GeometrySnapshot(JsonObject clip)
    {
        int width = ProjectDocument.GetInt(clip, "TargetWidth");
        int height = ProjectDocument.GetInt(clip, "TargetHeight");
        int automaticWidth = width <= 0 ? Document.ProjectWidth() : width;
        int automaticHeight = height <= 0 ? Document.ProjectHeight() : height;
        bool crop = ProjectDocument.GetBool(clip, "__Internal_DirectCropEnabled__");
        return new
        {
            ClipId = ProjectDocument.GetGuid(clip, "Id"),
            WidthPixels = automaticWidth,
            HeightPixels = automaticHeight,
            AutomaticWidth = width <= 0,
            AutomaticHeight = height <= 0,
            XPixels = ProjectDocument.GetInt(clip, "TargetX"),
            YPixels = ProjectDocument.GetInt(clip, "TargetY"),
            RotationDegrees = ProjectDocument.GetDouble(clip, "Rotation"),
            Opacity = ProjectDocument.GetDouble(clip, "Opacity", 1),
            CropEnabled = crop,
            CropXPixels = crop ? ProjectDocument.GetInt(clip, "StartingX") : 0,
            CropYPixels = crop ? ProjectDocument.GetInt(clip, "StartingY") : 0,
            CropWidthPixels = crop ? ProjectDocument.GetInt(clip, "__Internal_DirectCropWidth__", automaticWidth) : automaticWidth,
            CropHeightPixels = crop ? ProjectDocument.GetInt(clip, "__Internal_DirectCropHeight__", automaticHeight) : automaticHeight,
            CropRotationDegrees = 0d,
        };
    }

    private object SetClipGeometry()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (ProjectDocument.GetInt(clip, "ClipType") is (int)ClipType.AudioClip or (int)ClipType.MarkingClip)
            throw new ArgumentException("Clip has no picture geometry.");
        bool cropChanged = new[] { "CropEnabled", "CropXPixels", "CropYPixels", "CropWidthPixels", "CropHeightPixels", "CropRotationDegrees" }.Any(Has);
        if (cropChanged)
        {
            bool enabled = B("CropEnabled", ProjectDocument.GetBool(clip, "__Internal_DirectCropEnabled__"));
            int x = I("CropXPixels", ProjectDocument.GetInt(clip, "StartingX"));
            int y = I("CropYPixels", ProjectDocument.GetInt(clip, "StartingY"));
            int width = I("CropWidthPixels", ProjectDocument.GetInt(clip, "__Internal_DirectCropWidth__", Document.ProjectWidth()));
            int height = I("CropHeightPixels", ProjectDocument.GetInt(clip, "__Internal_DirectCropHeight__", Document.ProjectHeight()));
            if (x < 0 || y < 0 || width <= 0 || height <= 0) throw new ArgumentException("Invalid crop geometry.");
            clip["__Internal_DirectCropEnabled__"] = enabled;
            if (enabled)
            {
                clip["__Internal_DirectCropWidth__"] = width;
                clip["__Internal_DirectCropHeight__"] = height;
                clip["StartingX"] = x;
                clip["StartingY"] = y;
                if (!Has("WidthPixels")) clip["TargetWidth"] = width;
                if (!Has("HeightPixels")) clip["TargetHeight"] = height;
            }
            else
            {
                clip.Remove("__Internal_DirectCropWidth__");
                clip.Remove("__Internal_DirectCropHeight__");
            }
        }
        if (Has("WidthPixels")) clip["TargetWidth"] = I("WidthPixels");
        if (Has("HeightPixels")) clip["TargetHeight"] = I("HeightPixels");
        if (Has("XPixels")) clip["TargetX"] = I("XPixels");
        if (Has("YPixels")) clip["TargetY"] = I("YPixels");
        if (Has("RotationDegrees"))
        {
            double angle = D("RotationDegrees");
            if (!double.IsFinite(angle)) throw new ArgumentException("Invalid rotation angle.");
            clip["Rotation"] = angle;
        }
        if (Has("Opacity"))
        {
            double opacity = D("Opacity");
            if (!double.IsFinite(opacity) || opacity is < 0 or > 1) throw new ArgumentException("Invalid opacity.");
            clip["Opacity"] = opacity;
        }
        if (ProjectDocument.GetInt(clip, "ClipType") == (int)ClipType.SolidColorClip)
        {
            clip["SolidColorOutputWidth"] = ProjectDocument.GetInt(clip, "TargetWidth");
            clip["SolidColorOutputHeight"] = ProjectDocument.GetInt(clip, "TargetHeight");
            clip["SolidColorUseFixedOutputSize"] = true;
        }
        if (Has("CropEnabled") || new[] { "WidthPixels", "HeightPixels", "XPixels", "YPixels", "RotationDegrees", "Opacity" }.Any(Has))
            ClearClipArgumentOverrides(clip);
        Commit();
        return GeometrySnapshot(clip);
    }

    private void ClearClipArgumentOverrides(JsonObject clip)
    {
        if (FindProvider(clip, ClipArgumentsProvider(clip)) is not { } arguments) return;
        if (ProjectDocument.GetObject(arguments, "StaticFields") is not { } fields) return;
        foreach (var key in new[] { "TargetWidth", "TargetHeight", "TargetX", "TargetY", "Rotation", "Opacity" })
        {
            fields.Remove(key);
            RemoveBinding(arguments, key);
        }
    }

    #endregion

    #region settings

    private object GetSettings() => new
    {
        Name = Document.ProjectName(),
        WidthPixels = Document.ProjectWidth(),
        HeightPixels = Document.ProjectHeight(),
        FrameRate = Document.FrameRate(),
        CoverPath = ProjectDocument.GetString(Document.Project, "ThumbPath"),
        EnableHDR = ReadProjectProperty("EnableHDR") is { } hdr && bool.TryParse(hdr, out var enable) && enable,
        HdrMaximumBrightness = ReadProjectProperty("HdrMaximumBrightness") is { } peak && int.TryParse(peak, out var brightness) ? brightness : 1000,
        SdrClipBrightness = ReadProjectProperty("SdrClipBrightness") is { } sdr && int.TryParse(sdr, out var value) ? value : 203,
        WriteCoverAsFirstFrame = ReadProjectProperty("WriteCoverAsFirstFrame") is { } write && bool.TryParse(write, out var enabled) && enabled,
        UserDefinedProperties = UserProperties(),
    };

    private string? ReadProjectProperty(string key)
        => ProjectDocument.GetObject(Document.Project, "Properties") is { } properties
            ? ProjectDocument.GetString(properties, key) : null;

    private Dictionary<string, string> UserProperties()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ProjectDocument.GetObject(Document.Project, "UserDefinedProperties") is { } properties)
            foreach (var (key, value) in properties)
                if (value is not null) result[key] = ProjectDocument.AsString(value) ?? "";
        return result;
    }

    private object SetSettings()
    {
        if (_connection.Batch is null)
        {
            var node = TryServerEdit(ProjectEditKind.SetSettings, _p);
            return node is null ? GetSettings() : ProjectDocument.ReadNode(node)!;
        }
        if (Has("FrameRate")) Document.Project["TargetFrameRate"] = U("FrameRate");
        if (Has("WidthPixels")) Document.Project["RelativeWidth"] = I("WidthPixels");
        if (Has("HeightPixels")) Document.Project["RelativeHeight"] = I("HeightPixels");
        var properties = ProjectDocument.GetObject(Document.Project, "Properties") ?? (JsonObject)(Document.Project["Properties"] = new JsonObject());
        if (Has("EnableHDR")) properties["EnableHDR"] = B("EnableHDR").ToString();
        if (Has("HdrMaximumBrightness")) properties["HdrMaximumBrightness"] = U("HdrMaximumBrightness").ToString(CultureInfo.InvariantCulture);
        if (Has("SdrClipBrightness")) properties["SdrClipBrightness"] = U("SdrClipBrightness").ToString(CultureInfo.InvariantCulture);
        if (Has("WriteCoverAsFirstFrame")) properties["WriteCoverAsFirstFrame"] = B("WriteCoverAsFirstFrame").ToString();
        if (B("ClearCover"))
        {
            Document.Project.Remove("ThumbPath");
            properties["WriteCoverAsFirstFrame"] = "False";
        }
        else if (Has("CoverFilePath"))
        {
            var cover = Path.GetFullPath(ReqS("CoverFilePath"));
            if (!File.Exists(cover)) throw new FileNotFoundException("Cover file not found.", cover);
            var relative = Path.Combine("assets", "covers", $"{Guid.NewGuid():N}{Path.GetExtension(cover)}");
            var destination = Path.Combine(Document.ProjectRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(cover, destination, overwrite: true);
            Document.Project["ThumbPath"] = relative.Replace('\\', '/');
        }
        if (Has("UserDefinedProperties"))
        {
            var user = ProjectDocument.GetObject(Document.Project, "UserDefinedProperties")
                ?? (JsonObject)(Document.Project["UserDefinedProperties"] = new JsonObject());
            foreach (var (key, value) in FieldMap("UserDefinedProperties"))
            {
                if (value is null) user.Remove(key);
                else user[key] = ProjectDocument.AsString(value) ?? value.ToJsonString();
            }
        }
        UpdateProjectSettingsSnapshot();
        Commit();
        return GetSettings();
    }

    private void UpdateProjectSettingsSnapshot()
    {
        var snapshot = ProjectDocument.GetObject(Document.Timeline, "ProjectSettings") ?? new JsonObject();
        snapshot["FrameRate"] = ProjectDocument.GetUInt(Document.Project, "TargetFrameRate");
        snapshot["Width"] = ProjectDocument.GetInt(Document.Project, "RelativeWidth");
        snapshot["Height"] = ProjectDocument.GetInt(Document.Project, "RelativeHeight");
        snapshot["CoverPath"] = ProjectDocument.GetString(Document.Project, "ThumbPath");
        snapshot["Properties"] = ProjectDocument.GetObject(Document.Project, "Properties")?.DeepClone();
        snapshot["UserDefinedProperties"] = ProjectDocument.GetObject(Document.Project, "UserDefinedProperties")?.DeepClone();
        Document.Timeline["ProjectSettings"] = snapshot;
    }

    #endregion

    #region source clips

    private object AddSourceClip(GuiProjectOperation operation)
    {
        int track = I("TrackId");
        RequireTrack(track);
        int type = operation == GuiProjectOperation.AddSolidColorClip ? (int)ClipType.SolidColorClip
            : operation == GuiProjectOperation.AddMaskClip ? (int)ClipType.MaskClip : (int)ClipType.VideoClip;
        var clip = CreateEmptyClip(S("Name") ?? "New Clip", type, track);
        if (operation == GuiProjectOperation.AddSolidColorClip)
        {
            clip["R"] = (ushort)Math.Clamp(I("Red", 65535), 0, 65535);
            clip["G"] = (ushort)Math.Clamp(I("Green", 65535), 0, 65535);
            clip["B"] = (ushort)Math.Clamp(I("Blue", 65535), 0, 65535);
            double alpha = D("Alpha", 1);
            if (alpha is < 0 or > 1) throw new ArgumentException("Alpha must be between 0 and 1.");
            clip["A"] = (float)alpha;
            clip["SolidColorOutputWidth"] = ProjectDocument.GetInt(clip, "TargetWidth");
            clip["SolidColorOutputHeight"] = ProjectDocument.GetInt(clip, "TargetHeight");
            clip["SolidColorUseFixedOutputSize"] = true;
        }
        else if (operation == GuiProjectOperation.AddMaskClip)
        {
            clip["MaskSourceType"] = ReqS("SourceType");
            clip["AllowFreeScaleResize"] = true;
            if (Has("SourceArguments"))
                foreach (var (key, value) in FieldMap("SourceArguments"))
                    if (value is not null) clip["__MaskSource_" + key] = value.DeepClone();
        }
        Document.AddClip(clip);
        Commit();
        return ProjectDocument.ClipSnapshot(clip);
    }

    private object GetMaskSourceTypes()
    {
        var typeName = S("TypeName");
        return Catalog().Masks
            .Where(mask => string.IsNullOrEmpty(typeName) || mask.TypeName.Equals(typeName, StringComparison.OrdinalIgnoreCase))
            .Select(mask => new { mask.TypeName, Fields = mask.Fields }).ToArray();
    }

    private object AddExternalSourceClip()
    {
        int track = I("TrackId");
        RequireTrack(track);
        var kind = ReqS("SourceKind");
        var response = _connection.Render.CreateExternalSourcePathAsync(new ExternalSourcePathRequest
        {
            ProjectRoot = Document.ProjectRoot,
            ImportId = GNull("ImportId") ?? Guid.Empty,
            ClientId = GNull("ClientId") ?? Guid.Empty,
            SourceId = ReqS("SourceId"),
            SourceKind = kind,
        }, _token).AsTask().GetAwaiter().GetResult();
        if (string.IsNullOrWhiteSpace(response.Path)) throw new InvalidOperationException("The render backend returned an empty external source path.");
        if (kind.Equals("Mask", StringComparison.OrdinalIgnoreCase))
        {
            var mask = CreateEmptyClip(S("Name") ?? response.Name, (int)ClipType.MaskClip, track);
            mask["MaskSourceType"] = response.Path;
            mask["AllowFreeScaleResize"] = true;
            if (Has("SourceArguments"))
                foreach (var (key, value) in FieldMap("SourceArguments"))
                    if (value is not null) mask["__MaskSource_" + key] = value.DeepClone();
            ApplyClipParameters(mask);
            Document.AddClip(mask);
            Commit();
            return ProjectDocument.ClipSnapshot(mask);
        }
        bool audio = kind.Equals("Audio", StringComparison.OrdinalIgnoreCase);
        var clip = CreateEmptyClip(S("Name") ?? response.Name, audio ? (int)ClipType.AudioClip : (int)ClipType.VideoClip, track);
        clip["FilePath"] = response.Path;
        clip["SourceDuration"] = response.Duration > 0 ? (uint)Math.Min(response.Duration, uint.MaxValue) : null;
        clip["IsInfiniteLength"] = response.Duration <= 0;
        if (response.Fps > 0) clip["FrameTime"] = (float)(1d / response.Fps);
        if (!audio)
        {
            if (response.Width > 0) clip["TargetWidth"] = response.Width;
            if (response.Height > 0) clip["TargetHeight"] = response.Height;
        }
        ApplyClipParameters(clip);
        var stored = AddCreatedClip(clip);
        Commit();
        SyncGeneratedAudio(stored);
        return ProjectDocument.ClipSnapshot(Document.RequireClip(ProjectDocument.GetGuid(stored, "Id")));
    }

    #endregion

    #region subtitles

    private JsonObject SubtitleData(JsonObject clip)
        => ProjectDocument.GetObject(clip, SubtitleDataKey) ?? new JsonObject();

    private static JsonObject NewSubtitleStyle(double height) => new()
    {
        ["Text"] = "",
        ["FontName"] = "HarmonyOS Sans SC",
        ["FontStyle"] = "Regular",
        ["FontSize"] = Math.Max(12, height * 48f / 1080),
        ["FillR"] = 65535, ["FillG"] = 65535, ["FillB"] = 65535, ["FillA"] = 1,
        ["StrokeR"] = 0, ["StrokeG"] = 0, ["StrokeB"] = 0, ["StrokeA"] = 1,
        ["StrokeThickness"] = Math.Max(1, height * 2f / 1080),
        ["Alignment"] = 0,
    };

    private object GetSubtitleClips()
    {
        var clipId = GNull("ClipId");
        var trackId = INull("TrackId");
        return Document.Clips.OfType<JsonObject>()
            .Where(clip => ProjectDocument.GetInt(clip, "ClipType") == (int)ClipType.SubtitleClip)
            .Where(clip => clipId is null || ProjectDocument.GetGuid(clip, "Id") == clipId)
            .Where(clip => trackId is null || ProjectDocument.GetInt(clip, "LayerIndex") == trackId)
            .Select(SubtitleSnapshot).ToArray();
    }

    private object SubtitleSnapshot(JsonObject clip)
    {
        var data = SubtitleData(clip);
        var cues = ProjectDocument.GetArray(data, "Cues")?.OfType<JsonObject>()
            .OrderBy(cue => ProjectDocument.GetLong(cue, "StartMilliseconds")).ToArray() ?? [];
        return new
        {
            ClipId = ProjectDocument.GetGuid(clip, "Id"),
            Name = ProjectDocument.GetString(clip, "Name"),
            TrackId = ProjectDocument.GetInt(clip, "LayerIndex"),
            StartFrame = ProjectDocument.GetUInt(clip, "StartFrame"),
            DurationFrames = ProjectDocument.GetUInt(clip, "Duration"),
            SourceStartFrame = ProjectDocument.GetUInt(clip, "RelativeStartFrame"),
            CueCount = cues.Length,
            Cues = cues.Select(cue => SubtitleCueSnapshot(ProjectDocument.GetGuid(clip, "Id"), cue)).ToArray(),
        };
    }

    private static object SubtitleCueSnapshot(Guid clipId, JsonObject cue) => new
    {
        ClipId = clipId,
        CueId = ProjectDocument.GetGuid(cue, "Id"),
        StartMilliseconds = ProjectDocument.GetLong(cue, "StartMilliseconds"),
        EndMilliseconds = ProjectDocument.GetLong(cue, "EndMilliseconds"),
        Markdown = ProjectDocument.GetString(cue, "Markdown") ?? "",
        SourceLine = ProjectDocument.GetInt(cue, "SourceLine"),
    };

    private object AddSubtitleClip()
    {
        int track = I("TrackId");
        RequireTrack(track);
        var data = ReadSubtitles(NewSubtitleData());
        var clip = CreateEmptyClip(S("Name") ?? (Has("FilePath") ? Path.GetFileNameWithoutExtension(S("FilePath")) : "Subtitles"),
            (int)ClipType.SubtitleClip, track);
        var style = ProjectDocument.GetObject(data, "Style")!;
        style["FontSize"] = Math.Max(12, Document.ProjectHeight() * 48f / 1080);
        style["StrokeThickness"] = Math.Max(1, Document.ProjectHeight() * 2f / 1080);
        data["BottomMargin"] = Math.Max(12, Document.ProjectHeight() * 60f / 1080);
        if (!Has("DurationFrames") && ProjectDocument.GetArray(data, "Cues") is { Count: > 0 } cues)
        {
            long end = cues.OfType<JsonObject>().Max(cue => ProjectDocument.GetLong(cue, "EndMilliseconds"));
            clip["Duration"] = Math.Max(1, FrameAt(end, Document.FrameRate()));
        }
        clip[SubtitleDataKey] = data;
        Document.AddClip(clip);
        Commit();
        return SubtitleSnapshot(clip);
    }

    private JsonObject NewSubtitleData() => new()
    {
        ["Cues"] = new JsonArray(),
        ["Style"] = NewSubtitleStyle(Document.ProjectHeight()),
        ["BottomMargin"] = Math.Max(12, Document.ProjectHeight() * 60f / 1080),
    };

    private object SetSubtitleClip()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (ProjectDocument.GetInt(clip, "ClipType") != (int)ClipType.SubtitleClip)
            throw new ArgumentException("Clip is not a subtitle clip.");
        var data = ReadSubtitles((JsonObject)SubtitleData(clip).DeepClone());
        if (Has("OffsetMilliseconds"))
        {
            long offset = L("OffsetMilliseconds");
            foreach (var cue in ProjectDocument.GetArray(data, "Cues")!.OfType<JsonObject>())
            {
                cue["StartMilliseconds"] = ProjectDocument.GetLong(cue, "StartMilliseconds") + offset;
                cue["EndMilliseconds"] = ProjectDocument.GetLong(cue, "EndMilliseconds") + offset;
            }
        }
        ValidateSubtitles(data);
        if (B("FitLength") && ProjectDocument.GetArray(data, "Cues") is { Count: > 0 } cues)
        {
            long end = cues.OfType<JsonObject>().Max(cue => ProjectDocument.GetLong(cue, "EndMilliseconds"));
            uint relative = ProjectDocument.GetUInt(clip, "RelativeStartFrame");
            uint endFrame = FrameAt(end, Document.FrameRate());
            if (endFrame <= relative) throw new ArgumentException("Subtitles end before the clip's source start.");
            clip["Duration"] = endFrame - relative;
        }
        clip[SubtitleDataKey] = data;
        Commit();
        return SubtitleSnapshot(clip);
    }

    private object GetSubtitleCues()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (ProjectDocument.GetInt(clip, "ClipType") != (int)ClipType.SubtitleClip)
            throw new ArgumentException("Clip is not a subtitle clip.");
        var cueId = GNull("CueId");
        return ProjectDocument.GetArray(SubtitleData(clip), "Cues")?.OfType<JsonObject>()
            .Where(cue => cueId is null || ProjectDocument.GetGuid(cue, "Id") == cueId)
            .OrderBy(cue => ProjectDocument.GetLong(cue, "StartMilliseconds"))
            .Select(cue => SubtitleCueSnapshot(ProjectDocument.GetGuid(clip, "Id"), cue)).ToArray() ?? [];
    }

    private object AddSubtitleCue()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var data = (JsonObject)SubtitleData(clip).DeepClone();
        var cue = new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["StartMilliseconds"] = L("StartMilliseconds"),
            ["EndMilliseconds"] = L("EndMilliseconds"),
            ["Markdown"] = S("Markdown") ?? "",
            ["SourceLine"] = 0,
        };
        (ProjectDocument.GetArray(data, "Cues") ?? (JsonArray)(data["Cues"] = new JsonArray())).Add(cue);
        ValidateSubtitles(data);
        clip[SubtitleDataKey] = data;
        Commit();
        return SubtitleCueSnapshot(ProjectDocument.GetGuid(clip, "Id"), cue);
    }

    private object SetSubtitleCue()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var data = (JsonObject)SubtitleData(clip).DeepClone();
        var cue = ProjectDocument.GetArray(data, "Cues")?.OfType<JsonObject>()
            .FirstOrDefault(item => ProjectDocument.GetGuid(item, "Id") == G("CueId"))
            ?? throw new KeyNotFoundException("Subtitle cue not found.");
        if (Has("StartMilliseconds")) cue["StartMilliseconds"] = L("StartMilliseconds");
        if (Has("EndMilliseconds")) cue["EndMilliseconds"] = L("EndMilliseconds");
        if (Has("Markdown")) cue["Markdown"] = S("Markdown") ?? "";
        ValidateSubtitles(data);
        clip[SubtitleDataKey] = data;
        Commit();
        return SubtitleCueSnapshot(ProjectDocument.GetGuid(clip, "Id"), cue);
    }

    private object? RemoveSubtitleCue()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var data = (JsonObject)SubtitleData(clip).DeepClone();
        var cues = ProjectDocument.GetArray(data, "Cues") ?? new JsonArray();
        var cue = cues.OfType<JsonObject>().FirstOrDefault(item => ProjectDocument.GetGuid(item, "Id") == G("CueId"))
            ?? throw new KeyNotFoundException("Subtitle cue not found.");
        cues.Remove(cue);
        ValidateSubtitles(data);
        clip[SubtitleDataKey] = data;
        Commit();
        return null;
    }

    private JsonObject ReadSubtitles(JsonObject data)
    {
        if (Has("FilePath") && Has("Cues")) throw new ArgumentException("Choose FilePath or Cues.");
        var cues = ProjectDocument.GetArray(data, "Cues") ?? (JsonArray)(data["Cues"] = new JsonArray());
        if (Has("FilePath"))
        {
            cues.Clear();
            var path = GetUnresolvedPath(ReqS("FilePath"));
            var encoding = S("EncodingName");
            foreach (var cue in SubtitleImport.Parse(path, encoding)) cues.Add(cue);
        }
        else if (Has("Cues"))
        {
            cues.Clear();
            if (ProjectDocument.GetArray(_p, "Cues") is { } provided)
                foreach (var item in provided.OfType<JsonObject>())
                {
                    var cue = new JsonObject
                    {
                        ["Id"] = item["CueId"] is { } id && Guid.TryParse(ProjectDocument.AsString(id), out var guid) ? guid.ToString("D") : Guid.NewGuid().ToString("D"),
                        ["StartMilliseconds"] = ProjectDocument.GetLong(item, "StartMilliseconds"),
                        ["EndMilliseconds"] = ProjectDocument.GetLong(item, "EndMilliseconds"),
                        ["Markdown"] = ProjectDocument.GetString(item, "Markdown") ?? "",
                        ["SourceLine"] = ProjectDocument.GetInt(item, "SourceLine"),
                    };
                    cues.Add(cue);
                }
        }
        ValidateSubtitles(data);
        return data;
    }

    private void ValidateSubtitles(JsonObject data)
    {
        var cues = ProjectDocument.GetArray(data, "Cues")?.OfType<JsonObject>()
            .OrderBy(cue => ProjectDocument.GetLong(cue, "StartMilliseconds")).ToArray() ?? [];
        long previousEnd = -1;
        var ids = new HashSet<Guid>();
        foreach (var cue in cues)
        {
            long start = ProjectDocument.GetLong(cue, "StartMilliseconds");
            long end = ProjectDocument.GetLong(cue, "EndMilliseconds");
            if (start < 0 || end <= start) throw new ArgumentException($"Invalid subtitle time: {start}–{end}.");
            if (start < previousEnd) throw new ArgumentException("Subtitle cues must not overlap.");
            if (!ids.Add(ProjectDocument.GetGuid(cue, "Id"))) throw new ArgumentException("Subtitle cue IDs must be unique.");
            previousEnd = end;
        }
    }

    private static uint FrameAt(long milliseconds, uint frameRate)
        => milliseconds < 0 || frameRate == 0 ? throw new ArgumentOutOfRangeException(nameof(milliseconds))
            : checked((uint)decimal.Ceiling((decimal)milliseconds * frameRate / 1000));

    #endregion

    #region text

    private object GetTextStyles()
    {
        var styleId = S("StyleId");
        return Catalog().TextStyles
            .Where(style => string.IsNullOrEmpty(styleId) || style.TypeName.Equals(styleId, StringComparison.OrdinalIgnoreCase))
            .Select(style => new { StyleId = style.TypeName, FromPlugin = style.PluginId, style.DisplayName, style.SampleText, Fields = style.Fields })
            .ToArray();
    }

    private object GetTextStyleFields()
    {
        var style = ResolveTextStyle(ReqS("StyleId"));
        return style.Fields.Select(field => new
        {
            FieldId = field.Id,
            FieldType = field.TypeName,
            field.DefaultValue,
            field.MinValue,
            field.MaxValue,
            field.PresetOptions,
            field.Remarks,
        }).ToArray();
    }

    private TextStyleCapability ResolveTextStyle(string styleId)
        => Catalog().TextStyles.FirstOrDefault(style => style.TypeName.Equals(styleId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("Text style not found.");

    private object AddTextClip()
    {
        int track = I("TrackId");
        RequireTrack(track);
        var style = ResolveTextStyle(ReqS("StyleId"));
        var text = ReqS("Text");
        var clip = CreateEmptyClip(S("Name") ?? text, (int)ClipType.TextClip, track);
        clip["IsInfiniteLength"] = true;
        var parameters = new JsonObject();
        foreach (var field in style.Fields) parameters[field.Id] = field.DefaultValue;
        if (Fields() is { } overrides)
            foreach (var (key, value) in overrides) parameters[key] = ProjectDocument.AsString(value) ?? value.ToJsonString() ?? "";
        parameters["Text"] = text;
        clip[TextStyleFromKey] = style.PluginId;
        clip[TextStyleTypeKey] = style.TypeName;
        clip[TextStyleParametersKey] = parameters;
        clip[TextStyleTextKey] = text;
        clip[TextEntriesKey] = new JsonArray(BuildTextEntry(parameters));
        ApplyClipParameters(clip);
        Document.AddClip(clip);
        Commit();
        return ProjectDocument.ClipSnapshot(clip);
    }

    private object SetTextClipStyle()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (ProjectDocument.GetInt(clip, "ClipType") != (int)ClipType.TextClip)
            throw new ArgumentException("Clip is not a text clip.");
        var parameters = ProjectDocument.GetObject(clip, TextStyleParametersKey)?.DeepClone() as JsonObject ?? new JsonObject();
        foreach (var (key, value) in FieldMap()) parameters[key] = ProjectDocument.AsString(value) ?? value.ToJsonString() ?? "";
        clip[TextStyleParametersKey] = parameters;
        clip.Remove("TextStyleProvider_State");
        clip[TextStyleTextKey] = ProjectDocument.GetString(parameters, "Text") ?? "";
        clip[TextEntriesKey] = new JsonArray(BuildTextEntry(parameters));
        Commit();
        return ProjectDocument.ClipSnapshot(clip);
    }

    private static JsonObject BuildTextEntry(JsonObject parameters)
    {
        var entry = new JsonObject
        {
            ["Text"] = ProjectDocument.GetString(parameters, "Text") ?? "",
            ["FontName"] = ProjectDocument.GetString(parameters, "FontFamily") ?? ProjectDocument.GetString(parameters, "FontName") ?? "HarmonyOS Sans SC",
            ["FontStyle"] = ProjectDocument.GetString(parameters, "FontStyle") ?? "Regular",
            ["FallbackFonts"] = new JsonArray(),
            ["FontSize"] = Number(parameters, "FontSize", 48),
            ["X"] = Number(parameters, "X", 0),
            ["Y"] = Number(parameters, "Y", 0),
            ["LayerIndex"] = 0,
            ["Rotation"] = Number(parameters, "Rotation", 0),
            ["FillR"] = 65535, ["FillG"] = 65535, ["FillB"] = 65535, ["FillA"] = 1,
            ["StrokeR"] = 0, ["StrokeG"] = 0, ["StrokeB"] = 0, ["StrokeA"] = 0,
            ["StrokeThickness"] = 0,
            ["CharacterSpacing"] = Number(parameters, "CharacterSpacing", 0),
            ["WordSpacing"] = Number(parameters, "WordSpacing", 0),
            ["LineSpacing"] = Number(parameters, "LineSpacing", 0),
            ["Alignment"] = Number(parameters, "Alignment", 0),
            ["Decoration"] = 0,
            ["FlowDirection"] = 0,
            ["VariationAxes"] = new JsonObject(),
            ["UseVerticalLayout"] = false,
            ["KeepNonCJKTextAsHorizontal"] = false,
            ["ScaleWithTarget"] = true,
            ["VerticalAlignment"] = "Top",
            ["LayoutMode"] = "FillClip",
        };
        if (ProjectDocument.GetString(parameters, "Color") is { } color && TryParseColor(color, out var r, out var g, out var b, out var a))
        {
            entry["FillR"] = r;
            entry["FillG"] = g;
            entry["FillB"] = b;
            entry["FillA"] = a;
        }
        return entry;
    }

    private static double Number(JsonObject obj, string key, double fallback)
    {
        var text = ProjectDocument.GetString(obj, key);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }

    private static bool TryParseColor(string text, out ushort r, out ushort g, out ushort b, out double a)
    {
        r = g = b = 0;
        a = 1;
        text = text.Trim().TrimStart('#');
        try
        {
            if (text.Length == 8)
            {
                a = Convert.ToByte(text[..2], 16) / 255d;
                text = text[2..];
            }
            if (text.Length != 6) return false;
            r = (ushort)(Convert.ToByte(text[..2], 16) * 257);
            g = (ushort)(Convert.ToByte(text[2..4], 16) * 257);
            b = (ushort)(Convert.ToByte(text[4..], 16) * 257);
            return true;
        }
        catch (FormatException) { return false; }
        catch (OverflowException) { return false; }
    }

    #endregion

    #region vectors

    private object GetVectorComponentTypes()
    {
        var typeName = S("TypeName");
        var name = S("Name");
        return Catalog().VectorComponents
            .Where(type => string.IsNullOrEmpty(typeName) || type.TypeName.Equals(typeName, StringComparison.OrdinalIgnoreCase))
            .Where(type => string.IsNullOrEmpty(name) || (type.DisplayName ?? "").Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(type => new
            {
                TypeName = type.TypeName,
                Name = type.DisplayName,
                FromPlugin = type.PluginId,
                DefaultParameters = new Dictionary<string, object>(),
                type.DisplayName,
                type.Description,
            }).ToArray();
    }

    private object GetVectorClips()
    {
        var clipId = GNull("ClipId");
        var trackId = INull("TrackId");
        var name = S("Name");
        return Document.Clips.OfType<JsonObject>()
            .Where(IsVectorClip)
            .Where(clip => clipId is null || ProjectDocument.GetGuid(clip, "Id") == clipId)
            .Where(clip => trackId is null || ProjectDocument.GetInt(clip, "LayerIndex") == trackId)
            .Where(clip => string.IsNullOrEmpty(name) || (ProjectDocument.GetString(clip, "Name") ?? "").Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(VectorClipSnapshot).ToArray();
    }

    private static bool IsVectorClip(JsonObject clip)
        => ProjectDocument.GetInt(clip, "ClipType") is (int)ClipType.VectorCanvasClip or (int)ClipType.VectorComponentClip;

    private object VectorClipSnapshot(JsonObject clip) => new
    {
        ClipId = ProjectDocument.GetGuid(clip, "Id"),
        Name = ProjectDocument.GetString(clip, "Name"),
        Type = ProjectDocument.ClipTypeName(clip),
        TrackId = ProjectDocument.GetInt(clip, "LayerIndex"),
        StartFrame = ProjectDocument.GetUInt(clip, "StartFrame"),
        DurationFrames = ProjectDocument.GetUInt(clip, "Duration"),
        SourceStartFrame = ProjectDocument.GetUInt(clip, "RelativeStartFrame"),
        CanvasWidthPixels = ProjectDocument.GetInt(clip, VectorCanvasWidthKey, Document.ProjectWidth()),
        CanvasHeightPixels = ProjectDocument.GetInt(clip, VectorCanvasHeightKey, Document.ProjectHeight()),
        Viewport = ProjectDocument.GetArray(clip, VectorViewportKey)?.Select(node => ProjectDocument.GetInt(new JsonObject { ["v"] = node!.DeepClone() }, "v")).ToArray(),
        SourceLengthFrames = ProjectDocument.GetInt(clip, VectorSourceLengthKey, ProjectDocument.GetInt(clip, "Duration")),
        AntiAliasMode = ProjectDocument.GetString(clip, VectorAntiAliasKey) is { Length: > 0 } mode ? mode : "Default",
        Components = Components(clip),
    };

    private JsonArray Components(JsonObject clip)
    {
        var raw = ProjectDocument.GetString(clip, VectorComponentsKey);
        if (string.IsNullOrWhiteSpace(raw)) return new JsonArray();
        try { return ProjectDocument.ParseArray(raw, "vector components"); }
        catch (InvalidDataException) { return new JsonArray(); }
    }

    private void SetComponents(JsonObject clip, JsonArray components)
        => clip[VectorComponentsKey] = components.ToJsonString();

    private object GetVectorComponents()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (!IsVectorClip(clip)) throw new ArgumentException("Clip is not a vector clip.");
        var componentId = GNull("ComponentId");
        var parent = GNull("ParentComponentId");
        var typeName = S("TypeName");
        var result = new List<object>();
        CollectComponents(Components(clip), ProjectDocument.GetGuid(clip, "Id"), null, 0);
        return result.ToArray();

        void CollectComponents(JsonArray items, Guid clipId, Guid? parentId, int depth)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is not JsonObject component) continue;
                var id = ProjectDocument.GetGuid(component, "Id");
                if ((componentId is null || id == componentId)
                    && (parent is null || parent == parentId)
                    && (string.IsNullOrEmpty(typeName) || string.Equals(ProjectDocument.GetString(component, "TypeName"), typeName, StringComparison.OrdinalIgnoreCase)))
                    result.Add(new
                    {
                        ClipId = clipId,
                        ComponentId = id,
                        ParentComponentId = parentId,
                        Index = ProjectDocument.GetInt(component, "Index", i),
                        TypeName = ProjectDocument.GetString(component, "TypeName"),
                        Name = ProjectDocument.GetString(component, "Name"),
                        Depth = depth,
                        Parameters = ProjectDocument.GetObject(component, "Parameters"),
                    });
                if (ProjectDocument.GetObject(component, "Parameters") is { } parameters
                    && ProjectDocument.GetString(parameters, "Children") is { Length: > 0 } children)
                {
                    try { CollectComponents(ProjectDocument.ParseArray(children, "vector children"), clipId, id, depth + 1); }
                    catch (InvalidDataException) { }
                }
            }
        }
    }

    private object ImportVectorFileExternal()
    {
        var path = GetUnresolvedPath(ReqS("FilePath"));
        var imported = _connection.Render.ImportVectorFileAsync(new ImportVectorFileRequest
        {
            FilePath = path,
            Name = S("Name") ?? "",
        }, _token).AsTask().GetAwaiter().GetResult();
        var components = ProjectDocument.ParseArray(imported.ComponentsJson, "vector components");
        return new
        {
            FilePath = path,
            Name = imported.Name,
            Components = components.OfType<JsonObject>().Select(component => new
            {
                TypeName = ProjectDocument.GetString(component, "TypeName"),
                Name = ProjectDocument.GetString(component, "Name"),
                Id = ProjectDocument.GetString(component, "Id"),
                Parameters = ProjectDocument.GetObject(component, "Parameters"),
            }).ToArray(),
        };
    }
    private object AddVectorClip(bool canvas)
    {
        int track = I("TrackId");
        RequireTrack(track);
        int type = canvas ? (int)ClipType.VectorCanvasClip : (int)ClipType.VectorComponentClip;
        bool vectorFile = !canvas && Has("FilePath");
        string typeName = canvas || vectorFile ? "" : ReqS("TypeName");
        var clip = ProjectDocument.NewClip(S("Name") ?? (canvas ? "Vector Canvas" : typeName), type, track,
            U("StartFrame"), U("DurationFrames", 300), I("WidthPixels", Document.ProjectWidth()),
            I("HeightPixels", Document.ProjectHeight()), Document.FrameRate());
        clip["IsInfiniteLength"] = !canvas ? false : true;
        if (!canvas) clip["SourceDuration"] = U("DurationFrames", 300);
        clip[VectorCanvasWidthKey] = I("CanvasWidthPixels", Document.ProjectWidth());
        clip[VectorCanvasHeightKey] = I("CanvasHeightPixels", Document.ProjectHeight());
        clip[VectorSourceLengthKey] = U("SourceLengthFrames", U("DurationFrames", 300));
        var components = new JsonArray();
        if (canvas)
        {
            if (ProjectDocument.GetArray(_p, "Components") is { } provided)
                foreach (var item in provided.OfType<JsonObject>()) components.Add(NormalizeComponent(item));
        }
        else if (vectorFile)
        {
            var path = GetUnresolvedPath(ReqS("FilePath"));
            var imported = _connection.Render.ImportVectorFileAsync(new ImportVectorFileRequest
            {
                FilePath = path,
                Name = S("Name") ?? "",
            }, _token).AsTask().GetAwaiter().GetResult();
            components = ProjectDocument.ParseArray(imported.ComponentsJson, "vector components");
            if (!Has("Name") && !string.IsNullOrWhiteSpace(imported.Name)) clip["Name"] = imported.Name;
        }
        else
        {
            components.Add(new JsonObject
            {
                ["TypeName"] = typeName,
                ["Name"] = S("Name") ?? typeName,
                ["Id"] = Guid.NewGuid().ToString("D"),
                ["Index"] = 0,
                ["Parameters"] = FieldMap("Parameters") is { Count: > 0 } parameters
                    ? new JsonObject(parameters.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone()))
                    : new JsonObject(),
            });
        }
        SetComponents(clip, components);
        clip["TargetWidth"] = I("WidthPixels", Document.ProjectWidth());
        clip["TargetHeight"] = I("HeightPixels", Document.ProjectHeight());
        clip["TargetX"] = I("XPixels");
        clip["TargetY"] = I("YPixels");
        clip["Rotation"] = D("RotationDegrees");
        clip[VectorViewportKey] = new JsonArray(0, 0, ProjectDocument.GetInt(clip, VectorCanvasWidthKey), ProjectDocument.GetInt(clip, VectorCanvasHeightKey));
        ApplyClipParameters(clip);
        Document.AddClip(clip);
        Commit();
        return VectorClipSnapshot(clip);
    }

    private JsonArray NormalizeComponent(JsonObject item)
    {
        var component = new JsonObject
        {
            ["TypeName"] = ProjectDocument.GetString(item, "TypeName") ?? throw new ArgumentException("Component TypeName is required."),
            ["Name"] = ProjectDocument.GetString(item, "Name") ?? "",
            ["Id"] = Guid.TryParse(ProjectDocument.GetString(item, "Id"), out var id) ? id.ToString("D") : Guid.NewGuid().ToString("D"),
            ["Index"] = ProjectDocument.GetInt(item, "Index"),
            ["Parameters"] = ProjectDocument.GetObject(item, "Parameters")?.DeepClone() ?? new JsonObject(),
        };
        return new JsonArray(component);
    }

    private JsonArray ImportVectorFile(string path)
    {
        var imported = _connection.Render.ImportVectorFileAsync(new ImportVectorFileRequest { FilePath = path }, _token)
            .AsTask().GetAwaiter().GetResult();
        return ProjectDocument.ParseArray(imported.ComponentsJson, "vector components");
    }

    private object AddVectorClipFromAsset(JsonObject asset, int track)
    {
        _p["TypeName"] = "EvaluatedVectorComponent";
        _p["FilePath"] = ProjectDocument.GetString(asset, "Path") ?? "";
        return AddVectorClip(canvas: false);
    }

    private object SetVectorClip()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (!IsVectorClip(clip)) throw new ArgumentException("Clip is not a vector clip.");
        if (Has("Name")) clip["Name"] = ReqS("Name");
        if (Has("TrackId"))
        {
            RequireTrack(I("TrackId"));
            clip["LayerIndex"] = I("TrackId");
            clip["SubLayerIndex"] = I("TrackId");
        }
        if (Has("StartFrame")) clip["StartFrame"] = U("StartFrame");
        if (Has("DurationFrames")) clip["Duration"] = U("DurationFrames");
        if (Has("SourceStartFrame")) clip["RelativeStartFrame"] = U("SourceStartFrame");
        if (Has("AntiAliasMode"))
            clip[VectorAntiAliasKey] = ReqS("AntiAliasMode") == "Default" ? "" : ReqS("AntiAliasMode");
        if (Has("CanvasWidthPixels")) clip[VectorCanvasWidthKey] = I("CanvasWidthPixels");
        if (Has("CanvasHeightPixels")) clip[VectorCanvasHeightKey] = I("CanvasHeightPixels");
        if (Has("Viewport") && ProjectDocument.GetArray(_p, "Viewport") is { Count: 4 } viewport)
            clip[VectorViewportKey] = new JsonArray(viewport.Select(node => (JsonNode)ProjectDocument.GetInt(new JsonObject { ["v"] = node!.DeepClone() }, "v")).ToArray());
        if (Has("SourceLengthFrames")) clip[VectorSourceLengthKey] = U("SourceLengthFrames");
        if (B("UpdateBounds") && ProjectDocument.GetInt(clip, "ClipType") == (int)ClipType.VectorComponentClip)
        {
            clip["TargetWidth"] = I("CanvasWidthPixels", ProjectDocument.GetInt(clip, "TargetWidth"));
            clip["TargetHeight"] = I("CanvasHeightPixels", ProjectDocument.GetInt(clip, "TargetHeight"));
            clip[VectorViewportKey] = new JsonArray(0, 0, ProjectDocument.GetInt(clip, "TargetWidth"), ProjectDocument.GetInt(clip, "TargetHeight"));
        }
        ValidateClipTiming(clip);
        Commit();
        return VectorClipSnapshot(clip);
    }

    private object AddVectorComponent()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (!IsVectorClip(clip)) throw new ArgumentException("Clip is not a vector clip.");
        var components = (JsonArray)Components(clip).DeepClone();
        var component = new JsonObject
        {
            ["TypeName"] = ReqS("TypeName"),
            ["Name"] = S("Name") ?? ReqS("TypeName"),
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["Index"] = I("Index"),
            ["Parameters"] = FieldMap("Parameters") is { Count: > 0 } parameters
                ? new JsonObject(parameters.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone()))
                : new JsonObject(),
        };
        var parentId = GNull("ParentComponentId");
        if (parentId is null || parentId == Guid.Empty)
        {
            components.Add(component);
        }
        else
        {
            var parent = FindComponent(components, parentId.Value) ?? throw new KeyNotFoundException("Parent component not found.");
            var parentParameters = ProjectDocument.GetObject(parent, "Parameters") ?? (JsonObject)(parent["Parameters"] = new JsonObject());
            var children = ProjectDocument.GetString(parentParameters, "Children") is { Length: > 0 } raw
                ? ProjectDocument.ParseArray(raw, "vector children") : new JsonArray();
            children.Add(component);
            parentParameters["Children"] = children.ToJsonString();
        }
        SetComponents(clip, components);
        UpdateComponentBounds(clip, components, B("UpdateBounds", true));
        Commit();
        return new { ClipId = ProjectDocument.GetGuid(clip, "Id"), ComponentId = ProjectDocument.GetGuid(component, "Id") };
    }

    private object SetVectorComponent()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (!IsVectorClip(clip)) throw new ArgumentException("Clip is not a vector clip.");
        var components = (JsonArray)Components(clip).DeepClone();
        var component = FindComponent(components, G("ComponentId")) ?? throw new KeyNotFoundException("Vector component not found.");
        if (Has("Name")) component["Name"] = ReqS("Name");
        if (B("ResetToDefaults")) component["Parameters"] = new JsonObject();
        if (Has("Parameters"))
        {
            var parameters = ProjectDocument.GetObject(component, "Parameters") ?? (JsonObject)(component["Parameters"] = new JsonObject());
            foreach (var (key, value) in FieldMap("Parameters")) parameters[key] = value;
        }
        if (Has("Index")) component["Index"] = I("Index");
        SetComponents(clip, components);
        UpdateComponentBounds(clip, components, B("UpdateBounds", true));
        Commit();
        return new { ClipId = ProjectDocument.GetGuid(clip, "Id"), ComponentId = ProjectDocument.GetGuid(component, "Id") };
    }

    private object? RemoveVectorComponent()
    {
        var clip = Document.RequireClip(G("ClipId"));
        if (!IsVectorClip(clip)) throw new ArgumentException("Clip is not a vector clip.");
        var components = (JsonArray)Components(clip).DeepClone();
        if (!RemoveComponent(components, G("ComponentId"))) throw new KeyNotFoundException("Vector component not found.");
        SetComponents(clip, components);
        UpdateComponentBounds(clip, components, B("UpdateBounds", true));
        Commit();
        return null;
    }

    private static JsonObject? FindComponent(JsonArray items, Guid id)
    {
        foreach (var item in items)
        {
            if (item is not JsonObject component) continue;
            if (ProjectDocument.GetGuid(component, "Id") == id) return component;
            if (ProjectDocument.GetObject(component, "Parameters") is { } parameters
                && ProjectDocument.GetString(parameters, "Children") is { Length: > 0 } children)
            {
                var nested = FindComponent(ProjectDocument.ParseArray(children, "vector children"), id);
                if (nested is not null) return nested;
            }
        }
        return null;
    }

    private static bool RemoveComponent(JsonArray items, Guid id)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject component) continue;
            if (ProjectDocument.GetGuid(component, "Id") == id) { items.RemoveAt(i); return true; }
            if (ProjectDocument.GetObject(component, "Parameters") is { } parameters
                && ProjectDocument.GetString(parameters, "Children") is { Length: > 0 } children)
            {
                var nested = ProjectDocument.ParseArray(children, "vector children");
                if (RemoveComponent(nested, id)) { parameters["Children"] = nested.ToJsonString(); return true; }
            }
        }
        return false;
    }

    private void UpdateComponentBounds(JsonObject clip, JsonArray components, bool update)
    {
        if (!update) return;
        if (ProjectDocument.GetInt(clip, "ClipType") != (int)ClipType.VectorComponentClip) return;
        int canvasWidth = ProjectDocument.GetInt(clip, VectorCanvasWidthKey, Document.ProjectWidth());
        int canvasHeight = ProjectDocument.GetInt(clip, VectorCanvasHeightKey, Document.ProjectHeight());
        clip[VectorViewportKey] = new JsonArray(0, 0, canvasWidth, canvasHeight);
        clip["TargetWidth"] = I("WidthPixels", Math.Max(1, ProjectDocument.GetInt(clip, "TargetWidth", canvasWidth)));
        clip["TargetHeight"] = I("HeightPixels", Math.Max(1, ProjectDocument.GetInt(clip, "TargetHeight", canvasHeight)));
        _ = components;
    }

    #endregion

    #region clip arguments

    private Guid ClipArgumentsProvider(JsonObject clip)
    {
        var providers = ProjectDocument.GetArray(clip, "EffectProviders")?.OfType<JsonObject>();
        var provider = providers?.FirstOrDefault(item =>
            string.Equals(ProjectDocument.GetString(item, "TypeName"), ClipArgumentsType, StringComparison.Ordinal)
            || string.Equals(ProjectDocument.GetString(item, "TypeName"), "TextArguments", StringComparison.Ordinal));
        return provider is null ? Guid.Empty : ProjectDocument.GetGuid(provider, "Id");
    }

    private JsonObject EnsureClipArguments(JsonObject clip)
    {
        var providers = ProjectDocument.GetArray(clip, "EffectProviders") ?? (JsonArray)(clip["EffectProviders"] = new JsonArray());
        var provider = providers.OfType<JsonObject>().FirstOrDefault(item => string.Equals(ProjectDocument.GetString(item, "TypeName"), ClipArgumentsType, StringComparison.Ordinal));
        if (provider is not null) return provider;
        provider = new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["TypeName"] = ClipArgumentsType,
            ["FromPlugin"] = ProjectDocument.InternalPluginId,
            ["Name"] = "Clip Arguments",
            ["Enabled"] = true,
            ["Stage"] = 106,
            ["AnchorsBindingState"] = new JsonObject(),
            ["StaticFields"] = new JsonObject(),
            ["MetaData"] = new JsonObject(),
        };
        providers.Add(provider);
        return provider;
    }

    private object GetClipArguments()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var required = S("RequiredClipType");
        if (required is not null && !string.Equals(ProjectDocument.ClipTypeName(clip), required, StringComparison.Ordinal))
            throw new ArgumentException($"Clip is not a {required}.");
        var providerId = ClipArgumentsProvider(clip);
        var provider = providerId == Guid.Empty ? null : FindProvider(clip, providerId);
        var fieldId = S("FieldId");
        var arguments = ProjectDocument.GetObject(provider, "StaticFields");
        var bindings = ProjectDocument.GetObject(provider, "AnchorsBindingState");
        var result = new List<object>();
        switch (required)
        {
            case "TextClip":
            {
                var styleType = ProjectDocument.GetString(clip, TextStyleTypeKey);
                var style = Catalog().TextStyles.FirstOrDefault(item => item.TypeName == styleType);
                var parameters = ProjectDocument.GetObject(clip, TextStyleParametersKey);
                if (style is not null)
                    foreach (var field in style.Fields)
                    {
                        var id = "TextStyle." + field.Id;
                        if (!string.IsNullOrEmpty(fieldId) && fieldId != id) continue;
                        result.Add(new
                        {
                            FieldId = id,
                            FieldType = field.TypeName,
                            Value = ProjectDocument.ReadNode(parameters?[field.Id]) ?? (object?)field.DefaultValue,
                            field.DefaultValue,
                            field.MinValue,
                            field.MaxValue,
                            field.PresetOptions,
                            field.Remarks,
                            BoundSourceId = ProjectDocument.GetString(bindings, id),
                        });
                    }
                break;
            }
            case "SubtitleClip":
            {
                var data = SubtitleData(clip);
                var style = ProjectDocument.GetObject(data, "Style") ?? new JsonObject();
                foreach (var (id, type) in SubtitleFields)
                {
                    var field = "SubtitleStyle." + id;
                    if (!string.IsNullOrEmpty(fieldId) && fieldId != field) continue;
                    var value = id == "BottomMargin" ? data[id] : style[id];
                    result.Add(new
                    {
                        FieldId = field,
                        FieldType = type,
                        Value = ProjectDocument.ReadNode(value),
                        DefaultValue = (string?)null,
                        MinValue = (string?)null,
                        MaxValue = (string?)null,
                        PresetOptions = id == "Alignment" ? new[] { "Left", "Center", "Right" } : null,
                        Remarks = (string?)null,
                        BoundSourceId = ProjectDocument.GetString(bindings, field),
                    });
                }
                break;
            }
            default:
                if (arguments is not null)
                    foreach (var (key, value) in arguments)
                        if (string.IsNullOrEmpty(fieldId) || key == fieldId)
                            result.Add(new { FieldId = key, Value = ProjectDocument.ReadNode(value), FieldType = value?.GetValueKind().ToString(),
                                DefaultValue = (string?)null, MinValue = (string?)null, MaxValue = (string?)null,
                                PresetOptions = (string[]?)null, Remarks = (string?)null, BoundSourceId = ProjectDocument.GetString(bindings, key) });
                break;
        }
        return new
        {
            ClipId = ProjectDocument.GetGuid(clip, "Id"),
            ProviderId = providerId == Guid.Empty ? (Guid?)null : providerId,
            Fields = result.ToArray(),
        };
    }

    private static readonly (string Id, string Type)[] SubtitleFields =
    [
        ("FontName", "String"), ("FontStyle", "String"), ("FontSize", "Numeric"),
        ("FillR", "UnsignedInteger"), ("FillG", "UnsignedInteger"), ("FillB", "UnsignedInteger"), ("FillA", "Numeric"),
        ("StrokeR", "UnsignedInteger"), ("StrokeG", "UnsignedInteger"), ("StrokeB", "UnsignedInteger"), ("StrokeA", "Numeric"),
        ("StrokeThickness", "Numeric"), ("X", "Numeric"), ("Y", "Numeric"), ("Rotation", "Numeric"),
        ("CharacterSpacing", "Numeric"), ("WordSpacing", "Numeric"), ("LineSpacing", "Numeric"),
        ("Alignment", "Numeric"), ("BottomMargin", "Numeric"), ("WrappingWidth", "Numeric"),
    ];

    private object SetClipArguments()
    {
        var clipId = G("ClipId");
        var clip = Document.RequireEditableClip(clipId);
        var required = S("RequiredClipType");
        if (required is not null && !string.Equals(ProjectDocument.ClipTypeName(clip), required, StringComparison.Ordinal))
            throw new ArgumentException($"Clip is not a {required}.");
        var values = FieldMap();
        if (required == "TextClip")
        {
            var parameters = ProjectDocument.GetObject(clip, TextStyleParametersKey) ?? (JsonObject)(clip[TextStyleParametersKey] = new JsonObject());
            if (B("ResetToDefaults"))
            {
                var styleType = ProjectDocument.GetString(clip, TextStyleTypeKey);
                var style = Catalog().TextStyles.FirstOrDefault(item => item.TypeName == styleType);
                parameters.Clear();
                if (style is not null) foreach (var field in style.Fields) parameters[field.Id] = field.DefaultValue;
            }
            foreach (var (key, value) in values)
                if (key.StartsWith("TextStyle.", StringComparison.Ordinal))
                    parameters[key["TextStyle.".Length..]] = ProjectDocument.AsString(value) ?? value?.ToJsonString() ?? "";
            clip[TextStyleTextKey] = ProjectDocument.GetString(parameters, "Text") ?? "";
            clip.Remove("TextStyleProvider_State");
            clip[TextEntriesKey] = new JsonArray(BuildTextEntry(parameters));
            ClearClipArgumentBindings(clip);
            Commit();
            return GetClipArguments();
        }
        if (required == "SubtitleClip")
        {
            var data = (JsonObject)SubtitleData(clip).DeepClone();
            if (B("ResetToDefaults"))
            {
                data["Style"] = NewSubtitleStyle(Document.ProjectHeight());
                data["BottomMargin"] = Math.Max(12, Document.ProjectHeight() * 60f / 1080);
            }
            var style = ProjectDocument.GetObject(data, "Style") ?? (JsonObject)(data["Style"] = NewSubtitleStyle(Document.ProjectHeight()));
            foreach (var (key, value) in values)
            {
                if (!key.StartsWith("SubtitleStyle.", StringComparison.Ordinal)) continue;
                var id = key["SubtitleStyle.".Length..];
                if (Array.FindIndex(SubtitleFields, item => item.Id == id) < 0) throw new ArgumentException($"Unknown subtitle field '{id}'.");
                if (value is null) { style.Remove(id); continue; }
                if (id == "Alignment") style[id] = ParseAlignment(value);
                else if (id == "BottomMargin") data[id] = ProjectDocument.GetDouble(new JsonObject { ["v"] = value.DeepClone() }, "v");
                else style[id] = value.DeepClone();
            }
            ValidateSubtitles(data);
            clip[SubtitleDataKey] = data;
            ClearClipArgumentBindings(clip);
            Commit();
            return GetClipArguments();
        }
        var provider = EnsureClipArguments(clip);
        var fields = ProjectDocument.GetObject(provider, "StaticFields") ?? (JsonObject)(provider["StaticFields"] = new JsonObject());
        if (B("ResetToDefaults"))
        {
            fields.Clear();
            if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is { } bindings)
                foreach (var key in bindings.Select(pair => pair.Key).ToArray()) bindings.Remove(key);
        }
        foreach (var (key, value) in values)
        {
            fields[key] = value;
            RemoveBinding(provider, key);
        }
        Commit();
        return GetClipArguments();
    }

    private static int ParseAlignment(JsonNode value)
    {
        var text = ProjectDocument.AsString(value);
        return text switch
        {
            not null when text.Equals("Left", StringComparison.OrdinalIgnoreCase) => 0,
            not null when text.Equals("Center", StringComparison.OrdinalIgnoreCase) => 1,
            not null when text.Equals("Right", StringComparison.OrdinalIgnoreCase) => 2,
            _ => ProjectDocument.GetInt(new JsonObject { ["v"] = value.DeepClone() }, "v"),
        };
    }

    private void ClearClipArgumentBindings(JsonObject clip)
    {
        if (ClipArgumentsProvider(clip) is var id && id == Guid.Empty) return;
        if (FindProvider(clip, id) is not { } provider) return;
        if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is { } bindings)
            foreach (var key in bindings.Select(pair => pair.Key).ToArray()) bindings.Remove(key);
    }

    #endregion
}
