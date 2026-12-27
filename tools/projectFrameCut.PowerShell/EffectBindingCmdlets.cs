using System.Collections;
using System.Management.Automation;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

[Cmdlet("Get", "ProjectClipEffectGraph")]
public sealed class GetProjectClipEffectGraphCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetClipEffectGraph;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter] public SwitchParameter AsMermaid { get; set; }
}

[Cmdlet("Get", "ProjectClipEffectBinding")]
public sealed class GetProjectClipEffectBindingCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetClipEffectBinding;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? ProviderId { get; set; }
    [Parameter] public string? FieldId { get; set; }
}

[Cmdlet("Get", "ProjectClipEffectBindingSource")]
public sealed class GetProjectClipEffectBindingSourceCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetClipEffectBindingSource;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? ProviderId { get; set; }
    [Parameter] public string? FieldId { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance")] public string? Stage { get; set; }
}

[Cmdlet("Set", "ProjectClipEffectBinding", SupportsShouldProcess = true, DefaultParameterSetName = "Source")]
public sealed class SetProjectClipEffectBindingCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.SetClipEffectBinding;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? ProviderId { get; set; }
    [Parameter(Mandatory = true)][ValidateNotNullOrEmpty] public string FieldId { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "Source")][ValidateNotNullOrEmpty] public string SourceId { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "Provider")] public Guid SourceProviderId { get; set; }
    [Parameter(ParameterSetName = "Provider")][ValidateNotNullOrEmpty] public string? SourceOutputFieldId { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "Input")] public SwitchParameter ClipInput { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "BuiltIn")][ValidateSet("Frame", "Progress")] public string? BuiltIn { get; set; }
}

[Cmdlet("Remove", "ProjectClipEffectBinding", SupportsShouldProcess = true)]
public sealed class RemoveProjectClipEffectBindingCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.RemoveClipEffectBinding;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? ProviderId { get; set; }
    [Parameter(Mandatory = true)][ValidateNotNullOrEmpty] public string FieldId { get; set; } = "";
}

[Cmdlet("Clear", "ProjectClipEffectBinding", SupportsShouldProcess = true)]
public sealed class ClearProjectClipEffectBindingCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.ClearClipEffectBinding;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? ProviderId { get; set; }
    [Parameter] public string? OutputFieldId { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance")] public string? Stage { get; set; }
}

[Cmdlet("Copy", "ProjectClipEffectStage", SupportsShouldProcess = true)]
public sealed class CopyProjectClipEffectStageCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.CopyClipEffectStage;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true)] public Guid TargetClipId { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance", "Parameters")] public string Stage { get; set; } = "Render";
}

[Cmdlet("Set", "ProjectClipEffectOutput", SupportsShouldProcess = true)]
public sealed class SetProjectClipEffectOutputCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.SetClipEffectOutput;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? ProviderId { get; set; }
    [Parameter] public string? OutputFieldId { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance")] public string? Stage { get; set; }
}

[Cmdlet("Get", "ProjectClipArgument")]
public class GetProjectClipArgumentCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetClipArgument;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter] public string? FieldId { get; set; }
}

[Cmdlet("Set", "ProjectClipArgument", SupportsShouldProcess = true)]
public class SetProjectClipArgumentCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.SetClipArgument;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter] public Hashtable? Fields { get; set; }
    [Parameter] public SwitchParameter ResetToDefaults { get; set; }
}

[Cmdlet("Get", "ProjectClipValueEndpoint")]
public sealed class GetProjectClipValueEndpointCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetClipValueEndpoint;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? EndpointId { get; set; }
    [Parameter] public SwitchParameter Available { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance")] public string? Stage { get; set; }
}

[Cmdlet("Add", "ProjectClipValueEndpoint", SupportsShouldProcess = true, DefaultParameterSetName = "Output")]
public sealed class AddProjectClipValueEndpointCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.AddClipValueEndpoint;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter] public string? Name { get; set; }
    [Parameter(ParameterSetName = "Output")][ValidateSet("Numeric", "Integer", "UnsignedInteger", "Long", "UnsignedLong", "Boolean", "String", "Color", "Size", "Position", "SizeAndPosition", "IPicture", "VectorPicture")] public string? ValueType { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "Input")] public Guid SourceClipId { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "Input")] public Guid SourceEndpointId { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance")] public string? Stage { get; set; }
}

[Cmdlet("Set", "ProjectClipValueEndpoint", SupportsShouldProcess = true)]
public sealed class SetProjectClipValueEndpointCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.SetClipValueEndpoint;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid EndpointId { get; set; }
    [Parameter] public string? Name { get; set; }
    [Parameter] public bool? Enabled { get; set; }
    [Parameter][ValidateSet("Numeric", "Integer", "UnsignedInteger", "Long", "UnsignedLong", "Boolean", "String", "Color", "Size", "Position", "SizeAndPosition", "IPicture", "VectorPicture")] public string? ValueType { get; set; }
    [Parameter] public Guid? SourceClipId { get; set; }
    [Parameter] public Guid? SourceEndpointId { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance")] public string? Stage { get; set; }
}

[Cmdlet("Remove", "ProjectClipValueEndpoint", SupportsShouldProcess = true)]
public sealed class RemoveProjectClipValueEndpointCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.RemoveClipValueEndpoint;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid EndpointId { get; set; }
}

[Cmdlet("Get", "ProjectClipEffectGroup")]
public sealed class GetProjectClipEffectGroupCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetClipEffectGroup;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(ValueFromPipelineByPropertyName = true)] public Guid? GroupId { get; set; }
}

[Cmdlet("Add", "ProjectClipEffectGroup", SupportsShouldProcess = true)]
public sealed class AddProjectClipEffectGroupCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.AddClipEffectGroup;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true)][ValidateNotNullOrEmpty] public string Name { get; set; } = "";
    [Parameter] public Guid[]? ProviderIds { get; set; }
    [Parameter] public Guid[]? ChildGroupIds { get; set; }
    [Parameter] public Hashtable[]? Ports { get; set; }
    [Parameter] public bool? Collapsed { get; set; }
    [Parameter] public double? X { get; set; }
    [Parameter] public double? Y { get; set; }
}

[Cmdlet("Set", "ProjectClipEffectGroup", SupportsShouldProcess = true)]
public sealed class SetProjectClipEffectGroupCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.SetClipEffectGroup;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid GroupId { get; set; }
    [Parameter][ValidateNotNullOrEmpty] public string? Name { get; set; }
    [Parameter] public Hashtable[]? Ports { get; set; }
    [Parameter] public bool? Collapsed { get; set; }
    [Parameter] public double? X { get; set; }
    [Parameter] public double? Y { get; set; }
}

[Cmdlet("Remove", "ProjectClipEffectGroup", SupportsShouldProcess = true)]
public sealed class RemoveProjectClipEffectGroupCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.RemoveClipEffectGroup;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid GroupId { get; set; }
    [Parameter] public SwitchParameter RemoveProviders { get; set; }
}

[Cmdlet("Export", "ProjectClipEffectGroup")]
public sealed class ExportProjectClipEffectGroupCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetClipEffectGroupTemplate;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid GroupId { get; set; }
}

[Cmdlet("Import", "ProjectClipEffectGroup", SupportsShouldProcess = true, DefaultParameterSetName = "Mermaid")]
public sealed class ImportProjectClipEffectGroupCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.ImportClipEffectGroup;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "Mermaid")][ValidateNotNullOrEmpty] public string TemplateMermaid { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "Library")][ValidatePattern("^[a-fA-F0-9]{64}$")] public string Hash { get; set; } = "";
    [Parameter] public double? X { get; set; }
    [Parameter] public double? Y { get; set; }
}

[Cmdlet("Get", "ProjectEffectGroupTemplate")]
public sealed class GetProjectEffectGroupTemplateCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.GetEffectGroupTemplate;
    [Parameter][ValidatePattern("^[a-fA-F0-9]{64}$")] public string? Hash { get; set; }
}

[Cmdlet("Save", "ProjectClipEffectGroup", SupportsShouldProcess = true)]
public sealed class SaveProjectClipEffectGroupCommand : ProjectWriteCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.SaveClipEffectGroup;
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ValueFromPipelineByPropertyName = true)] public Guid GroupId { get; set; }
    [Parameter][ValidatePattern("^[a-fA-F0-9]{64}$")] public string? ReplaceHash { get; set; }
}

[Cmdlet(VerbsLifecycle.Invoke, "ProjectEffectTryout", DefaultParameterSetName = "ByType")]
public sealed class InvokeProjectEffectTryoutCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.InvokeEffectTryout;
    [Parameter(Mandatory = true, Position = 0, ParameterSetName = "ByType")][ValidateNotNullOrEmpty] public string TypeName { get; set; } = "";
    [Parameter(Mandatory = true, ParameterSetName = "ByProvider", ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter(Mandatory = true, ParameterSetName = "ByProvider", ValueFromPipelineByPropertyName = true)] public Guid ProviderId { get; set; }
    [Parameter] public Hashtable? Inputs { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance", "Parameters")] public string? Stage { get; set; }
    [Parameter] public string? ImplementType { get; set; }
    [Parameter] public uint FrameIndex { get; set; }
    [Parameter] public float Progress { get; set; } = 0.5f;
    [Parameter][ValidateRange(1, 16384)] public int? WidthPixels { get; set; }
    [Parameter][ValidateRange(1, 16384)] public int? HeightPixels { get; set; }
    [Parameter][ValidateRange(0, 16384)] public int? MaxPreviewDimension { get; set; }
    [Parameter] public string? OutputDirectory { get; set; }
    [Parameter] public SwitchParameter IncludePngBytes { get; set; }
}

[Cmdlet(VerbsLifecycle.Invoke, "ProjectEffectStepDebug")]
public sealed class InvokeProjectEffectStepDebugCommand : ProjectCmdlet
{
    protected override GuiProjectOperation Operation => GuiProjectOperation.InvokeEffectStepDebug;
    [Parameter(Mandatory = true, Position = 0, ValueFromPipelineByPropertyName = true)] public Guid ClipId { get; set; }
    [Parameter][ValidateSet("Render", "Composition", "Text", "VectorContent", "SourceReplacement", "SpeedVariance")] public string Stage { get; set; } = "Render";
    [Parameter] public uint FrameIndex { get; set; }
    [Parameter][ValidateRange(1, 16384)] public int? WidthPixels { get; set; }
    [Parameter][ValidateRange(1, 16384)] public int? HeightPixels { get; set; }
    [Parameter][ValidateRange(0, 16384)] public int? MaxPreviewDimension { get; set; }
    [Parameter] public string[]? BuiltInSources { get; set; }
    [Parameter] public string? OutputDirectory { get; set; }
    [Parameter] public SwitchParameter IncludePngBytes { get; set; }
    [Parameter] public SwitchParameter IncludeAudioBytes { get; set; }
}
