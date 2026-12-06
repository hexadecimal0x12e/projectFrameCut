using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Services;

/// <summary>
/// Installs the platform implementation of the <c>FilePayloadProvider</c> RPC capability.
/// Android uses the Storage Access Framework and persists URI permissions; other platforms
/// keep using plain file paths so the capability is simply absent.
/// </summary>
internal static class FilePayloadProviderService
{
    private static readonly Lazy<IFilePayloadProvider?> LazyProvider = new(CreateProvider);

    internal static IFilePayloadProvider? Provider => LazyProvider.Value;
    internal static bool IsAvailable => Provider is { Capability.Available: true };

    internal static void Initialize()
    {
        var provider = Provider;
        if (provider is null) return;
        EditingClient.DefaultFilePayloadProvider = provider;
    }

    private static IFilePayloadProvider? CreateProvider()
    {
#if ANDROID
        try { return new projectFrameCut.Platforms.Android.AndroidFilePayloadProvider(); }
        catch (Exception ex)
        {
            projectFrameCut.Shared.Logger.Log(ex, "Create Android file payload provider");
            return null;
        }
#else
        return null;
#endif
    }
}
