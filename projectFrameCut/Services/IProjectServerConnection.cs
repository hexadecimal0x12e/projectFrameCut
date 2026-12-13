using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Services;

internal interface IProjectServerConnection
{
    ProjectServerManifest? Manifest { get; }
    Guid CacheServerId { get; }
    string Name { get; }
    string Token { get; }
    IEnumerable<Uri> Addresses { get; }
    bool IsLocalDaemon { get; }
    IRenderTransport Connect(string route, string clientId, string? token = null);
}
