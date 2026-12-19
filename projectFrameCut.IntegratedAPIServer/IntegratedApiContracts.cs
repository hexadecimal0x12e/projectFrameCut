using System.Text.Json.Serialization;
using System.Security.Cryptography.X509Certificates;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Editing;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.IntegratedAPIServer;

public sealed class IntegratedApiServerOptions
{
    public string? AllowExternalSources { get; set; }
    public ProjectExternalSourceAuthorizer? ExternalSourceAuthorizer { get; init; }
    public required Uri ListenUri { get; init; }

    public string? RpcToken { get; init; }
    public ManagedProjectSessions? ProjectSessions { get; init; }
    public ProjectServerManifest? ServerManifest { get; init; }
    public string? UserDataRoot { get; init; }
    public IEffectEditingRuntime? EditingRuntime { get; init; }

    /// <summary>
    /// Project to load before a headless RPC server starts accepting requests.
    /// </summary>
    public string? ProjectRoot { get; init; }

    /// <summary>
    /// Optional global asset database used to resolve timeline references that
    /// are not stored in the project's own assets.json file.
    /// </summary>
    public string? GlobalAssetsDatabasePath { get; init; }

    public Action<string>? WarningSink { get; init; }

    /// <summary>
    /// Optional editing RPC dispatcher served at <c>/editing/rpc</c>. When null
    /// the server hosts its own in-process editing backend rooted at
    /// <see cref="ProjectRoot"/>.
    /// </summary>
    public IRpcDispatcher? EditingDispatcher { get; init; }

    /// <summary>Editing state source used by the render backend when the editing endpoint is proxied.</summary>
    public EditingStateClient? EditingState { get; init; }

    /// <summary>Optional application data root handed to the render backend.</summary>
    public string? DataRoot { get; init; }

    /// <summary>Optional certificate used by the lightweight HTTPS listener.</summary>
    public X509Certificate2? SslCertificate { get; init; }

    /// <summary>Optional PFX file used when <see cref="SslCertificate"/> is not supplied.</summary>
    public string? SslCertificateFile { get; init; }

    /// <summary>Password for <see cref="SslCertificateFile"/>.</summary>
    public string? SslCertificatePassword { get; init; }
}


internal sealed record HealthResponse(string Status, bool ProjectReady);

internal sealed record EchoResponse(string Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(EchoResponse))]
[JsonSerializable(typeof(ProjectServerManifest))]
internal sealed partial class IntegratedApiJsonContext : JsonSerializerContext;
