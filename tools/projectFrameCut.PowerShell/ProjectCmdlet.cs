using System.Collections;
using System.Management.Automation;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

public abstract class ProjectCmdlet : CancellableCmdlet
{
    protected abstract GuiProjectOperation Operation { get; }
    protected virtual bool IsWrite => false;
    protected virtual bool ReturnResult => true;
    protected virtual string? RequiredClipType => null;
    [Parameter][ValidateRange(1, 3600)] public int TimeoutSeconds { get; set; } = 60;

    protected override void ProcessRecord()
    {
        try
        {
            var connection = Connection.CurrentConnection;
            if (IsWrite && !ShouldProcess($"Project session {connection.EditingSessionId}", MyInvocation.MyCommand.Name)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds + 30));
            var parameters = BuildParameters();
            if (RequiredClipType is not null) parameters["RequiredClipType"] = RequiredClipType;
            var changeReason = this is ProjectWriteCmdlet { ChangeReason: { } reason } ? reason : null;
            var session = new ProjectSession(connection, timeout.Token, MyInvocation.MyCommand.Name, IsWrite,
                IsWrite ? null : percent => WriteProgress(new ProgressRecord(0, MyInvocation.MyCommand.Name, $"{percent}%")
                {
                    PercentComplete = Math.Clamp(percent, 0, 100),
                }));
            var result = session.Execute(Operation, parameters, IsWrite, changeReason);
            if (!ReturnResult) return;
            Emit(result);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private JsonObject BuildParameters()
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in MyInvocation.BoundParameters)
        {
            if (key is "PassThru" or "ChangeReason" or "WhatIf" or "Confirm" or "Verbose" or "Debug" or "ErrorAction"
                or "WarningAction" or "InformationAction" or "ProgressAction" or "ErrorVariable" or "WarningVariable" or "InformationVariable"
                or "OutVariable" or "OutBuffer" or "PipelineVariable")
                continue;
            values[key] = key is "FilePath" or "CoverFilePath" or "OutputDirectory"
                ? GetUnresolvedProviderPathFromPSPath((string)value)
                : Normalize(value);
        }
        values["TimeoutSeconds"] = TimeoutSeconds;
        return JsonSerializer.SerializeToNode(values, ProjectDocument.Options) as JsonObject ?? new JsonObject();
    }

    private static object? Normalize(object? value) => value switch
    {
        PSObject p => Normalize(p.BaseObject),
        SwitchParameter s => s.IsPresent,
        IDictionary d => d.Cast<DictionaryEntry>().ToDictionary(x => x.Key.ToString()!, x => Normalize(x.Value)),
        string or null => value,
        IEnumerable items => items.Cast<object?>().Select(Normalize).ToArray(),
        _ => value,
    };

    private void Emit(object? result)
    {
        switch (result)
        {
            case null:
                return;
            case object?[] array:
                foreach (var item in array) WriteObject(item);
                return;
            case Array array:
                foreach (var item in array) WriteObject(item);
                return;
            default:
                WriteObject(result);
                return;
        }
    }
}

public abstract class ProjectWriteCmdlet : ProjectCmdlet
{
    [Parameter] public SwitchParameter PassThru { get; set; }
    [Parameter][ValidateLength(1, 512)] public virtual string? ChangeReason { get; set; }
    protected override bool IsWrite => true;
    protected override bool ReturnResult => PassThru;
}
