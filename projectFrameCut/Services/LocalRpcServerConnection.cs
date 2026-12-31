#if !HEADLESS
using System.Security.Cryptography;
using System.Text;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;

namespace projectFrameCut.Services;

internal enum LocalRpcEndpointMode
{
    Token,
    NamedPipeTemplate,
    UnixSocketTemplate,
}

/// <summary>
/// Connects to a local projectFrameCut RPC server via either:
/// 1. An RPC token created by DraftPage or another local component (resolves to
///    <c>projectFrameCut-rpc-&lt;token&gt;-editing_rpc</c> and <c>-rendering_rpc</c>), or
/// 2. A full named-pipe or Unix domain socket path template containing <c>&lt;server&gt;</c>,
///    which is substituted with the target service name (such as <c>editing</c> and <c>render</c>).
/// </summary>
internal sealed class LocalRpcServerConnection : IProjectServerConnection
{
    public const string ServerPlaceholder = "<server>";
    private const string WindowsPipePrefix = @"\\.\pipe\";
    private const string ForwardSlashPipePrefix = "//./pipe/";
    private const string UnixSchemePrefix = "unix://";

    private readonly string _template;
    private readonly string _baseDirectory;

    private LocalRpcServerConnection(
        LocalRpcEndpointMode mode,
        string template,
        string token,
        string name,
        string baseDirectory)
    {
        Mode = mode;
        _template = template;
        Token = token;
        Name = name;
        _baseDirectory = baseDirectory;
        CacheServerId = ComputeEndpointId($"{mode}:{template}");
    }

    public LocalRpcEndpointMode Mode { get; }
    public ProjectServerManifest? Manifest => null;
    public Guid CacheServerId { get; }
    public string Name { get; }
    public string Token { get; }
    public IEnumerable<Uri> Addresses => [];
    public bool IsLocalDaemon => false;
    public bool UsesLocalFilesystem => true;

    internal static LocalRpcServerConnection Parse(string input, string? explicitToken = null, string? baseDirectory = null)
    {
        if (TryParse(input, explicitToken, out var connection, out _, out var error, baseDirectory))
            return connection!;
        throw new ArgumentException(error ?? "Invalid local RPC endpoint or token.", nameof(input));
    }

    internal static bool TryParse(
        string? input,
        string? explicitToken,
        out LocalRpcServerConnection? connection,
        out bool requiresToken,
        out string? error,
        string? baseDirectory = null)
    {
        connection = null;
        requiresToken = false;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "A local RPC token or named-pipe / Unix-socket path template is required.";
            return false;
        }

        string trimmed = input.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            error = "HTTP/HTTPS URLs are not local RPC pipe/socket endpoints.";
            return false;
        }

        string effectiveBaseDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? MauiProgram.LaunchWorkingDirectory
            : baseDirectory;

        if (trimmed.Contains(ServerPlaceholder, StringComparison.OrdinalIgnoreCase))
        {
            LocalRpcEndpointMode mode;
            string template;
            if (TryStripPipePrefix(trimmed, out var strippedPipe))
            {
                mode = LocalRpcEndpointMode.NamedPipeTemplate;
                template = strippedPipe;
            }
            else if (trimmed.StartsWith(UnixSchemePrefix, StringComparison.OrdinalIgnoreCase))
            {
                mode = LocalRpcEndpointMode.UnixSocketTemplate;
                template = trimmed[UnixSchemePrefix.Length..];
            }
            else if (LooksLikeSocketPath(trimmed))
            {
                mode = LocalRpcEndpointMode.UnixSocketTemplate;
                template = trimmed;
            }
            else
            {
                mode = LocalRpcEndpointMode.NamedPipeTemplate;
                template = trimmed;
            }

            if (string.IsNullOrWhiteSpace(template) || string.Equals(template, ServerPlaceholder, StringComparison.OrdinalIgnoreCase))
            {
                error = "The local RPC path template is incomplete.";
                return false;
            }

            string? resolvedToken = !string.IsNullOrWhiteSpace(explicitToken)
                ? explicitToken.Trim()
                : TryExtractStandardToken(template);

            if (string.IsNullOrWhiteSpace(resolvedToken))
            {
                requiresToken = true;
                error = "An RPC token is required for this local pipe or socket path.";
                return false;
            }

            connection = new LocalRpcServerConnection(mode, template, resolvedToken, BuildDisplayName(mode, template), effectiveBaseDir);
            return true;
        }

        if (TryExtractTokenMode(trimmed, out var pipeToken))
        {
            string handshakeToken = !string.IsNullOrWhiteSpace(explicitToken) ? explicitToken.Trim() : pipeToken;
            connection = new LocalRpcServerConnection(
                LocalRpcEndpointMode.Token,
                pipeToken,
                handshakeToken,
                $"Local RPC ({pipeToken[..8]})",
                effectiveBaseDir);
            return true;
        }

        error = $"Specify a 64-character RPC token, or a full named-pipe / Unix-socket path containing {ServerPlaceholder} (for example, \\\\.\\pipe\\my-pjfc-{ServerPlaceholder} or /tmp/pjfc-{ServerPlaceholder}.sock).";
        return false;
    }

    internal string ResolveEndpoint(string route)
    {
        string service = route.Trim('/');
        if (string.IsNullOrWhiteSpace(service))
            throw new ArgumentException("RPC service name is required.", nameof(route));

        return Mode switch
        {
            LocalRpcEndpointMode.Token => service.ToLowerInvariant() switch
            {
                "editing" => RenderProtocol.AdditionalPipePrefix + _template + RenderProtocol.EditingPipeSuffix,
                "render" or "rendering" => RenderProtocol.AdditionalPipePrefix + _template + RenderProtocol.RenderingPipeSuffix,
                var other => RenderProtocol.AdditionalPipePrefix + _template + "-" + other + "_rpc",
            },
            LocalRpcEndpointMode.NamedPipeTemplate => ResolveNamedPipeTemplate(service),
            LocalRpcEndpointMode.UnixSocketTemplate => ResolveUnixSocketTemplate(service),
            _ => throw new NotSupportedException($"Unsupported local RPC endpoint mode '{Mode}'."),
        };
    }

    public IRenderTransport Connect(string route, string clientId, string? token = null)
    {
        string endpoint = ResolveEndpoint(route);
        string effectiveToken = string.IsNullOrWhiteSpace(token) ? Token : token;
        return Mode == LocalRpcEndpointMode.UnixSocketTemplate
            ? new UnixSocketRenderClientTransport(endpoint, effectiveToken, clientId)
            : new NamedPipeRenderClientTransport(endpoint, effectiveToken, clientId);
    }

    private string ResolveNamedPipeTemplate(string service)
    {
        if (string.Equals(service, "render", StringComparison.OrdinalIgnoreCase) && IsStandardRpcPipeTemplate(_template))
            return ReplaceServerPlaceholder(_template, "rendering");
        return ReplaceServerPlaceholder(_template, service);
    }

    private string ResolveUnixSocketTemplate(string service)
    {
        string resolved = Path.GetFullPath(ReplaceServerPlaceholder(_template, service), _baseDirectory);
        if (string.Equals(service, "render", StringComparison.OrdinalIgnoreCase) && !File.Exists(resolved))
        {
            string renderingCandidate = Path.GetFullPath(ReplaceServerPlaceholder(_template, "rendering"), _baseDirectory);
            if (File.Exists(renderingCandidate))
                return renderingCandidate;
        }
        return resolved;
    }

    private static string ReplaceServerPlaceholder(string template, string service)
        => template.Replace(ServerPlaceholder, service, StringComparison.OrdinalIgnoreCase);

    private static bool IsStandardRpcPipeTemplate(string template)
    {
        if (!template.StartsWith(RenderProtocol.AdditionalPipePrefix, StringComparison.Ordinal))
            return false;
        string rest = template[RenderProtocol.AdditionalPipePrefix.Length..];
        if (rest.Length < 64 || !IsHex64(rest.AsSpan(0, 64)))
            return false;
        string suffix = rest[64..];
        return string.Equals(suffix, "-" + ServerPlaceholder + "_rpc", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryStripPipePrefix(string value, out string pipeName)
    {
        if (value.StartsWith(WindowsPipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            pipeName = value[WindowsPipePrefix.Length..];
            return true;
        }
        if (value.StartsWith(ForwardSlashPipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            pipeName = value[ForwardSlashPipePrefix.Length..];
            return true;
        }
        pipeName = string.Empty;
        return false;
    }

    private static bool LooksLikeSocketPath(string value)
        => value.Contains('/')
        || value.Contains('\\')
        || Path.IsPathRooted(value)
        || value.EndsWith(".sock", StringComparison.OrdinalIgnoreCase)
        || value.EndsWith(".socket", StringComparison.OrdinalIgnoreCase);

    private static bool TryExtractTokenMode(string value, out string token)
    {
        token = string.Empty;
        string candidate = TryStripPipePrefix(value, out var stripped) ? stripped : value;
        if (IsHex64(candidate.AsSpan()))
        {
            token = candidate;
            return true;
        }
        if (!candidate.StartsWith(RenderProtocol.AdditionalPipePrefix, StringComparison.Ordinal))
            return false;
        string rest = candidate[RenderProtocol.AdditionalPipePrefix.Length..];
        if (rest.EndsWith(RenderProtocol.EditingPipeSuffix, StringComparison.Ordinal))
            rest = rest[..^RenderProtocol.EditingPipeSuffix.Length];
        else if (rest.EndsWith(RenderProtocol.RenderingPipeSuffix, StringComparison.Ordinal))
            rest = rest[..^RenderProtocol.RenderingPipeSuffix.Length];
        if (!IsHex64(rest.AsSpan()))
            return false;
        token = rest;
        return true;
    }

    private static string? TryExtractStandardToken(string template)
    {
        int idx = template.IndexOf(RenderProtocol.AdditionalPipePrefix, StringComparison.Ordinal);
        if (idx < 0) return null;
        string rest = template[(idx + RenderProtocol.AdditionalPipePrefix.Length)..];
        if (rest.Length < 64 || !IsHex64(rest.AsSpan(0, 64)))
            return null;
        if (rest.Length > 64 && rest[64] is not ('-' or '_' or '.'))
            return null;
        return rest[..64];
    }

    private static bool IsHex64(ReadOnlySpan<char> span)
    {
        if (span.Length != 64) return false;
        foreach (char c in span)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    private static string BuildDisplayName(LocalRpcEndpointMode mode, string template)
    {
        if (mode == LocalRpcEndpointMode.UnixSocketTemplate)
        {
            string file = Path.GetFileName(template);
            return string.IsNullOrWhiteSpace(file) ? "Local RPC" : file;
        }
        return template.Length <= 48 ? template : template[..45] + "...";
    }

    private static Guid ComputeEndpointId(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16));
    }
}
#endif
