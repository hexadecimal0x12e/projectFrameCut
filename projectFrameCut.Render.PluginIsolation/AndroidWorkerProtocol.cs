using projectFrameCut.Render.Contracts;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace projectFrameCut.Render.PluginIsolation;

internal enum AndroidWorkerOperation
{
    Start = 1,
    Stop = 2,
}

internal enum AndroidWorkerRole { Plugin, Editing, Rendering, Export }

internal sealed record AndroidWorkerEndpoint(string LaunchRoot, int Port, string Key);

internal sealed record AndroidProjectWorkerOptions(
    string SessionRoot, string Token, string DataRoot, string UserDataRoot, string? ProjectRoot,
    string? CacheRoot, string Locale, int? EditingPort = null, string? EditingToken = null,
    bool PrivateRender = false, string[]? RenderArguments = null,
    string[]? ApprovedPluginManifests = null, string[]? DevelopmentRoots = null,
    AndroidWorkerEndpoint? PluginHost = null);

internal sealed record AndroidWorkerRequest(
    AndroidWorkerOperation Operation,
    Guid SessionId,
    string? PluginId = null,
    string? PackageHash = null,
    string? Token = null,
    int Port = 0,
    int HostProcessId = 0,
    AndroidWorkerRole Role = AndroidWorkerRole.Plugin);

internal sealed record AndroidWorkerResponse(int ProcessId = 0, string? Error = null);

internal static class AndroidWorkerProtocol
{
    internal const string InstanceName = "android-shell";
    internal const int KeySize = 32;
    internal const string PluginPortOption = "androidPluginPort";
    internal const string PluginDataRootOption = "androidPluginDataRoot";
    private const int MaximumMessageSize = 4096;

    internal static string GetPortPath(string sessionRoot, string name) => Path.Combine(sessionRoot, name + ".port");

    internal static bool IsHash(string? value) =>
        value is { Length: KeySize * 2 } && value.All(Uri.IsHexDigit);

    internal static bool IsPluginId(string? value) => !string.IsNullOrWhiteSpace(value)
        && value is not ("." or "..")
        && value.IndexOfAny(['/', '\\', '\0']) < 0
        && !value.Any(char.IsControl);

    internal static byte[] ServiceKey(byte[] key, string runtimeHash) =>
        HMACSHA256.HashData(key, Convert.FromHexString(runtimeHash));

    internal static async Task<NetworkStream> ConnectAsync(int port, byte[] key, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            await LoopbackRpcAuthentication.AuthenticateAsync(stream, key, initiator: true, cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static async Task<NetworkStream> AcceptAsync(TcpListener listener, byte[] key, CancellationToken cancellationToken)
    {
        while (true)
        {
            var socket = await listener.AcceptSocketAsync(cancellationToken).ConfigureAwait(false);
            socket.NoDelay = true;
            var stream = new NetworkStream(socket, ownsSocket: true);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await LoopbackRpcAuthentication.AuthenticateAsync(stream, key, initiator: false, timeout.Token).ConfigureAwait(false);
                return stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    internal static async Task WriteAsync<T>(Stream stream, T message, CancellationToken cancellationToken) where T : class
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message);
        if (data.Length > MaximumMessageSize) throw new InvalidDataException("Android worker message is too large.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, data.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancellationToken) where T : class
    {
        var header = new byte[sizeof(int)];
        var read = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        await stream.ReadExactlyAsync(header.AsMemory(read), cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumMessageSize) throw new InvalidDataException("Invalid Android worker message length.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("Invalid Android worker message.");
    }
}
