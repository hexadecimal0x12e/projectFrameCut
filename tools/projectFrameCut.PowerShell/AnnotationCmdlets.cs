using System.Management.Automation;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

[Cmdlet("Get", "ProjectAnnotation")]
public sealed class GetProjectAnnotationCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetAnnotation;
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? Id { get; set; }
    [Parameter] public int? TrackId { get; set; }
    [Parameter] public uint? Frame { get; set; }
}

[Cmdlet("Add", "ProjectAnnotation", SupportsShouldProcess = true)]
public sealed class AddProjectAnnotationCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.AddAnnotation;
    [Parameter(Mandatory = true)][ValidateNotNullOrWhiteSpace] public string Text { get; set; } = "";
    [Parameter(Mandatory = true)][ValidateRange(0, int.MaxValue)] public int TrackId { get; set; }
    [Parameter(Mandatory = true)] public uint Frame { get; set; }
    [Parameter] public string? Color { get; set; }
}

[Cmdlet("Set", "ProjectAnnotation", SupportsShouldProcess = true)]
public sealed class SetProjectAnnotationCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.SetAnnotation;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid Id { get; set; }
    [Parameter] public string? Text { get; set; }
    [Parameter][ValidateRange(0, int.MaxValue)] public int? TrackId { get; set; }
    [Parameter] public uint? Frame { get; set; }
    [Parameter] public string? Color { get; set; }
}

[Cmdlet("Remove", "ProjectAnnotation", SupportsShouldProcess = true)]
public sealed class RemoveProjectAnnotationCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.RemoveAnnotation;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid Id { get; set; }
}
