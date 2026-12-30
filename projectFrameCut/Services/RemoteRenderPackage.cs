#if !HEADLESS
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

/// <summary>
/// Builds a self-contained project package for remote rendering. The project tree is copied and
/// assets that live outside the project (reference-mode imports) are added to the package with
/// their paths rewritten to project-relative ones, so the package renders on a server that
/// cannot see the local disks.
/// </summary>
internal static class RemoteRenderPackage
{
    private const string LinkedDirectory = "remote-links";
    private const string CacheMarkerFileName = ".projectFrameCut-cache";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "thumbs", "proxy", ".proxy", "incrementalRendering", "cache", "saveSlots", "history", ".projectFrameCut-uploads",
    };

    internal static async Task<string> BuildAsync(string projectRoot, IReadOnlyDictionary<string, AssetItem> resolvedAssets,
        Action<long, long>? progress, CancellationToken ct)
    {
        if (resolvedAssets.Values.Any(asset => !string.IsNullOrWhiteSpace(asset.FilePayloadId)))
            throw new NotSupportedException(Localized.RenderPage_RemoteRender_PayloadUnsupported);
        var root = Path.GetFullPath(projectRoot);
        var work = Path.Combine(MauiProgram.CachePath, "RemoteRender", Guid.NewGuid().ToString("N"));
        var package = Path.Combine(work, "package");
        var zip = Path.Combine(work, "package.zip");
        Directory.CreateDirectory(package);
        try
        {
            var files = EnumerateProjectFiles(root);
            long total = 0;
            foreach (var file in files) total += new FileInfo(file).Length;
            long copied = 0;
            await Task.Run(() =>
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var destination = Path.Combine(package, Path.GetRelativePath(root, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(file, destination, true);
                    copied += new FileInfo(file).Length;
                    progress?.Invoke(copied, total);
                }
            }, ct).ConfigureAwait(false);

            var metadata = Path.Combine(package, "project.pjfc");
            if (!File.Exists(metadata)) metadata = Path.Combine(package, "project.json");
            if (!File.Exists(metadata)) throw new InvalidDataException($"The project metadata file was not found in '{root}'.");
            MarkNormallyExited(metadata);

            var state = new RewriteState(root, package, resolvedAssets);
            RewriteFile(Path.Combine(package, "timeline.json"), state, ct);
            RewriteFile(Path.Combine(package, "assets.json"), state, ct);
            if (state.Missing.Count > 0) throw new RemoteRenderPackageException(state.Missing);

            ct.ThrowIfCancellationRequested();
            await Task.Run(() => ZipFile.CreateFromDirectory(package, zip, CompressionLevel.Fastest, includeBaseDirectory: false), ct)
                .ConfigureAwait(false);
            Logger.Log($"Remote render package '{zip}' created ({new FileInfo(zip).Length:N0} bytes, {files.Count} files, " +
                $"{state.Linked.Count} linked asset(s)).");
            return zip;
        }
        catch
        {
            DeleteDirectory(work);
            throw;
        }
        finally
        {
            DeleteDirectory(package);
        }
    }

    /// <summary>Deletes the temporary directory that holds a built package.</summary>
    internal static void Delete(string packagePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(packagePath);
            if (directory is not null && Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Clean remote render package"); }
    }

    /// <summary>
    /// Replaces project media references with packaged relative paths. Unresolvable absolute
    /// source paths (media the source server could not provide) are cleared so packaging only
    /// fails for assets that are actually required and missing.
    /// </summary>
    internal static string RewriteJsonPaths(string json, IReadOnlyDictionary<string, string> replacements, bool clearUnresolvedSources)
    {
        var node = JsonSerializer.Deserialize<JsonNode>(json, JsonOptions);
        if (node is null) return json;
        Visit(node);
        return node.ToJsonString(JsonOptions);

        void Visit(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (var property in obj.ToArray())
                    {
                        if (property.Value is JsonValue value && value.TryGetValue<string>(out var text))
                        {
                            if (replacements.TryGetValue(text, out var replacement)) obj[property.Key] = replacement;
                            else if (clearUnresolvedSources && property.Key is "FilePath" or "FontPath"
                                && Path.IsPathFullyQualified(text) && !File.Exists(text)) obj[property.Key] = "";
                        }
                        else Visit(property.Value);
                    }
                    break;
                case JsonArray array:
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonValue item && item.TryGetValue<string>(out var text))
                        {
                            if (replacements.TryGetValue(text, out var replacement)) array[i] = replacement;
                        }
                        else Visit(array[i]);
                    }
                    break;
            }
        }
    }

    private sealed class RewriteState(string root, string package, IReadOnlyDictionary<string, AssetItem> resolvedAssets)
    {
        internal List<string> Missing { get; } = [];
        internal Dictionary<string, string> Linked { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal string Root { get; } = root;
        internal string Package { get; } = package;
        internal IReadOnlyDictionary<string, AssetItem> ResolvedAssets { get; } = resolvedAssets;

        internal string Link(string fullPath)
        {
            if (Linked.TryGetValue(fullPath, out var existing)) return existing;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)))[..16].ToLowerInvariant();
            var extension = Path.GetExtension(fullPath);
            if (extension.Length > 16 || extension.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.')) extension = string.Empty;
            var relative = $"{LinkedDirectory}/{hash}{extension}";
            var destination = Path.Combine(Package, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(fullPath, destination, true);
            Linked[fullPath] = relative;
            return relative;
        }
    }

    private static void RewriteFile(string path, RewriteState state, CancellationToken ct)
    {
        if (!File.Exists(path)) return;
        var node = JsonSerializer.Deserialize<JsonNode>(File.ReadAllText(path), JsonOptions);
        if (node is null) return;
        Visit(node, null, null);
        File.WriteAllText(path, node.ToJsonString(JsonOptions));
        return;

        void Visit(JsonNode? node, string? key, JsonObject? owner)
        {
            ct.ThrowIfCancellationRequested();
            switch (node)
            {
                case JsonObject obj:
                    foreach (var property in obj.ToArray())
                    {
                        if (property.Value is JsonValue value && value.TryGetValue<string>(out var text))
                        {
                            if (Map(text, property.Key, obj) is { } replacement) obj[property.Key] = replacement;
                        }
                        else Visit(property.Value, property.Key, obj);
                    }
                    break;
                case JsonArray array:
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonValue item && item.TryGetValue<string>(out var text))
                        {
                            if (Map(text, key, owner) is { } replacement) array[i] = replacement;
                        }
                        else Visit(array[i], key, owner);
                    }
                    break;
            }
        }

        string? Map(string text, string? key, JsonObject? owner)
        {
            if (key == "AssetId" || string.IsNullOrWhiteSpace(text) || text.Length < 2 || text[0] is '$' or '#') return null;
            if (owner is not null && key is ("Path" or "ThumbnailPath")
                && owner["AssetId"] is JsonValue idValue && idValue.TryGetValue<string>(out var assetId)
                && state.ResolvedAssets.TryGetValue(assetId, out var resolved)
                && resolved.Path is { Length: > 0 } resolvedPath && Path.IsPathFullyQualified(resolvedPath) && File.Exists(resolvedPath))
                text = resolvedPath;
            if (!Path.IsPathFullyQualified(text))
                return text.Contains('\\') ? text.Replace('\\', '/') : null;
            if (ProjectCachePaths.IsUnder(text, state.Root))
                return Path.GetRelativePath(state.Root, text).Replace('\\', '/');
            if (!File.Exists(text))
            {
                if (key is "Path" or "FilePath" or "FontPath") state.Missing.Add(text);
                return null;
            }
            return state.Link(text);
        }
    }

    private static void MarkNormallyExited(string path)
    {
        if (JsonSerializer.Deserialize<JsonNode>(File.ReadAllText(path), JsonOptions) is not JsonObject project) return;
        if (project.ContainsKey("NormallyExited")) project["NormallyExited"] = true;
        else if (project.ContainsKey("normallyExited")) project["normallyExited"] = true;
        else project["NormallyExited"] = true;
        File.WriteAllText(path, project.ToJsonString(JsonOptions));
    }

    private static List<string> EnumerateProjectFiles(string root)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory, "*", options))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(CacheMarkerFileName, StringComparison.OrdinalIgnoreCase)
                    || name.Equals("project.lock", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                files.Add(file);
            }
            foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
                if (!SkippedDirectories.Contains(Path.GetFileName(child))) pending.Push(child);
        }
        return files;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, $"Clean '{directory}'"); }
    }
}

/// <summary>Raised when project assets referenced from outside the project cannot be packaged.</summary>
internal sealed class RemoteRenderPackageException(IReadOnlyList<string> missing)
    : Exception($"{missing.Count} project asset file(s) could not be packaged.")
{
    internal IReadOnlyList<string> MissingFiles { get; } = missing;
}
#endif
