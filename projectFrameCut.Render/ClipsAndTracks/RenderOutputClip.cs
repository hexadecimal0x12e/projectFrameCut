using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Render.ClipsAndTracks;

/// <summary>
/// A marker clip that captures the composition below it into an independent video output.
/// It only participates in the Composition stage and has a single implicit input: the picture
/// produced by the clips below it.
/// </summary>
public sealed class RenderOutputClip : MarkingClip, IClip
{
    public const string MarkerTypeName = "RenderOutputClip";

    // MarkingClip does not declare these members itself, so re-implement the interface members
    // explicitly to make the derived marker type observable through IClip.
    string IClip.TypeName => MarkerTypeName;
    IReadOnlyList<EffectStage> IClip.SupportedStages => SupportedStages;

    public new IReadOnlyList<EffectStage> SupportedStages { get; } = [EffectStage.Composition];

    public RenderOutputSettings Settings => RenderOutputSettings.FromExtraData(ExtraData);

    public bool IsActiveAtFrame(uint frame) => ((IClip)this).ContainsFrame(frame);

    public static bool IsRenderOutputMarker(string? typeName) =>
        string.Equals(typeName, MarkerTypeName, StringComparison.Ordinal);

    public static bool IsRenderOutput(ClipDraftDTO? clip) =>
        clip is { ClipType: ClipMode.MarkingClip } && IsRenderOutputMarker(clip.TypeName);

    public static bool IsRenderOutput(IClip? clip) =>
        clip is { ClipType: ClipMode.MarkingClip } && IsRenderOutputMarker(clip.TypeName);

    public static Guid GetOutputId(IClip clip) => GetOutputId(clip.ExtraData, clip.Id);

    public static Guid GetOutputId(ClipDraftDTO clip) => GetOutputId(clip.MetaData, clip.Id);

    public static Guid GetOutputId(IReadOnlyDictionary<string, object>? extraData, Guid fallback)
    {
        if (extraData is not null
            && extraData.TryGetValue(RenderOutputSettings.OutputIdKey, out var raw)
            && TryReadGuid(raw, out var id))
            return id;
        return fallback;
    }

    internal static bool TryReadGuid(object? value, out Guid id)
    {
        switch (value)
        {
            case Guid guid:
                id = guid;
                return id != Guid.Empty;
            case string text when Guid.TryParse(text, out id):
                return id != Guid.Empty;
            case JsonElement { ValueKind: JsonValueKind.String } element
                when Guid.TryParse(element.GetString(), out id):
                return id != Guid.Empty;
            case JsonElement { ValueKind: JsonValueKind.Object }:
                break;
            default:
                if (value is not null && Guid.TryParse(value.ToString(), out id)) return id != Guid.Empty;
                break;
        }
        id = Guid.Empty;
        return false;
    }

    public override void ReInit(IPicture.PicturePixelMode targetPPB)
    {
        ClipInitializationFailure.Clear(this);
        EffectHelper.ResolveClipEffects(this);
    }

    public override void Dispose()
    {
        base.Dispose();
    }
}

/// <summary>
/// Persisted configuration shared by all marker clips of one render output.
/// </summary>
public sealed record RenderOutputSettings
{
    public const string OutputIdKey = "RenderOutputId";
    public const string NameKey = "RenderOutputName";
    public const string PathKey = "RenderOutputPath";
    public const string FollowMainKey = "RenderOutputFollowMain";
    public const string WidthKey = "RenderOutputWidth";
    public const string HeightKey = "RenderOutputHeight";
    public const string EnabledKey = "RenderOutputEnabled";
    public const string IncludeAudioKey = "RenderOutputIncludeAudio";

    public Guid OutputId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string OutputPath { get; init; } = string.Empty;
    public bool FollowMainOutput { get; init; } = true;
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Enabled { get; init; } = true;
    public bool IncludeAudio { get; init; } = true;

    public static RenderOutputSettings FromExtraData(IReadOnlyDictionary<string, object>? data)
    {
        data ??= EmptyData;
        return new()
        {
            OutputId = ReadGuid(data, OutputIdKey),
            Name = ReadString(data, NameKey),
            OutputPath = ReadString(data, PathKey),
            FollowMainOutput = ReadBool(data, FollowMainKey, true),
            Width = ReadInt(data, WidthKey, 0),
            Height = ReadInt(data, HeightKey, 0),
            Enabled = ReadBool(data, EnabledKey, true),
            IncludeAudio = ReadBool(data, IncludeAudioKey, true),
        };
    }

    private static readonly IReadOnlyDictionary<string, object> EmptyData = new Dictionary<string, object>();

    public RenderOutputSettings WithOutputId(Guid id) => this with { OutputId = id };

    public void WriteTo(Dictionary<string, object> data)
    {
        data[OutputIdKey] = OutputId.ToString();
        data[NameKey] = Name;
        data[PathKey] = OutputPath;
        data[FollowMainKey] = FollowMainOutput;
        data[WidthKey] = Math.Max(0, Width);
        data[HeightKey] = Math.Max(0, Height);
        data[EnabledKey] = Enabled;
        data[IncludeAudioKey] = IncludeAudio;
    }

    public string ResolveOutputPath(string baseDirectory, string fallbackName)
    {
        var name = string.IsNullOrWhiteSpace(fallbackName) ? (string.IsNullOrWhiteSpace(Name) ? "output" : Name) : fallbackName;
        var id = OutputId == Guid.Empty ? Guid.NewGuid() : OutputId;
        var configured = string.IsNullOrWhiteSpace(OutputPath) ? string.Empty : Environment.ExpandEnvironmentVariables(OutputPath.Trim());
        if (string.IsNullOrWhiteSpace(configured))
        {
            var safe = SafeFileName(name);
            configured = Path.Combine("cache", "render", "multiOutput", $"{safe}_{id.ToString("N")[..8]}.mp4");
        }
        if (!Path.HasExtension(configured)) configured += ".mp4";
        if (Path.IsPathRooted(configured)) return Path.GetFullPath(configured);
        return Path.GetFullPath(Path.Combine(baseDirectory, configured));
    }

    public (int Width, int Height) ResolveSize(int mainWidth, int mainHeight)
    {
        if (FollowMainOutput) return NormalizeSize(mainWidth, mainHeight);
        int width = Width > 0 ? Width : mainWidth;
        int height = Height > 0 ? Height : mainHeight;
        return NormalizeSize(width, height);
    }

    public static (int Width, int Height) NormalizeSize(int width, int height)
    {
        width = Math.Clamp(width, 2, 16384);
        height = Math.Clamp(height, 2, 16384);
        if ((width & 1) != 0) width++;
        if ((height & 1) != 0) height++;
        return (Math.Min(width, 16384), Math.Min(height, 16384));
    }

    public static string SafeFileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "output";
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "output" : safe;
    }

    public static bool ReadBool(IReadOnlyDictionary<string, object> data, string key, bool fallback)
    {
        if (!data.TryGetValue(key, out var raw) || raw is null) return fallback;
        return raw switch
        {
            bool value => value,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            JsonElement { ValueKind: JsonValueKind.String } element when bool.TryParse(element.GetString(), out var parsed) => parsed,
            _ when bool.TryParse(raw.ToString(), out var parsed) => parsed,
            _ => fallback,
        };
    }

    public static int ReadInt(IReadOnlyDictionary<string, object> data, string key, int fallback)
    {
        if (!data.TryGetValue(key, out var raw) || raw is null) return fallback;
        return raw switch
        {
            int value => value,
            long value when value is >= int.MinValue and <= int.MaxValue => (int)value,
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var value) => value,
            JsonElement { ValueKind: JsonValueKind.String } element when int.TryParse(element.GetString(), out var value) => value,
            _ when int.TryParse(raw.ToString(), out var value) => value,
            _ => fallback,
        };
    }

    public static string ReadString(IReadOnlyDictionary<string, object> data, string key)
    {
        if (!data.TryGetValue(key, out var raw) || raw is null) return string.Empty;
        return raw switch
        {
            string value => value,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
            _ => raw.ToString() ?? string.Empty,
        };
    }

    public static Guid ReadGuid(IReadOnlyDictionary<string, object> data, string key)
    {
        if (data.TryGetValue(key, out var raw) && RenderOutputClip.TryReadGuid(raw, out var id)) return id;
        return Guid.Empty;
    }
}
