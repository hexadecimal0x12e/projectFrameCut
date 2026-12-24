using System.Collections.Concurrent;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;

namespace projectFrameCut.Render.EncodeAndDecode;

/// <summary>
/// Resolves resource packages for <see cref="IResourceBoundVirtualSource"/> instances
/// through the attached editing client's resource library.
/// </summary>
public static class ProjectResourceSourceRuntime
{
    private static EditingClient? _client;
    private static readonly AsyncLocal<IProjectResourceClient?> _scopedClient = new();
    private static readonly ConcurrentDictionary<string, ProjectResourcePackageContent> _packageCache = new(StringComparer.Ordinal);

    public static bool IsAvailable => _scopedClient.Value is not null || Volatile.Read(ref _client) is not null;

    public static void Attach(EditingClient client)
    {
        var previous = Interlocked.Exchange(ref _client, client);
        if (!ReferenceEquals(previous, client)) _packageCache.Clear();
    }

    public static void Detach(EditingClient client)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _client, null, client), client))
            _packageCache.Clear();
    }

    public static IDisposable Use(IProjectResourceClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        var previous = _scopedClient.Value;
        _scopedClient.Value = client;
        return new Scope(previous);
    }

    public static ProjectResourcePackageContent LoadPackage(ProjectResourceBinding binding, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!binding.IsValid)
            throw new InvalidOperationException("The bound resource reference is invalid.");

        var scoped = _scopedClient.Value;
        var client = scoped ?? (Volatile.Read(ref _client) is { } editing
            ? new ProjectResourceClient(editing)
            : throw new InvalidOperationException("No project resource client is attached to resolve the bound resource."));

        var useCache = scoped is null && !string.IsNullOrWhiteSpace(binding.ContentHash);
        var cacheKey = useCache ? $"{binding.Scope}|{binding.ResourceId:N}|{binding.ContentHash}" : string.Empty;
        if (useCache && _packageCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var bytes = client.DownloadPackageAsync(binding.Scope, binding.ResourceId, binding.ContentHash, ct)
            .GetAwaiter().GetResult();
        var package = ProjectResourcePackageIO.ReadPackage(bytes);
        if (useCache) _packageCache[cacheKey] = package;
        return package;
    }

    public static void ApplyBinding(IResourceBoundVirtualSource source, ProjectResourceBinding? clipBinding)
    {
        ArgumentNullException.ThrowIfNull(source);
        var binding = clipBinding ?? source.BoundResource;
        if (binding is null || !binding.IsValid) return;

        if (!string.IsNullOrWhiteSpace(source.ResourceKind)
            && !string.IsNullOrWhiteSpace(binding.Kind)
            && !string.Equals(source.ResourceKind, binding.Kind, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Virtual source expects resource kind '{source.ResourceKind}', but bound resource '{binding.Name}' ({binding.ResourceId}) has kind '{binding.Kind}'.");
        }

        source.BoundResource = binding;
        if (source.ResourcePackage is null && IsAvailable)
            source.ResourcePackage = LoadPackage(binding);
    }

    private sealed class Scope(IProjectResourceClient? previous) : IDisposable
    {
        public void Dispose() => _scopedClient.Value = previous;
    }
}
