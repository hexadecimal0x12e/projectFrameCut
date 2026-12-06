using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Render.RPCProtocol;

public sealed class EditingStateClient(EditingClient client, bool ownsClient = true) : IAsyncDisposable
{
    private RenderProjectStateResponse? _lastState;

    public EditingClient Client => client;

    public async ValueTask<RenderProjectStateResponse> GetStateAsync(OpenProjectRequest request, CancellationToken ct)
    {
        var previous = _lastState;
        var current = await client.GetRenderProjectStateAsync(new()
        {
            ProjectRoot = request.ProjectRoot, SessionId = request.EditingSessionId, MinimumRevision = request.EditingRevision,
            KnownRevision = previous is not null && previous.SessionId == request.EditingSessionId ? previous.Revision : 0
        }, ct).ConfigureAwait(false);
        if (previous is not null && previous.SessionId == current.SessionId && previous.Revision == current.Revision
            && string.IsNullOrEmpty(current.TimelineJson))
            return previous;
        return _lastState = current;
    }

    public ValueTask<ProjectHistory> GetHistoryAsync(CancellationToken ct) => client.GetProjectHistoryAsync(ct);

    public ValueTask DisposeAsync() => ownsClient ? client.DisposeAsync() : ValueTask.CompletedTask;
}
