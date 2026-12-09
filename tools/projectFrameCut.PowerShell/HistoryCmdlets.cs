using System.Management.Automation;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

public abstract class ProjectHistoryCmdlet : CancellableCmdlet
{
    [Parameter][ValidateRange(1, 3600)] public int TimeoutSeconds { get; set; } = 60;

    protected T Invoke<T>(Func<Connection, CancellationToken, T> action)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
        return action(Connection.CurrentConnection, timeout.Token);
    }
}

[Cmdlet(VerbsCommon.Get, "ProjectHistory")]
[OutputType(typeof(ProjectHistory))]
public sealed class GetProjectHistoryCommand : ProjectHistoryCmdlet
{
    protected override void ProcessRecord()
    {
        try { WriteObject(Invoke((connection, token) => connection.GetHistory(token))); }
        catch (Exception ex) { Fail(ex); }
    }
}

public abstract class ProjectHistoryWriteCmdlet : ProjectHistoryCmdlet
{
    [Parameter] public SwitchParameter PassThru { get; set; }
    protected abstract string Action { get; }
    protected virtual string Target => $"Project session {Connection.CurrentConnection.EditingSessionId}";
    protected abstract EditingOperation Operation { get; }
    protected virtual Guid SnapshotIdValue => Guid.Empty;

    protected override void ProcessRecord()
    {
        try
        {
            if (!ShouldProcess(Target, Action)) return;
            var state = Invoke((connection, token) => connection.Navigate(Operation, SnapshotIdValue, token));
            var history = Invoke((connection, token) => connection.GetHistory(token));
            if (PassThru)
                WriteObject(new
                {
                    CurrentSnapshotId = state.SnapshotId,
                    CanUndo = history.State.CanUndo,
                    CanRedo = history.State.CanRedo,
                });
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.Undo, "ProjectHistory", SupportsShouldProcess = true)]
public sealed class UndoProjectHistoryCommand : ProjectHistoryWriteCmdlet
{
    protected override string Action => "Undo project history";
    protected override EditingOperation Operation => EditingOperation.Undo;
}

[Cmdlet(VerbsCommon.Redo, "ProjectHistory", SupportsShouldProcess = true)]
public sealed class RedoProjectHistoryCommand : ProjectHistoryWriteCmdlet
{
    protected override string Action => "Redo project history";
    protected override EditingOperation Operation => EditingOperation.Redo;
}

[Cmdlet(VerbsData.Restore, "ProjectHistory", SupportsShouldProcess = true)]
public sealed class RestoreProjectHistoryCommand : ProjectHistoryWriteCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    public Guid SnapshotId { get; set; }
    protected override string Action => "Restore project history snapshot";
    protected override string Target => $"Project history snapshot {SnapshotId}";
    protected override EditingOperation Operation => EditingOperation.RestoreSnapshot;
    protected override Guid SnapshotIdValue => SnapshotId;
}
