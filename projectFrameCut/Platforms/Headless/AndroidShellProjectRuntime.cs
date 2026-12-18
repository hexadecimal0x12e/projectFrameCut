using projectFrameCut.Editing;
using projectFrameCut.Platforms.Android;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace projectFrameCut;

internal static class AndroidShellProjectRuntime
{
    internal static AndroidWorkerConnection? PluginHost { get; private set; }

    internal static async Task<int> RunAsync(AndroidWorkerRole role, AndroidProjectWorkerOptions options)
    {
        await using var pluginHost = options.PluginHost is { } endpoint
            ? await AndroidWorkerConnection.ConnectAsync(endpoint).ConfigureAwait(false)
            : null;
        PluginHost = pluginHost;
        var args = new[]
        {
            role == AndroidWorkerRole.Export ? "render" : "editing_server",
            $"--dataRoot={options.DataRoot}", $"--userDataRoot={options.UserDataRoot}", $"--locale={options.Locale}",
        };
        ProjectCachePaths.Configure(options.CacheRoot, options.UserDataRoot);
        MauiProgram.InitializeHeadless(args);
        PluginPackageSecurityService.AndroidWorkerApprovedManifests = new(options.ApprovedPluginManifests ?? [], StringComparer.Ordinal);
        PluginPackageSecurityService.AndroidWorkerDevelopmentRoots = options.DevelopmentRoots ?? [];
        if (role == AndroidWorkerRole.Export)
        {
            if (!FFmpeg.AutoGen.ffmpeg.Ready)
                throw new DllNotFoundException("FFmpeg libraries are unavailable for this Android worker ABI.");
            try
            {
                return CLIProgram.CLIMain([.. args, .. (options.RenderArguments ?? []),
                    $"--rpcLoopbackReadyFile={AndroidWorkerProtocol.GetPortPath(options.SessionRoot, "gui")}", $"--rpcToken={options.Token}"]);
            }
            finally { PluginManager.ForceUnloadAll(); }
        }

        CLIProgram.InitializeCliLocalization(args);
        CLIProgram.InitializeRenderRuntime(options.DataRoot);
        void Publish(string name, int port)
        {
            var path = AndroidWorkerProtocol.GetPortPath(options.SessionRoot, name);
            File.WriteAllText(path + ".tmp", port.ToString(CultureInfo.InvariantCulture));
            File.Move(path + ".tmp", path, overwrite: true);
        }

        if (role == AndroidWorkerRole.Editing)
        {
            await using var host = new EditingServerHost(options.ProjectRoot, options.UserDataRoot, EditingEffectRuntime.Instance);
            using var lifetime = new CancellationTokenSource();
            var gui = new UnixSocketRenderServer(host.GuiDispatcher)
                .RunLoopbackAsync(options.Token, port => Publish("gui", port), lifetime.Token);
            var render = new UnixSocketRenderServer(host.GuiDispatcher)
                .RunLoopbackAsync(options.EditingToken ?? throw new InvalidDataException("Missing editing render token."),
                    port => Publish("render", port), lifetime.Token);
            try { await (await Task.WhenAny(gui, render).ConfigureAwait(false)).ConfigureAwait(false); }
            finally
            {
                lifetime.Cancel();
                try { await Task.WhenAll(gui, render).ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            }
            return 0;
        }

        if (role != AndroidWorkerRole.Rendering) throw new ArgumentOutOfRangeException(nameof(role));
        await using var editing = options.EditingPort is int editingPort
            ? new EditingStateClient(EditingClient.Connect(new(string.Empty, options.EditingToken!) { LoopbackPort = editingPort }, "projectFrameCut-render"))
            : null;
        using var audioListener = new TcpListener(IPAddress.Loopback, 0);
        audioListener.Start();
        Publish(AndroidPreviewAudioProtocol.PortName, ((IPEndPoint)audioListener.LocalEndpoint).Port);
        await using var backend = new RenderBackendService(stateRoot: options.PrivateRender ? null : options.DataRoot,
            previewAudioSinkFactory: new AndroidShellPreviewAudioSinkFactory(audioListener, options.Token), editing: editing);
        await new UnixSocketRenderServer(backend).RunLoopbackAsync(options.Token, port => Publish("gui", port)).ConfigureAwait(false);
        return 0;
    }
}
