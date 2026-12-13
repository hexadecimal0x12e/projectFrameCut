using System.Management.Automation;
#if !HEADLESS

namespace projectFrameCut.PowerShell;

[Cmdlet(VerbsCommon.Get, "ProjectDaemon")]
[OutputType(typeof(ProjectDaemonInfo))]
public sealed class GetProjectDaemonCommand : CancellableCmdlet
{
    [Parameter] public string PjfcExecutablePath { get; set; } = "pjfc";
    [Parameter][ValidateRange(5, 300)] public int TimeoutSeconds { get; set; } = 30;

    protected override void ProcessRecord()
    {
        try
        {
            Cancellation.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
            WriteObject(DaemonConnector.GetStatus(PjfcExecutablePath, Cancellation.Token));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsLifecycle.Start, "ProjectDaemon")]
[OutputType(typeof(ProjectDaemonInfo))]
public sealed class StartProjectDaemonCommand : CancellableCmdlet
{
    [Parameter] public string PjfcExecutablePath { get; set; } = "pjfc";
    [Parameter][ValidateRange(5, 300)] public int TimeoutSeconds { get; set; } = 30;

    protected override void ProcessRecord()
    {
        try
        {
            Cancellation.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
            WriteObject(DaemonConnector.Start(PjfcExecutablePath, Cancellation.Token));
        }
        catch (Exception ex) { Fail(ex); }
    }
}

[Cmdlet(VerbsLifecycle.Stop, "ProjectDaemon")]
public sealed class StopProjectDaemonCommand : CancellableCmdlet
{
    [Parameter] public string PjfcExecutablePath { get; set; } = "pjfc";
    [Parameter][ValidateRange(1, 120)] public int TimeoutSeconds { get; set; } = 10;
    [Parameter] public SwitchParameter PassThru { get; set; }

    protected override void ProcessRecord()
    {
        try
        {
            Cancellation.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
            bool stopped = DaemonConnector.Shutdown(PjfcExecutablePath, TimeoutSeconds, Cancellation.Token);
            if (stopped) WriteVerbose("Stopped the local project daemon.");
            else WriteVerbose("The local project daemon is not running.");
            if (PassThru) WriteObject(new PSObject(new { Stopped = stopped }));
        }
        catch (Exception ex) { Fail(ex); }
    }
}
#endif
