using System.Net;
using System.Text.Json;

namespace projectFrameCut.IntegratedAPIServer;

public sealed record ProjectServerManifest(Guid ServerId, string DisplayName, Uri[] Addresses)
{
    public const string FileName = "pjfcServer.json";

    /// <summary>True when the server accepts uploaded projects for remote rendering.</summary>
    public bool RemoteRender { get; init; }

    public static Uri? ParseAddress(string? address)
    {
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip)
            && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)))
            return null;
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    public static async ValueTask<ProjectServerManifest> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var manifest = await JsonSerializer.DeserializeAsync(stream, IntegratedApiJsonContext.Default.ProjectServerManifest, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The server manifest must be a JSON object.");
        if (manifest.ServerId == Guid.Empty)
            throw new InvalidDataException("serverId must be a non-empty UUID.");
        if (string.IsNullOrWhiteSpace(manifest.DisplayName))
            throw new InvalidDataException("displayName is required.");
        if (manifest.Addresses is not { Length: > 0 })
            throw new InvalidDataException("addresses must contain at least one server address.");
        var addresses = manifest.Addresses.Select((address, index) => ParseAddress(address?.OriginalString)
            ?? throw new InvalidDataException($"addresses[{index}] must be a concrete HTTP(S) base URL without credentials, query or fragment."))
            .Distinct().ToArray();
        return new(manifest.ServerId, manifest.DisplayName.Trim(), addresses) { RemoteRender = manifest.RemoteRender };
    }
}
