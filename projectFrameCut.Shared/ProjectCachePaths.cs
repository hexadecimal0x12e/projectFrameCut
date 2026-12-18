using System.Collections.Concurrent;
using System.Text.Json;

namespace projectFrameCut.Shared;

public static class ProjectCachePaths
{
    public const string SettingKey = "General_ProjectCacheRoot";
    public const string EnvironmentKey = "PJFC_PROJECT_CACHE_ROOT";
    public const string MarkerFileName = ".projectFrameCut-cache";
    public static readonly string[] DirectoryNames = ["thumbs", "proxy", "incrementalRendering", "cache"];
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly ConcurrentDictionary<string, CacheLocation> Locations = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static bool configured;
    private static string userDataRoot = Normalize(GetDefaultUserDataPath());
    public static string RedirectRoot { get; private set; } = string.Empty;

    private sealed record CacheLocation(string Root, Exception? Error = null, bool Pinned = false);

    public static void Configure(string? root, string? userDataPath = null, bool overrideRoot = false)
    {
        lock (Gate)
        {
            if (configured)
            {
                if (Locations.IsEmpty)
                {
                    if (overrideRoot) RedirectRoot = root?.Trim() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(userDataPath)) userDataRoot = Normalize(userDataPath);
                }
                return;
            }
            RedirectRoot = root?.Trim() ?? string.Empty;
            userDataRoot = Normalize(string.IsNullOrWhiteSpace(userDataPath) ? GetDefaultUserDataPath() : userDataPath);
            configured = true;
        }
    }

    public static string GetConfiguredRoot(string projectRoot, string? projectName = null)
    {
        projectRoot = Normalize(projectRoot);
        if (string.IsNullOrWhiteSpace(RedirectRoot)) return GetDefaultCacheRoot(projectRoot, projectName);
        string name = string.IsNullOrWhiteSpace(projectName) ? ReadProjectName(projectRoot) : projectName;
        name = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") name = Path.GetFileName(projectRoot);
        return Normalize(Path.Combine(RedirectRoot, name));
    }

    public static string Initialize(string projectRoot, string? projectName = null)
    {
        projectRoot = Normalize(projectRoot);
        lock (Gate)
        {
            if (Locations.TryGetValue(projectRoot, out var current)) return current.Root;
            string name = string.IsNullOrWhiteSpace(projectName) ? ReadProjectName(projectRoot) : projectName;
            string root;
            Exception? error = null;
            try
            {
                root = GetConfiguredRoot(projectRoot, name);
                if (!string.Equals(root, projectRoot, Comparison)) PrepareRoot(root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (string.IsNullOrWhiteSpace(RedirectRoot)) throw;
                root = GetDefaultCacheRoot(projectRoot, name);
                PrepareRoot(root);
                error = ex;
                Logger.Log($"Project cache redirection failed for '{projectRoot}'; using '{root}': {ex.Message}", "warn");
            }
            Locations[projectRoot] = new(root, error);
            if (!string.Equals(root, projectRoot, Comparison)) Logger.Log($"Project cache for '{projectRoot}': '{root}'.");
            return root;
        }
    }

    public static string GetRoot(string projectRoot)
        => Locations.TryGetValue(Normalize(projectRoot), out var location) ? location.Root : Initialize(projectRoot);

    public static string GetTemporaryRoot(string projectRoot, string defaultPath)
        => string.IsNullOrWhiteSpace(RedirectRoot) ? defaultPath : ResolvePath(projectRoot, "cache/render");

    public static IReadOnlyList<string> GetStorageRoots(string projectRoot)
    {
        projectRoot = Normalize(projectRoot);
        var roots = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) { projectRoot };
        if (Locations.TryGetValue(projectRoot, out var location)) roots.Add(location.Root);
        try { roots.Add(GetConfiguredRoot(projectRoot)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { }
        return roots.ToArray();
    }

    public static void Bind(string projectRoot, string cacheRoot, string? projectName = null, bool pin = false)
    {
        projectRoot = Normalize(projectRoot);
        cacheRoot = Normalize(cacheRoot);
        lock (Gate)
        {
            if (Locations.TryGetValue(projectRoot, out var current))
            {
                if (!string.Equals(cacheRoot, current.Root, Comparison))
                    throw new InvalidOperationException("The cache directory cannot change while the project is open.");
                if (pin) Locations[projectRoot] = current with { Pinned = true };
                return;
            }
            string name = string.IsNullOrWhiteSpace(projectName) ? ReadProjectName(projectRoot) : projectName;
            if (!string.Equals(cacheRoot, projectRoot, Comparison) && !string.Equals(cacheRoot, GetConfiguredRoot(projectRoot, name), Comparison))
                throw new UnauthorizedAccessException("The cache directory does not match the configured project cache location.");
            Locations[projectRoot] = new(cacheRoot, Pinned: pin);
        }
    }

    public static void Forget(string projectRoot, bool releasePinned = false)
    {
        projectRoot = Normalize(projectRoot);
        lock (Gate)
            if (releasePinned || !Locations.TryGetValue(projectRoot, out var location) || !location.Pinned)
                Locations.TryRemove(projectRoot, out _);
    }

    public static Exception? TakeRedirectError(string projectRoot)
    {
        projectRoot = Normalize(projectRoot);
        lock (Gate)
        {
            if (!Locations.TryGetValue(projectRoot, out var location) || location.Error is null) return null;
            Locations[projectRoot] = location with { Error = null };
            return location.Error;
        }
    }

    public static string ResolvePath(string projectRoot, string relativePath)
    {
        projectRoot = Normalize(projectRoot);
        string logicalPath = ResolveUnder(projectRoot, relativePath);
        string relative = Path.GetRelativePath(projectRoot, logicalPath);
        string first = relative.Split(Path.DirectorySeparatorChar)[0];
        if (DirectoryNames.Contains(first, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) && !IsProjectCover(logicalPath))
            return ResolveUnder(GetRoot(projectRoot), relative);
        return logicalPath;
    }

    public static string GetRelativePath(string projectRoot, string fullPath)
    {
        projectRoot = Normalize(projectRoot);
        fullPath = Path.GetFullPath(fullPath);
        string cacheRoot = GetRoot(projectRoot);
        if (IsUnder(fullPath, cacheRoot))
        {
            string relative = Path.GetRelativePath(cacheRoot, fullPath);
            if (string.Equals(ResolvePath(projectRoot, relative), fullPath, Comparison))
                return relative.Replace(Path.DirectorySeparatorChar, '/');
        }
        if (!IsUnder(fullPath, projectRoot)) throw new UnauthorizedAccessException("The path escapes the project and its cache directory.");
        return Path.GetRelativePath(projectRoot, fullPath).Replace(Path.DirectorySeparatorChar, '/');
    }

    public static bool IsProjectCover(string path)
    {
        string fileName = Path.GetFileName(path);
        string? directory = Path.GetDirectoryName(path);
        if (string.Equals(fileName, "cover.png", Comparison)) return IsProjectDirectory(directory);
        return string.Equals(fileName, "_project.png", Comparison) &&
               string.Equals(Path.GetFileName(directory), "thumbs", Comparison) &&
               IsProjectDirectory(Path.GetDirectoryName(directory));
    }

    public static string TimelineThumbnailPath(Guid clipId, string? cachedSource = null)
        => cachedSource is null ? $"thumbs/perClip/{clipId}/timeline" : $"thumbs/perClip/{clipId}/timeline/{Path.GetFileNameWithoutExtension(cachedSource)}";

    public static bool IsUnder(string path, string root)
    {
        path = Normalize(path);
        root = Normalize(root);
        return string.Equals(path, root, Comparison) || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, Comparison);
    }

    public static void VerifyWritable(string root)
    {
        Directory.CreateDirectory(root);
        using var file = new FileStream(Path.Combine(root, $".pjfc-write-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        file.WriteByte(0);
    }

    private static void PrepareRoot(string root)
    {
        VerifyWritable(root);
        foreach (string directory in DirectoryNames)
            if (directory != "thumbs") VerifyWritable(Path.Combine(root, directory));
        File.WriteAllText(Path.Combine(root, MarkerFileName), string.Empty);
    }

    private static bool IsProjectDirectory(string? path)
        => path is not null && (File.Exists(Path.Combine(path, "project.pjfc")) || File.Exists(Path.Combine(path, "project.json")));

    private static string ResolveUnder(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        relativePath = relativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relativePath) || relativePath.Contains(':')) throw new ArgumentException("The path must be relative.", nameof(relativePath));
        string path = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!IsUnder(path, root)) throw new UnauthorizedAccessException("The path escapes its root directory.");
        return path;
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string GetDefaultCacheRoot(string projectRoot, string? projectName)
    {
        string name = string.IsNullOrWhiteSpace(projectName) ? ReadProjectName(projectRoot) : projectName;
        name = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") name = Path.GetFileName(projectRoot);
        return Normalize(Path.Combine(userDataRoot, "Caches", name));
    }

    private static string GetDefaultUserDataPath()
    {
        string path;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacCatalyst())
        {
            path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(path))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
        }
        else if (OperatingSystem.IsLinux())
        {
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("The user data directory is unavailable.");
            return Normalize(Path.Combine(path, ".projectFrameCut"));
        }
        else
        {
            path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(path)) path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("The user data directory is unavailable.");
        return Path.Combine(path, "projectFrameCut");
    }

    private static string ReadProjectName(string root)
    {
        string path = Path.Combine(root, File.Exists(Path.Combine(root, "project.pjfc")) ? "project.pjfc" : "project.json");
        try
        {
            if (File.Exists(path))
            {
                using var json = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { AllowTrailingCommas = true });
                if (json.RootElement.TryGetProperty("ProjectName", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
                    return name.GetString()!;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return Path.GetFileName(root);
    }
}
