using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.Services;
#if !HEADLESS
/// <summary>
/// Legacy template, text style and effect group libraries are migrated by the editing server scan.
/// The client only triggers one library listing so the migration runs before resource queries.
/// </summary>
internal static class ProjectResourceMigration
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static async Task EnsureAsync(DraftPage page, CancellationToken ct = default)
    {
        if (page.EditingClient is not { } editing) return;
        await EnsureAsync(editing, ct).ConfigureAwait(false);
    }

    internal static async Task EnsureAsync(EditingClient editing, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var client = new ProjectResourceClient(editing);
            await client.ListLibrariesAsync(ct).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }
}

#endif