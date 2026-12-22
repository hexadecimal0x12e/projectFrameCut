using System.Text;
using System.Text.Json;

namespace projectFrameCut.Render.Diagnostics;

/// <summary>Reads and writes render diagnostic sessions under a RenderDiag root directory.</summary>
public static class RenderDiagnosticStore
{
    public const string ManifestFileName = "manifest.json";
    public const string FramesFileName = "frames.jsonl";
    public const string LifecycleFileName = "picture-lifecycle.csv";
    public const string LogFileName = "render.log";
    public const string DefaultFolderName = "RenderDiag";

    public static string GetDefaultRoot(string userDataPath) => Path.Combine(userDataPath, DefaultFolderName);

    public static string GetSessionDirectory(string root, string sessionId) => Path.Combine(root, sessionId);

    public static async Task<string> WriteSessionAsync(string root, RenderDiagnosticManifest manifest,
        IReadOnlyList<RenderDiagnosticFrame> frames, string? lifecycleCsvPath, string? logPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(frames);

        var directory = GetSessionDirectory(root, manifest.SessionId);
        Directory.CreateDirectory(directory);
        var artifacts = new List<RenderDiagnosticArtifact>();

        var framesPath = Path.Combine(directory, FramesFileName);
        await using (var stream = new FileStream(framesPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
        {
            foreach (var frame in frames.OrderBy(f => f.FrameIndex))
            {
                ct.ThrowIfCancellationRequested();
                await writer.WriteLineAsync(JsonSerializer.Serialize(frame, RenderDiagnosticJson.Compact)).ConfigureAwait(false);
            }
        }
        artifacts.Add(new(FramesFileName, "frames", new FileInfo(framesPath).Length));

        AddExternalArtifact(lifecycleCsvPath, LifecycleFileName, "pictureLifecycle");
        AddExternalArtifact(logPath, LogFileName, "log");

        manifest.Artifacts = artifacts;
        manifest.FrameCount = frames.Count;
        manifest.SucceededFrameCount = frames.Count(f => f.Succeeded);

        var manifestPath = Path.Combine(directory, ManifestFileName);
        var tempPath = manifestPath + ".tmp";
        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            await JsonSerializer.SerializeAsync(stream, manifest, RenderDiagnosticJson.Manifest, ct).ConfigureAwait(false);
        File.Move(tempPath, manifestPath, overwrite: true);
        return directory;

        void AddExternalArtifact(string? source, string fileName, string kind)
        {
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source)) return;
            var target = Path.Combine(directory, fileName);
            try
            {
                if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    File.Move(source, target, overwrite: true);
                artifacts.Add(new(fileName, kind, new FileInfo(target).Length));
            }
            catch (Exception ex)
            {
                Log(ex, $"Store render diagnostic artifact {fileName}", nameof(RenderDiagnosticStore));
            }
        }
    }

    public static async Task<IReadOnlyList<RenderDiagnosticSessionInfo>> ListSessionsAsync(string root, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return [];
        var result = new List<RenderDiagnosticSessionInfo>();
        IEnumerable<string> directories;
        try { directories = Directory.EnumerateDirectories(root).ToArray(); }
        catch (Exception ex)
        {
            Log(ex, "Enumerate render diagnostic sessions", nameof(RenderDiagnosticStore));
            return [];
        }

        foreach (var directory in directories)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(Path.Combine(directory, ManifestFileName))) continue;
            try
            {
                var manifest = await ReadManifestAsync(directory, ct).ConfigureAwait(false);
                if (manifest is null) continue;
                result.Add(new RenderDiagnosticSessionInfo
                {
                    SessionId = manifest.SessionId,
                    Directory = directory,
                    StartedAtUtc = manifest.StartedAtUtc,
                    Status = manifest.Status,
                    Error = manifest.Error,
                    TotalMs = manifest.Summary.TotalMs,
                    ProjectName = manifest.ProjectName,
                    FrameCount = manifest.FrameCount,
                    TotalFrames = manifest.Summary.TotalFrames,
                    Width = manifest.RenderOptions.TargetWidth,
                    Height = manifest.RenderOptions.TargetHeight,
                    AverageFps = manifest.Summary.AverageFps,
                    AverageFrameMs = manifest.Summary.AverageFrameMs,
                    ChunkIndex = manifest.ChunkIndex,
                    ChunkCount = manifest.ChunkCount,
                    SizeBytes = GetDirectorySize(directory),
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log($"Skipping render diagnostic session '{directory}': {ex.Message}", "warn");
            }
        }
        return result.OrderByDescending(s => s.StartedAtUtc).ToList();
    }

    public static async Task<RenderDiagnosticManifest?> ReadManifestAsync(string sessionDirectory, CancellationToken ct = default)
    {
        var path = Path.Combine(sessionDirectory, ManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, useAsync: true);
            var manifest = await JsonSerializer.DeserializeAsync<RenderDiagnosticManifest>(stream, RenderDiagnosticJson.Manifest, ct).ConfigureAwait(false);
            if (manifest is null) return null;
            if (manifest.SchemaVersion != RenderDiagnosticManifest.CurrentSchemaVersion)
            {
                Log($"Unsupported render diagnostic schema version {manifest.SchemaVersion} in '{sessionDirectory}'.", "warn");
                return null;
            }
            if (string.IsNullOrWhiteSpace(manifest.SessionId)) manifest.SessionId = Path.GetFileName(sessionDirectory);
            manifest.Summary ??= new();
            manifest.RenderOptions ??= new();
            manifest.Environment ??= new();
            manifest.Samples ??= [];
            manifest.Milestones ??= [];
            manifest.Artifacts ??= [];
            return manifest;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log($"Failed to read render diagnostic manifest '{path}': {ex.Message}", "warn");
            return null;
        }
    }

    public static async Task<IReadOnlyList<RenderDiagnosticFrame>> ReadFramesAsync(string sessionDirectory, CancellationToken ct = default)
    {
        var path = Path.Combine(sessionDirectory, FramesFileName);
        if (!File.Exists(path)) return [];
        var frames = new List<RenderDiagnosticFrame>();
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, useAsync: true), Encoding.UTF8);
        int lineNumber = 0, skipped = 0;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var frame = JsonSerializer.Deserialize<RenderDiagnosticFrame>(line, RenderDiagnosticJson.Compact);
                if (frame is null) continue;
                frame.Clips ??= [];
                frame.Stages ??= [];
                frame.Steps ??= [];
                frames.Add(frame);
            }
            catch (JsonException ex)
            {
                if (skipped++ < 5) Log($"Skipping malformed render diagnostic frame at {path}:{lineNumber}: {ex.Message}", "warn");
            }
        }
        if (skipped > 5) Log($"Skipped {skipped} malformed render diagnostic frames in {path}.", "warn");
        return frames;
    }

    private static long GetDirectorySize(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }
}
