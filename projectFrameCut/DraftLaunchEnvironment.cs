namespace projectFrameCut;

/// <summary>Per-launch DraftPage environment overrides chosen from the home page advanced launch overlay.</summary>
internal sealed record DraftLaunchEnvironment
{
    public bool UseDaemon { get; init; } = true;
    public bool UseIndependentEditingService { get; init; } = true;
    public bool UseExternalBackend { get; init; } = true;
    public bool LoadProjectPlugins { get; init; } = true;
    public bool ShowBackendConsole { get; init; }
    public bool UseDynamicPreview { get; init; } = true;
    public bool UseLightweightDynamicPreviewHost { get; init; } = true;
}
