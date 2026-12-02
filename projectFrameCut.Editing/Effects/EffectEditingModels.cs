using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Editing;

/// <summary>The editing operations supported by the effect panel RPC surface.</summary>
public enum EffectEditKind
{
    AddProvider = 1,
    RemoveProvider = 2,
    SetEnabled = 3,
    SetName = 4,
    SetInputAnchor = 5,
    SetOutputAnchor = 6,
    SetFieldValue = 7,
    SetContinuousRange = 8
}

/// <summary>A single validated parameter edit applied by the editing backend.</summary>
public sealed class EffectEditAction
{
    public EffectEditKind Kind { get; set; }
    public Guid ProviderId { get; set; }
    public string? TypeName { get; set; }
    public string? Name { get; set; }
    public bool? Enabled { get; set; }
    public string? SourceId { get; set; }
    public string? OutputId { get; set; }
    public Guid? OutputProviderId { get; set; }
    public string? FieldId { get; set; }
    public string? ValueJson { get; set; }
    public bool? Scoped { get; set; }
    public int? Start { get; set; }
    public int? End { get; set; }
}

/// <summary>Serialized snapshot used by the frontend to render the effect panel.</summary>
public sealed class EffectPanelSnapshot
{
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public bool Available { get; set; }
    public string? UnavailableReason { get; set; }
    public string Stage { get; set; } = "";
    public string ClipType { get; set; } = "";
    public string ProvidersJson { get; set; } = "";
    public List<EffectPanelProvider> Providers { get; set; } = [];
    public List<EffectPanelProviderType> AddableProviderTypes { get; set; } = [];
    public List<EffectPanelDiagnostic> Diagnostics { get; set; } = [];
}

public sealed class EffectPanelProvider
{
    public Guid Id { get; set; }
    public string TypeName { get; set; } = "";
    public string FromPlugin { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public string TypeOfEffect { get; set; } = "";
    public string Target { get; set; } = "";
    public bool IsKeyFramed { get; set; }
    public bool IsPlaceholder { get; set; }
    public bool IsTransform { get; set; }
    public bool IsSpeedVariance { get; set; }
    public bool IsMixture { get; set; }
    public bool IsSourceReplacement { get; set; }
    public bool CanRemove { get; set; }
    public bool HasMainInputAnchor { get; set; }
    public bool HasMainPictureInput { get; set; }
    public string SerializedProviderJson { get; set; } = "";
    public string CurrentInputSource { get; set; } = "";
    public string? CurrentInputDisplay { get; set; }
    public List<EffectPanelField> Fields { get; set; } = [];
    public List<EffectPanelPortOption> InputOptions { get; set; } = [];
    public List<EffectPanelOutput> Outputs { get; set; } = [];
    public List<EffectPanelDiagnostic> Diagnostics { get; set; } = [];
    public EffectPanelContinuousRange? ContinuousRange { get; set; }
}

public sealed class EffectPanelField
{
    public string Id { get; set; } = "";
    public string FieldType { get; set; } = "";
    public string BaseType { get; set; } = "";
    public bool IsDynamic { get; set; }
    public bool IsContent { get; set; }
    public bool CannotBeDynamic { get; set; }
    public string? Value { get; set; }
    public string DefaultValue { get; set; } = "";
    public string MinValue { get; set; } = "";
    public string MaxValue { get; set; } = "";
    public string[]? PresetOptions { get; set; }
    public string? Remarks { get; set; }
    public string? TypeContractId { get; set; }
}

public sealed class EffectPanelPortOption
{
    public string SourceId { get; set; } = "";
    public string Kind { get; set; } = "";
    public Guid? ProviderId { get; set; }
    public string? OutputId { get; set; }
    public string? ProviderName { get; set; }
    public bool IsCurrent { get; set; }
}

public sealed class EffectPanelOutput
{
    public string OutputId { get; set; } = "";
    public string FieldType { get; set; } = "";
    public bool IsContent { get; set; }
    public bool IsFinal { get; set; }
    public List<EffectPanelOutputTarget> Targets { get; set; } = [];
}

public sealed class EffectPanelOutputTarget
{
    public Guid ConsumerProviderId { get; set; }
    public string? ConsumerName { get; set; }
    public string? FieldId { get; set; }
    public string? OutputId { get; set; }
    public bool IsInputAnchor { get; set; }
}

public sealed class EffectPanelDiagnostic
{
    public string? FieldId { get; set; }
    public Guid? ProviderId { get; set; }
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class EffectPanelProviderType
{
    public string TypeName { get; set; } = "";
    public string FromPlugin { get; set; } = "";
    public string EffectType { get; set; } = "";
    public string Target { get; set; } = "";
    public bool IsPipeline { get; set; }
}

public sealed class EffectPanelContinuousRange
{
    public bool Supported { get; set; }
    public bool Scoped { get; set; }
    public int Start { get; set; }
    public int End { get; set; }
    public int Min { get; set; }
    public int Max { get; set; }
}
