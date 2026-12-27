extern alias Editing;

using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Security.Cryptography;
using Editing::projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;

namespace projectFrameCut.PowerShell.Tests;

internal sealed class PowerShellTestSession : IDisposable
{
    private readonly Runspace _runspace;

    public PowerShellTestSession()
    {
        var manifestPath = Path.Combine(AppContext.BaseDirectory, "projectFrameCut.PowerShell.psd1");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("Module manifest was not found in test output directory.", manifestPath);

        var iss = InitialSessionState.CreateDefault2();
        iss.ImportPSModule([manifestPath]);
        _runspace = RunspaceFactory.CreateRunspace(iss);
        _runspace.Open();
    }

    public Collection<PSObject> Invoke(string script, IDictionary<string, object?>? variables = null)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        if (variables is not null)
        {
            foreach (var (name, value) in variables)
                _runspace.SessionStateProxy.SetVariable(name, value);
        }

        ps.AddScript(script);
        var results = ps.Invoke();
        if (ps.HadErrors)
        {
            var message = string.Join(Environment.NewLine, ps.Streams.Error.Select(static e => e.ToString()));
            throw new InvalidOperationException($"PowerShell script reported errors:{Environment.NewLine}{message}");
        }

        return results;
    }

    public Collection<ErrorRecord> InvokeExpectingErrors(string script, IDictionary<string, object?>? variables = null)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        if (variables is not null)
        {
            foreach (var (name, value) in variables)
                _runspace.SessionStateProxy.SetVariable(name, value);
        }

        ps.AddScript(script);
        ps.Invoke();
        return new Collection<ErrorRecord>(ps.Streams.Error.ToList());
    }

    public void Dispose()
    {
        _runspace.Dispose();
    }
}

internal sealed class TempProjectDirectory : IDisposable
{
    public string Path { get; }

    public TempProjectDirectory(string prefix = "pjfc-ps-test")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for temp directories in tests.
        }
    }
}

internal sealed class InProcessRpcProjectServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Task _editingTask;
    private readonly Task _renderingTask;
    private readonly EditingServerHost _editingHost;

    public string Token { get; }
    public string ProjectPath { get; }
    public string UserDataRoot { get; }

    private InProcessRpcProjectServer(
        CancellationTokenSource cts,
        string token,
        string projectPath,
        string userDataRoot,
        EditingServerHost editingHost,
        Task editingTask,
        Task renderingTask)
    {
        _cts = cts;
        Token = token;
        ProjectPath = projectPath;
        UserDataRoot = userDataRoot;
        _editingHost = editingHost;
        _editingTask = editingTask;
        _renderingTask = renderingTask;
    }

    public static async Task<InProcessRpcProjectServer> StartAsync(string projectPath, string userDataRoot)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var editingPipeName = RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.EditingPipeSuffix;
        var renderingPipeName = RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.RenderingPipeSuffix;

        var cts = new CancellationTokenSource();
        var editingHost = new EditingServerHost(projectPath, userDataRoot);
        await using (var owner = editingHost.ConnectGui("test-host-opener"))
        {
            await owner.OpenProjectAsync(new OpenEditingProjectRequest
            {
                ProjectRoot = projectPath,
            }).ConfigureAwait(false);
        }

        var editingTask = new NamedPipeRpcServer(editingHost.GuiDispatcher)
            .ListenAsync(editingPipeName, token, null, cts.Token);
        var renderingTask = new NamedPipeRpcServer(new MinimalRenderDispatcher())
            .ListenAsync(renderingPipeName, token, null, cts.Token);

        return new InProcessRpcProjectServer(
            cts, token, projectPath, userDataRoot, editingHost, editingTask, renderingTask);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _editingTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        try { await _renderingTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _cts.Dispose();
        await _editingHost.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class MinimalRenderDispatcher : IRpcDispatcher
    {
        public ValueTask<RenderResponseEnvelope> DispatchAsync(
            RenderRequestEnvelope request,
            CancellationToken cancellationToken = default)
        {
            if (request.Operation == RenderOperation.GetCapabilities)
            {
                return ValueTask.FromResult(new RenderResponseEnvelope
                {
                    RequestId = request.RequestId,
                    Payload = RenderRpcSerializer.Serialize(new RenderCapabilities()),
                });
            }

            return ValueTask.FromResult(new RenderResponseEnvelope
            {
                RequestId = request.RequestId,
                Error = new RemoteError
                {
                    Code = RenderErrorCode.Unsupported,
                    Message = $"Operation '{request.Operation}' is not implemented by MinimalRenderDispatcher.",
                },
            });
        }
    }
}
