#if !HEADLESS
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Maui.Storage;
using projectFrameCut.Editing;
using projectFrameCut.IntegratedAPIServer;

namespace projectFrameCut.Services;

internal sealed record RemoteSource(Guid Id, [property: JsonPropertyName("Name")] string? CustomName, Uri Server,
    ProjectServerManifest? Manifest = null)
{
    public Uri? PreferredAddress { get; init; }
    [JsonIgnore] public string Name => CustomName ?? Manifest?.DisplayName ?? Server.Authority;
    [JsonIgnore] public Guid ServerId => Manifest?.ServerId ?? Id;
    [JsonIgnore] internal Guid CacheServerId => Manifest?.ServerId ?? RemoteAssetCache.GetAddressId(Server);

    public bool Equals(RemoteSource? other) => other is not null && Id == other.Id
        && CustomName == other.CustomName && Server == other.Server
        && Manifest?.ServerId == other.Manifest?.ServerId && Manifest?.DisplayName == other.Manifest?.DisplayName
        && (Manifest is null || Manifest.Addresses.SequenceEqual(other.Manifest!.Addresses));

    public override int GetHashCode() => HashCode.Combine(Id, CustomName, Server, ServerId);
}

internal static class RemoteSources
{
    private const string SettingKey = "Remote_Sources";
    private const string SelectedSourceKey = "Remote_SelectedSource";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<Guid, RemoteServerConnection> Connections = [];

    private static string TokenKey(Guid id) => $"projectFrameCut.remote-source.{id:N}";

    internal static Guid? SelectedSourceId
    {
        get => SettingsManager.Settings.TryGetValue(SelectedSourceKey, out var value) && Guid.TryParse(value, out var id) ? id : null;
        set
        {
            if (SelectedSourceId != value)
                SettingsManager.WriteSetting(SelectedSourceKey, value?.ToString("N") ?? "");
        }
    }

    internal static List<RemoteSource> Read()
    {
        if (!SettingsManager.Settings.TryGetValue(SettingKey, out var json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<RemoteSource>>(json) ?? [];
        }
        catch (JsonException ex)
        {
            Log(ex, "Read remote sources");
            return [];
        }
    }

    internal static async Task SaveAsync(RemoteSource? original, string? name, string? address, string? token)
    {
        var server = ProjectServerManifest.ParseAddress(address) ?? throw new ArgumentException(Localized.HomePage_RemoteServerAddress);

        await Gate.WaitAsync();
        try
        {
            var sources = Read();
            var index = sources.FindIndex(source => source.Id == original?.Id);
            var current = index < 0 ? null : sources[index];
            if (original is not null && current?.Server != original.Server)
                throw new InvalidOperationException(SettingsManager.SettingLocalizedResources.RemoteSources_Unavailable);
            if (sources.Any(source => source.Server == server && source.Id != original?.Id))
                throw new ArgumentException(SettingsManager.SettingLocalizedResources.RemoteSources_DuplicateAddress);
            token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
            if (token is null && current?.Server != server)
                throw new ArgumentException(Localized.HomePage_RemoteServerToken);

            RemoteServerConnection? connection = null;
            var manifest = current?.Manifest;
            if (manifest is null || token is not null)
            {
                connection = await RemoteServerConnection.DiscoverAsync(server, token ?? await ReadTokenAsync(current!.Id));
                manifest = connection.Manifest;
                if (current?.Manifest is { } previous && previous.ServerId != manifest?.ServerId)
                    throw new InvalidOperationException("This address identifies a different server. Add it as a separate remote source.");
                if (manifest is not null && current?.Manifest?.ServerId != manifest.ServerId
                    && sources.Any(source => source.Id != original?.Id && source.ServerId == manifest.ServerId))
                    throw new ArgumentException(SettingsManager.SettingLocalizedResources.RemoteSources_DuplicateAddress);
            }

            var source = new RemoteSource(current?.Id ?? manifest?.ServerId ?? Guid.NewGuid(),
                string.IsNullOrWhiteSpace(name) ? null : name.Trim(), server, manifest)
            {
                PreferredAddress = connection?.ActiveAddress ?? current?.PreferredAddress
            };
            await RememberServerAsync(source.Id, source.CacheServerId);
            if (token is not null) await SecureStorage.Default.SetAsync(TokenKey(source.Id), token);
            if (index < 0) sources.Add(source);
            else sources[index] = source;
            SettingsManager.WriteSetting(SettingKey, JsonSerializer.Serialize(sources));
            if (connection is not null) CacheConnection(source.Id, connection);
        }
        finally { Gate.Release(); }
    }

    internal static async Task RemoveAsync(RemoteSource source)
    {
        await Gate.WaitAsync();
        try
        {
            var sources = Read();
            if (sources.RemoveAll(current => current.Id == source.Id && current.Server == source.Server) == 0)
                throw new InvalidOperationException(SettingsManager.SettingLocalizedResources.RemoteSources_Unavailable);
            SecureStorage.Default.Remove(TokenKey(source.Id));
            SettingsManager.WriteSetting(SettingKey, JsonSerializer.Serialize(sources));
            if (SelectedSourceId == source.Id) SelectedSourceId = null;
            Connections.Remove(source.Id);
        }
        finally { Gate.Release(); }
    }

    internal static async Task<RemoteServerConnection> ConnectAsync(RemoteSource source, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var sources = Read();
            var index = sources.FindIndex(current => current.Id == source.Id && current.Server == source.Server);
            if (index < 0)
                throw new InvalidOperationException(SettingsManager.SettingLocalizedResources.RemoteSources_Unavailable);
            if (Connections.TryGetValue(source.Id, out var connection))
            {
                await RememberServerAsync(source.Id, connection.CacheServerId, ct);
                return connection;
            }

            var current = sources[index];
            var token = await ReadTokenAsync(current.Id);
            ct.ThrowIfCancellationRequested();
            if (current.Manifest is { } manifest)
            {
                connection = new(current.Server, token, manifest, current.PreferredAddress);
            }
            else
            {
                connection = await RemoteServerConnection.DiscoverAsync(current.Server, token, ct);
                if (connection.Manifest is { } discovered)
                {
                    current = current with
                    {
                        Manifest = discovered,
                        PreferredAddress = current.Server,
                        CustomName = current.CustomName == current.Server.Authority ? null : current.CustomName
                    };
                    sources[index] = current;
                    SettingsManager.WriteSetting(SettingKey, JsonSerializer.Serialize(sources));
                }
            }
            await RememberServerAsync(current.Id, connection.CacheServerId, ct);
            CacheConnection(source.Id, connection);
            return connection;
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Re-reads a server manifest so capability changes (for example remote rendering being
    /// enabled on the server) become visible without restarting the client.
    /// </summary>
    internal static async Task<bool> RefreshAsync(RemoteSource source, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var sources = Read();
            var index = sources.FindIndex(current => current.Id == source.Id);
            if (index < 0) return false;
            var current = sources[index];
            var token = await ReadTokenAsync(current.Id);
            var connection = await RemoteServerConnection.DiscoverAsync(current.Server, token, ct);
            if (connection.Manifest is not { } manifest) return false;
            var updated = current with { Manifest = manifest, PreferredAddress = connection.ActiveAddress ?? current.PreferredAddress };
            if (updated != current)
            {
                sources[index] = updated;
                SettingsManager.WriteSetting(SettingKey, JsonSerializer.Serialize(sources));
            }
            CacheConnection(current.Id, connection);
            await RememberServerAsync(current.Id, connection.CacheServerId, ct);
            return true;
        }
        finally { Gate.Release(); }
    }

    private static void CacheConnection(Guid id, RemoteServerConnection connection)
    {
        Connections[id] = connection;
        connection.AddressChanged = (address, manifest) => _ = RememberAddressAsync(id, connection, address, manifest);
    }

    private static async Task RememberAddressAsync(Guid id, RemoteServerConnection connection, Uri address, ProjectServerManifest manifest)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Connections.GetValueOrDefault(id) != connection || connection.ActiveAddress != address) return;
            var sources = Read();
            var index = sources.FindIndex(source => source.Id == id);
            if (index < 0) return;
            var current = sources[index];
            var updated = current with { Manifest = manifest, PreferredAddress = address };
            if (current.PreferredAddress == address && current == updated) return;
            sources[index] = updated;
            SettingsManager.WriteSetting(SettingKey, JsonSerializer.Serialize(sources));
        }
        catch (Exception ex) { Log(ex, "Remember remote server address"); }
        finally { Gate.Release(); }
    }

    private static async Task<string> ReadTokenAsync(Guid id)
    {
        var token = await SecureStorage.Default.GetAsync(TokenKey(id));
        return !string.IsNullOrWhiteSpace(token) ? token : throw new InvalidOperationException(Localized.HomePage_RemoteServerToken);
    }

    private static async Task RememberServerAsync(Guid sourceId, Guid serverId, CancellationToken ct = default)
    {
        try { await new RemoteAssetCache(MauiProgram.DataPath).RememberServerAsync(sourceId, serverId, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log(ex, "Remember remote asset cache source"); }
    }
}
#endif
