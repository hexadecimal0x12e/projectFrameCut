using System.Runtime.CompilerServices;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

/// <summary>
/// Caches the render backend content catalog for a draft page.
/// Remote sessions use the render RPC; local sessions use the shared in-process builder.
/// </summary>
internal static class RenderCapabilityCatalogService
{
    private sealed class Entry
    {
        public ContentCatalog? Catalog;
        public DateTime FetchedAt;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private static readonly ConditionalWeakTable<DraftPage, Entry> Entries = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    public static ContentCatalog? TryGet(DraftPage page)
        => Entries.TryGetValue(page, out var entry) ? entry.Catalog : null;

    public static void Invalidate(DraftPage page)
    {
        if (Entries.TryGetValue(page, out var entry)) entry.Catalog = null;
    }

    public static async Task<ContentCatalog?> GetAsync(DraftPage page, bool force = false)
    {
        var entry = Entries.GetValue(page, _ => new Entry());
        if (!force && IsFresh(entry)) return entry.Catalog;
        await entry.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!force && IsFresh(entry)) return entry.Catalog;
            try
            {
                var client = page.RenderClient;
                var catalog = client is null
                    ? await Task.Run(RenderContentCatalogBuilder.Build).ConfigureAwait(false)
                    : await client.GetContentCatalogAsync().ConfigureAwait(false);
                entry.Catalog = catalog;
                entry.FetchedAt = DateTime.UtcNow;
                return catalog;
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Load render content catalog");
                return entry.Catalog;
            }
        }
        finally { entry.Gate.Release(); }
    }

    private static bool IsFresh(Entry entry)
        => entry.Catalog is not null && DateTime.UtcNow - entry.FetchedAt < Ttl;
}
