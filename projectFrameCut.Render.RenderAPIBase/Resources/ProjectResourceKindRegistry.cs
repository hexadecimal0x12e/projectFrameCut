namespace projectFrameCut.Render.RenderAPIBase.Resources;

/// <summary>
/// Context passed to a custom resource kind's open handler when the user triggers opening a resource.
/// </summary>
public sealed record ProjectResourceOpenContext(
    string Scope,
    ProjectResourceRecord Record,
    string? ExtractedPackageDirectory = null);

/// <summary>
/// Launch specification returned by a plugin's custom resource open handler.
/// All paths are relative to the owning plugin's installed package root directory.
/// </summary>
public sealed record ProjectResourceOpenAction(
    string ExecutableRelativePath,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectoryRelativePath = null,
    string? Description = null);

/// <summary>
/// Declares a custom resource library type provided by a plugin.
/// </summary>
/// <param name="Kind">A unique identifier for the resource kind. <b>Format should be <PluginID>.<YourResourceKindName></b></param>
public sealed record ProjectResourceKindDescriptor(
    string Kind,
    string DisplayName,
    string Icon = "□",
    string Description = "",
    string ActionHint = "",
    string? CategoryDirectory = null,
    string DisplayNameKey = "",
    string DescriptionKey = "",
    int PayloadSchema = 1,
    string? CanonicalPayloadPath = null,
    IReadOnlyList<string>? ImportExtensions = null,
    Func<ProjectResourceOpenContext, ProjectResourceOpenAction?>? OpenHandler = null)
{
    public bool SupportsOpen => OpenHandler is not null;

    public string ResolveCategoryDirectory() =>
        !string.IsNullOrWhiteSpace(CategoryDirectory)
            ? CategoryDirectory
            : ProjectResourceKinds.DefaultCategoryFor(Kind);
}

/// <summary>
/// Thread-safe registry of plugin-declared custom resource kinds.
/// </summary>
public sealed class ProjectResourceKindRegistry
{
    private sealed record Entry(string PluginId, ProjectResourceKindDescriptor Descriptor);

    public static ProjectResourceKindRegistry Shared { get; } = new();

    private readonly object _sync = new();
    private Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private long _revision;

    public long Revision => Volatile.Read(ref _revision);

    public event Action? Changed;

    public void Register(string pluginId, IEnumerable<ProjectResourceKindDescriptor> kinds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(kinds);

        var incoming = kinds.ToList();
        var seenInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in incoming)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (string.IsNullOrWhiteSpace(descriptor.Kind) || descriptor.Kind.Length > 200)
                throw new ArgumentException("Resource kind must contain 1 to 200 non-whitespace characters.", nameof(kinds));
            if (ProjectResourceKinds.IsBuiltIn(descriptor.Kind))
                throw new ArgumentException($"Resource kind '{descriptor.Kind}' conflicts with a built-in resource kind.", nameof(kinds));
            if (!seenInBatch.Add(descriptor.Kind))
                throw new ArgumentException($"Duplicate resource kind '{descriptor.Kind}' in plugin '{pluginId}'.", nameof(kinds));
            if (descriptor.PayloadSchema <= 0)
                throw new ArgumentException($"Resource kind '{descriptor.Kind}' must have a positive PayloadSchema.", nameof(kinds));
            if (descriptor.CategoryDirectory is not null)
                ValidateCategoryDirectory(descriptor.CategoryDirectory, descriptor.Kind);
        }

        bool changed = false;
        lock (_sync)
        {
            var next = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, entry) in _entries)
            {
                if (string.Equals(entry.PluginId, pluginId, StringComparison.Ordinal))
                {
                    changed = true;
                    continue;
                }
                next[key] = entry;
            }

            foreach (var descriptor in incoming)
            {
                if (next.TryGetValue(descriptor.Kind, out var existing))
                    throw new InvalidOperationException(
                        $"Resource kind '{descriptor.Kind}' is already registered by plugin '{existing.PluginId}'.");
                next[descriptor.Kind] = new Entry(pluginId, descriptor);
                changed = true;
            }

            if (changed)
            {
                Volatile.Write(ref _entries, next);
                Interlocked.Increment(ref _revision);
            }
        }

        if (changed) Changed?.Invoke();
    }

    public void Unregister(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;

        bool changed = false;
        lock (_sync)
        {
            var next = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, entry) in _entries)
            {
                if (string.Equals(entry.PluginId, pluginId, StringComparison.Ordinal))
                {
                    changed = true;
                    continue;
                }
                next[key] = entry;
            }

            if (changed)
            {
                Volatile.Write(ref _entries, next);
                Interlocked.Increment(ref _revision);
            }
        }

        if (changed) Changed?.Invoke();
    }

    public bool TryGet(string kind, out ProjectResourceKindDescriptor? descriptor)
    {
        descriptor = null;
        if (string.IsNullOrWhiteSpace(kind)) return false;
        if (Volatile.Read(ref _entries).TryGetValue(kind, out var entry))
        {
            descriptor = entry.Descriptor;
            return true;
        }
        return false;
    }

    public bool TryGetEntry(string kind, out string pluginId, out ProjectResourceKindDescriptor? descriptor)
    {
        pluginId = "";
        descriptor = null;
        if (string.IsNullOrWhiteSpace(kind)) return false;
        if (Volatile.Read(ref _entries).TryGetValue(kind, out var entry))
        {
            pluginId = entry.PluginId;
            descriptor = entry.Descriptor;
            return true;
        }
        return false;
    }

    public string? GetOwnerPluginId(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        return Volatile.Read(ref _entries).TryGetValue(kind, out var entry) ? entry.PluginId : null;
    }

    public IReadOnlyList<ProjectResourceKindDescriptor> GetAll() =>
        Volatile.Read(ref _entries).Values
            .Select(entry => entry.Descriptor)
            .OrderBy(descriptor => descriptor.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(descriptor => descriptor.Kind, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static void ValidateCategoryDirectory(string categoryDirectory, string kind)
    {
        if (string.IsNullOrWhiteSpace(categoryDirectory)) return;
        var invalid = Path.GetInvalidFileNameChars();
        if (categoryDirectory is "." or ".."
            || categoryDirectory.Contains('/')
            || categoryDirectory.Contains('\\')
            || categoryDirectory.Any(ch => invalid.Contains(ch)))
        {
            throw new ArgumentException(
                $"Invalid category directory '{categoryDirectory}' for resource kind '{kind}'.",
                nameof(categoryDirectory));
        }
    }
}
