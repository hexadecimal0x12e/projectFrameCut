using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using ProtoBuf;

namespace projectFrameCut.Editing;

public enum DaemonOperation
{
    GetServerInfo = 4000,
    ProjectManagement = 4001,
    SessionRpc = 4002,
    Shutdown = 4003,
    SetHostProcess = 4004,
}

public enum DaemonSessionChannel
{
    Editing = 0,
    Render = 1,
    Control = 2,
}

[ProtoContract]
public sealed class DaemonProjectRequest
{
    [ProtoMember(1)] public int OperationCode { get; set; }
    [ProtoMember(2)] public byte[] Payload { get; set; } = [];
}

[ProtoContract]
public sealed class DaemonSessionRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public string Token { get; set; } = "";
    [ProtoMember(3)] public int Channel { get; set; }
    [ProtoMember(4)] public byte[] Envelope { get; set; } = [];
}

[ProtoContract]
public sealed class DaemonHostProcessRequest
{
    [ProtoMember(1)] public int ProcessId { get; set; }
    [ProtoMember(2)] public string ProjectIdentifier { get; set; } = "";
    [ProtoMember(3)] public string AppUserModelId { get; set; } = "";
    [ProtoMember(4)] public string ExecutablePath { get; set; } = "";
    [ProtoMember(5)] public bool ClearProjectIdentifier { get; set; }
    [ProtoMember(6)] public bool CrashRestartDisabled { get; set; }
}

[ProtoContract]
public sealed class DaemonServerInfo
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; }
    [ProtoMember(2)] public Guid ServerId { get; set; }
    [ProtoMember(3)] public string DisplayName { get; set; } = "";
    [ProtoMember(4)] public int SessionCount { get; set; }
    [ProtoMember(5)] public bool SupportsLocalProjectPaths { get; set; }
}

public sealed class DaemonDescriptor
{
    public const int CurrentProtocolVersion = 1;
    public const string FileName = "daemon.json";
    public const string DirectoryName = "daemon";

    public int ProtocolVersion { get; set; } = CurrentProtocolVersion;
    public Guid ServerId { get; set; }
    public string DisplayName { get; set; } = "";
    public string PipeName { get; set; } = "";
    public string SocketPath { get; set; } = "";
    public string Token { get; set; } = "";
    public int ProcessId { get; set; }
    public DateTime StartedAtUtc { get; set; }

    public bool IsUnixSocket => !string.IsNullOrWhiteSpace(SocketPath);

    public static string GetDirectory(string basicDataRoot) => Path.Combine(basicDataRoot, DirectoryName);
    public static string GetPath(string basicDataRoot) => Path.Combine(GetDirectory(basicDataRoot), FileName);

    public static async Task<DaemonDescriptor?> ReadAsync(string basicDataRoot, CancellationToken ct = default)
    {
        try
        {
            await using var stream = new FileStream(GetPath(basicDataRoot), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync<DaemonDescriptor>(stream, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public static async Task WriteAsync(string basicDataRoot, DaemonDescriptor descriptor, CancellationToken ct = default)
    {
        var directory = GetDirectory(basicDataRoot);
        Directory.CreateDirectory(directory);
        Restrict(directory, unixMode: UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(directory, FileName);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, descriptor, cancellationToken: ct).ConfigureAwait(false);
            Restrict(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, overwrite: true);
        }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
    }

    public static void Delete(string basicDataRoot)
    {
        try { File.Delete(GetPath(basicDataRoot)); } catch { }
    }

    private static void Restrict(string path, UnixFileMode unixMode)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, unixMode);
    }
}

public sealed class DaemonRouteTransport(DaemonDescriptor descriptor, string route, string? token = null) : IRenderTransport
{
    private readonly string _route = route.Trim('/');
    private readonly string _token = token ?? descriptor.Token;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IRenderTransport? _inner;

    public async ValueTask<RenderResponseEnvelope> SendAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        var inner = await GetInnerAsync(cancellationToken).ConfigureAwait(false);
        bool direct = Enum.IsDefined(typeof(DaemonOperation), request.OperationCode);
        var outer = direct ? request : Wrap(request);
        var response = await inner.SendAsync(outer, cancellationToken).ConfigureAwait(false);
        if (direct || response.Error is not null || response.Payload.Length == 0) return response;
        var unwrapped = RenderRpcSerializer.Deserialize<RenderResponseEnvelope>(response.Payload);
        unwrapped.RequestId = request.RequestId;
        return unwrapped;
    }

    private RenderRequestEnvelope Wrap(RenderRequestEnvelope request)
    {
        if (Enum.IsDefined(typeof(DaemonOperation), request.OperationCode)) return request;
        if (request.CancelRequestId != Guid.Empty)
            return new()
            {
                RequestId = request.RequestId,
                ClientId = request.ClientId,
                OperationCode = (int)DaemonOperation.SessionRpc,
                CancelRequestId = request.CancelRequestId,
                Payload = RenderRpcSerializer.Serialize(CreateSessionRequest(Guid.Empty, DaemonSessionChannel.Control, request)),
            };

        if (_route.Length == 0 || _route.Equals("projects", StringComparison.Ordinal))
            return new()
            {
                RequestId = request.RequestId,
                ClientId = request.ClientId,
                OperationCode = (int)DaemonOperation.ProjectManagement,
                Payload = RenderRpcSerializer.Serialize(new DaemonProjectRequest
                {
                    OperationCode = request.OperationCode,
                    Payload = request.Payload,
                }),
            };

        if (!TryParseSession(_route, out var sessionId, out var channel))
            throw new ArgumentException($"Unsupported daemon route '{_route}'.");
        return new()
        {
            RequestId = request.RequestId,
            ClientId = request.ClientId,
            OperationCode = (int)DaemonOperation.SessionRpc,
            Payload = RenderRpcSerializer.Serialize(CreateSessionRequest(sessionId, channel, request)),
        };
    }

    private DaemonSessionRequest CreateSessionRequest(Guid sessionId, DaemonSessionChannel channel, RenderRequestEnvelope request) => new()
    {
        SessionId = sessionId,
        Token = _token,
        Channel = (int)channel,
        Envelope = RenderRpcSerializer.Serialize(request),
    };

    private async ValueTask<IRenderTransport> GetInnerAsync(CancellationToken ct)
    {
        if (_inner is not null) return _inner;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_inner is not null) return _inner;
            var clientId = $"daemon-{Guid.NewGuid():N}";
            return _inner = descriptor.IsUnixSocket
                ? new UnixSocketRenderClientTransport(descriptor.SocketPath, descriptor.Token, clientId)
                : new NamedPipeRenderClientTransport(descriptor.PipeName, descriptor.Token, clientId);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_inner is { } inner) await inner.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    internal static bool TryParseSession(string route, out Guid sessionId, out DaemonSessionChannel channel)
    {
        sessionId = Guid.Empty;
        channel = DaemonSessionChannel.Control;
        var parts = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].Equals("sessions", StringComparison.Ordinal)
            || !Guid.TryParseExact(parts[1], "D", out sessionId)) return false;
        channel = parts.Length < 3 ? DaemonSessionChannel.Control : parts[2].ToLowerInvariant() switch
        {
            "editing" or "assets" or "media" => DaemonSessionChannel.Editing,
            "render" => DaemonSessionChannel.Render,
            _ => DaemonSessionChannel.Control,
        };
        return true;
    }
}
