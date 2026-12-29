using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.Project;

/// <summary>
/// Migrates legacy empty clips backed by EmptyVideoSource/EmptyAudioSource file paths
/// to clips backed by the empty virtual sources.
/// </summary>
public static class EmptySourceMigration
{
    public const string PluginId = "projectFrameCut.Render.Plugins.InternalPluginBase";
    public const string LegacyVideoPathPrefix = "#EmptyVideoSource,";
    public const string LegacyAudioPath = "#EmptyAudioSource";
    public const string VirtualVideoSourceType = "EmptyVirtualVideoSource";
    public const string VirtualAudioSourceType = "EmptyVirtualAudioSource";

    public static bool IsEmptyVideoSource(IClip? clip) =>
        clip is not null && IsEmptyVideoSource(clip.FilePath, clip.ExtraData);

    public static bool IsEmptyAudioSource(IClip? clip) =>
        clip is not null && IsEmptyAudioSource(clip.FilePath, clip.ExtraData);

    public static bool IsEmptySource(IClip? clip) =>
        clip is not null && (IsEmptyVideoSource(clip.FilePath, clip.ExtraData) || IsEmptyAudioSource(clip.FilePath, clip.ExtraData));

    public static bool IsEmptyVideoSource(string? filePath, IReadOnlyDictionary<string, object>? extraData) =>
        filePath?.StartsWith(LegacyVideoPathPrefix, StringComparison.Ordinal) == true
        || extraData?.GetValueOrDefault("VirtualSourceType")?.ToString() == VirtualVideoSourceType;

    public static bool IsEmptyAudioSource(string? filePath, IReadOnlyDictionary<string, object>? extraData) =>
        filePath == LegacyAudioPath
        || extraData?.GetValueOrDefault("VirtualSourceType")?.ToString() == VirtualAudioSourceType;

    public static bool IsEmptySource(string? filePath, IReadOnlyDictionary<string, object>? extraData) =>
        IsEmptyVideoSource(filePath, extraData) || IsEmptyAudioSource(filePath, extraData);

    public static int MigrateDraft(DraftStructureJSON draft, ProjectJSONStructure? project = null)
    {
        int count = 0;
        foreach (var clip in draft.Clips ?? [])
            if (MigrateClip(clip, project)) count++;
        foreach (var track in draft.SoundTracks ?? [])
            if (MigrateTrack(track)) count++;
        return count;
    }

    public static bool MigrateClip(ClipDraftDTO clip, ProjectJSONStructure? project = null)
    {
        if (clip.ClipType == ClipMode.VideoClip
            && clip.FilePath?.StartsWith(LegacyVideoPathPrefix, StringComparison.Ordinal) == true)
        {
            var (width, height) = ParseLegacyVideoPath(clip.FilePath);
            if (width <= 0) width = clip.TargetWidth > 0 ? clip.TargetWidth : Math.Max(1, project?.RelativeWidth ?? 1);
            if (height <= 0) height = clip.TargetHeight > 0 ? clip.TargetHeight : Math.Max(1, project?.RelativeHeight ?? 1);
            clip.TypeName = "VirtualSourceVideoClip";
            clip.FromPlugin = PluginId;
            clip.FilePath = null;
            clip.TargetWidth = clip.TargetWidth > 0 ? clip.TargetWidth : width;
            clip.TargetHeight = clip.TargetHeight > 0 ? clip.TargetHeight : height;
            var data = clip.MetaData ??= new();
            data["VirtualSourceType"] = VirtualVideoSourceType;
            data["VirtualSourcePlugin"] = PluginId;
            data["VirtualWidth"] = width;
            data["VirtualHeight"] = height;
            data["VirtualFps"] = ResolveFps(clip, project);
            return true;
        }

        if (clip.ClipType == ClipMode.AudioClip && clip.FilePath == LegacyAudioPath)
        {
            clip.TypeName = "VirtualSourceAudioClip";
            clip.FromPlugin = PluginId;
            clip.FilePath = null;
            WriteAudioMetadata(clip.MetaData ??= new());
            return true;
        }

        return false;
    }

    public static bool MigrateTrack(SoundtrackDTO track)
    {
        if (track.FilePath != LegacyAudioPath) return false;
        track.TypeName = "VirtualSourceAudioClip";
        track.FromPlugin = PluginId;
        track.FilePath = null;
        WriteAudioMetadata(track.MetaData ??= new());
        return true;
    }

    private static void WriteAudioMetadata(Dictionary<string, object> data)
    {
        data["VirtualSourceType"] = VirtualAudioSourceType;
        data["VirtualSourcePlugin"] = PluginId;
        data["VirtualSamplePerSecond"] = 48000;
        data["VirtualChannelCount"] = 2;
    }

    private static float ResolveFps(ClipDraftDTO clip, ProjectJSONStructure? project)
    {
        if (project is { TargetFrameRate: > 0 }) return project.TargetFrameRate;
        return clip.FrameTime > 0 ? 1f / clip.FrameTime : 30f;
    }

    private static (int Width, int Height) ParseLegacyVideoPath(string path)
    {
        var parts = path[LegacyVideoPathPrefix.Length..].Split('x', 2);
        if (parts.Length == 2 && int.TryParse(parts[0], out int width) && int.TryParse(parts[1], out int height))
            return (width, height);
        return (0, 0);
    }
}
