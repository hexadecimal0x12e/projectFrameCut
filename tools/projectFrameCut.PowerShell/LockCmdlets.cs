using System.Management.Automation;
using projectFrameCut.Editing;

namespace projectFrameCut.PowerShell;

public abstract class ProjectLockCmdlet : CancellableCmdlet
{
    [Parameter][ValidateRange(1, 3600)] public int TimeoutSeconds { get; set; } = 60;

    protected T Invoke<T>(Func<Connection, CancellationToken, T> action)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
        return action(Connection.CurrentConnection, timeout.Token);
    }

    protected void Invoke(Action<Connection, CancellationToken> action)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
        action(Connection.CurrentConnection, timeout.Token);
    }
}

[Cmdlet(VerbsCommon.Get, "ProjectSession")]
[OutputType(typeof(EditingSessionInfo))]
public sealed class GetProjectSessionCommand : ProjectLockCmdlet
{
    [Parameter] public SwitchParameter Current { get; set; }

    protected override void ProcessRecord()
    {
        try
        {
            if (Current)
            {
                WriteObject(Invoke((connection, token) => connection.GetSessionInfo(token)));
                return;
            }
            var response = Invoke((connection, token) => connection.ListSessions(token));
            foreach (var session in response.Sessions) WriteObject(session);
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.New, "ProjectSession", SupportsShouldProcess = true)]
[OutputType(typeof(CreateEditingSessionResponse))]
public sealed class NewProjectSessionCommand : ProjectLockCmdlet
{
    [Parameter] public EditingSessionRole Role { get; set; } = EditingSessionRole.Slave;
    [Parameter] public string DisplayName { get; set; } = string.Empty;
    [Parameter] public Guid UserId { get; set; }
    [Parameter] public SwitchParameter CreatePipe { get; set; }
    [Parameter] public string[] AdditionalSids { get; set; } = [];

    protected override void ProcessRecord()
    {
        try
        {
            if (!ShouldProcess($"Project session ({Role})", "Create derived editing session")) return;
            var response = Invoke((connection, token) => connection.CreateEditingSession(new CreateEditingSessionRequest
            {
                Role = Role,
                DisplayName = DisplayName,
                UserId = UserId,
                CreatePipe = CreatePipe.IsPresent,
                AdditionalSids = AdditionalSids.ToList(),
            }, token));
            WriteObject(response);
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.New, "ProjectSessionPipe", SupportsShouldProcess = true)]
[OutputType(typeof(CreateEditingSessionResponse))]
public sealed class NewProjectSessionPipeCommand : ProjectLockCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    public Guid SessionId { get; set; }
    [Parameter] public string[] AdditionalSids { get; set; } = [];

    protected override void ProcessRecord()
    {
        try
        {
            if (!ShouldProcess($"Editing session {SessionId}", "Create RPC pipe for existing session")) return;
            WriteObject(Invoke((connection, token) => connection.CreateSessionPipe(SessionId, AdditionalSids, token)));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.Remove, "ProjectSession", SupportsShouldProcess = true)]
public sealed class RemoveProjectSessionCommand : ProjectLockCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    public Guid SessionId { get; set; }
    [Parameter] public SwitchParameter CommitDirty { get; set; }
    [Parameter] public string ChangeReason { get; set; } = string.Empty;

    protected override void ProcessRecord()
    {
        try
        {
            if (!ShouldProcess($"Editing session {SessionId}", CommitDirty ? "Revoke session and commit dirty clip locks" : "Revoke session and rollback dirty clip locks")) return;
            Invoke((connection, token) => connection.RevokeEditingSession(new RevokeEditingSessionRequest
            {
                SessionId = SessionId,
                CommitDirty = CommitDirty.IsPresent,
                Change = string.IsNullOrWhiteSpace(ChangeReason) ? null : new EditingChange { ChangeReason = ChangeReason.Trim() },
            }, token));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.Get, "ProjectClipLock")]
[OutputType(typeof(ClipLockInfo))]
public sealed class GetProjectClipLockCommand : ProjectLockCmdlet
{
    [Parameter(Position = 0)] public Guid[] ClipId { get; set; } = [];

    protected override void ProcessRecord()
    {
        try
        {
            var response = Invoke((connection, token) => connection.GetClipLocks(token));
            var filter = ClipId.Length == 0 ? null : ClipId.ToHashSet();
            foreach (var item in response.Locks)
                if (filter is null || filter.Contains(item.ClipId))
                    WriteObject(item);
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.Lock, "ProjectClip", SupportsShouldProcess = true)]
[OutputType(typeof(ClipLockMutationResponse))]
public sealed class LockProjectClipCommand : ProjectLockCmdlet
{
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)]
    public Guid[] ClipId { get; set; } = [];
    [Parameter] public string Reason { get; set; } = string.Empty;
    [Parameter] public Guid OnBehalfOfSessionId { get; set; }

    protected override void ProcessRecord()
    {
        try
        {
            if (!ShouldProcess($"{ClipId.Length} clip(s)", "Acquire clip lock")) return;
            WriteObject(Invoke((connection, token) => connection.AcquireClipLocks(new AcquireClipLocksRequest
            {
                ClipIds = ClipId.ToList(),
                Reason = Reason,
                OnBehalfOfSessionId = OnBehalfOfSessionId,
            }, token)));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.Unlock, "ProjectClip", SupportsShouldProcess = true)]
[OutputType(typeof(ClipLockMutationResponse))]
public sealed class UnlockProjectClipCommand : ProjectLockCmdlet
{
    [Parameter(Position = 0, ValueFromPipelineByPropertyName = true)]
    public Guid[] ClipId { get; set; } = [];
    [Parameter] public SwitchParameter Force { get; set; }
    [Parameter] public SwitchParameter Rollback { get; set; }
    [Parameter] public SwitchParameter ReplayHistory { get; set; }
    [Parameter] public string ChangeReason { get; set; } = string.Empty;
    [Parameter] public Guid OnBehalfOfSessionId { get; set; }

    protected override void ProcessRecord()
    {
        try
        {
            var target = ClipId.Length == 0 ? "All held clip locks" : $"{ClipId.Length} clip(s)";
            var action = Rollback ? "Unlock and rollback dirty changes"
                : ReplayHistory ? "Unlock and replay Slave history onto Main"
                : "Unlock and commit dirty changes in one snapshot";
            if (!ShouldProcess(target, action)) return;
            WriteObject(Invoke((connection, token) => connection.ReleaseClipLocks(new ReleaseClipLocksRequest
            {
                ClipIds = ClipId.ToList(),
                Force = Force.IsPresent,
                Rollback = Rollback.IsPresent,
                ReplayHistory = ReplayHistory.IsPresent,
                Change = string.IsNullOrWhiteSpace(ChangeReason) ? null : new EditingChange { ChangeReason = ChangeReason.Trim() },
                OnBehalfOfSessionId = OnBehalfOfSessionId,
            }, token)));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsCommon.Set, "ProjectShadowEdit", SupportsShouldProcess = true)]
[OutputType(typeof(SlaveProfileStateResponse))]
public sealed class SetProjectShadowEditCommand : ProjectLockCmdlet
{
    [Parameter(Position = 0)] public bool Enabled { get; set; } = true;
    [Parameter] public string Reason { get; set; } = string.Empty;
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid OnBehalfOfSessionId { get; set; }

    protected override void ProcessRecord()
    {
        try
        {
            var action = Enabled ? "Enable shadow editing on Slave profile" : "Disable shadow editing on Slave profile";
            if (!ShouldProcess("Slave profile", action)) return;
            WriteObject(Invoke((connection, token) => connection.AcquireShadowEdit(new AcquireShadowEditRequest
            {
                Enable = Enabled,
                Reason = Reason,
                OnBehalfOfSessionId = OnBehalfOfSessionId,
            }, token)));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsData.Sync, "ProjectSlaveProfile", SupportsShouldProcess = true)]
[OutputType(typeof(EditingProjectState))]
public sealed class SyncProjectSlaveProfileCommand : ProjectLockCmdlet
{
    [Parameter] public bool PreserveLockedClips { get; set; } = true;
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid OnBehalfOfSessionId { get; set; }

    protected override void ProcessRecord()
    {
        try
        {
            if (!ShouldProcess("Slave profile", "Refresh Slave profile from Main state and discard shadow edits")) return;
            WriteObject(Invoke((connection, token) => connection.SyncSlaveProfile(new SyncSlaveProfileRequest
            {
                PreserveLockedClips = PreserveLockedClips,
                OnBehalfOfSessionId = OnBehalfOfSessionId,
            }, token)));
        }
        catch (Exception ex) { Fail(ex); }
    }
}
