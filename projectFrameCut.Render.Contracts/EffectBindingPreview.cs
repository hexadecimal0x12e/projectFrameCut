using ProtoBuf;

namespace projectFrameCut.Render.Contracts;

[ProtoContract]
public sealed class EffectBindingPreviewRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public Guid ClipId { get; set; }
    /// <summary>Optional timeline JSON snapshot; when empty, the render session's current timeline is used.</summary>
    [ProtoMember(3)] public string TimelineJson { get; set; } = "";
    [ProtoMember(4)] public uint FrameIndex { get; set; }
    /// <summary>Preview canvas width; when &lt;= 0, defaults to the session's project width.</summary>
    [ProtoMember(5)] public int Width { get; set; }
    /// <summary>Preview canvas height; when &lt;= 0, defaults to the session's project height.</summary>
    [ProtoMember(6)] public int Height { get; set; }
    /// <summary>Project reference width; when &lt;= 0, defaults to the session's project width.</summary>
    [ProtoMember(7)] public int ProjectWidth { get; set; }
    /// <summary>Project reference height; when &lt;= 0, defaults to the session's project height.</summary>
    [ProtoMember(8)] public int ProjectHeight { get; set; }
    [ProtoMember(9)] public int Stage { get; set; }
    [ProtoMember(10)] public bool RecordSteps { get; set; }
    [ProtoMember(11)] public List<EffectBindingPreviewTerminal> Terminals { get; set; } = [];
    [ProtoMember(12)] public List<string> BuiltInSources { get; set; } = [];
    /// <summary>Maximum width/height for captured PNG previews when recording steps; &lt;= 0 defaults to 512.</summary>
    [ProtoMember(13)] public int MaxPreviewDimension { get; set; } = 512;
}

[ProtoContract]
public sealed class EffectBindingPreviewTerminal
{
    [ProtoMember(1)] public Guid NodeId { get; set; }
    [ProtoMember(2)] public Guid ProviderId { get; set; }
    [ProtoMember(3)] public List<string> Fields { get; set; } = [];
}

[ProtoContract]
public sealed class EffectBindingPreviewValue
{
    [ProtoMember(1)] public string Text { get; set; } = "";
    [ProtoMember(2)] public byte[] Png { get; set; } = [];
    [ProtoMember(3)] public bool Inactive { get; set; }
    [ProtoMember(4)] public bool IsVector { get; set; }
    [ProtoMember(5)] public string FieldType { get; set; } = "";
    [ProtoMember(6)] public string ValueKind { get; set; } = "";
    [ProtoMember(7)] public string JsonValue { get; set; } = "";
    [ProtoMember(8)] public int ImageWidth { get; set; }
    [ProtoMember(9)] public int ImageHeight { get; set; }
    [ProtoMember(10)] public byte[] AudioWav { get; set; } = [];
    [ProtoMember(11)] public string? Error { get; set; }
    [ProtoMember(12)] public string? SourceId { get; set; }
}

[ProtoContract]
public sealed class EffectBindingPreviewStep
{
    [ProtoMember(1)] public Guid ProviderId { get; set; }
    [ProtoMember(2)] public Guid NodeId { get; set; }
    [ProtoMember(3)] public Dictionary<string, EffectBindingPreviewValue> Inputs { get; set; } = [];
    [ProtoMember(4)] public Dictionary<string, EffectBindingPreviewValue> Outputs { get; set; } = [];
    [ProtoMember(5)] public string TypeName { get; set; } = "";
    [ProtoMember(6)] public string DisplayName { get; set; } = "";
    [ProtoMember(7)] public string Stage { get; set; } = "";
    [ProtoMember(8)] public bool Inactive { get; set; }
    [ProtoMember(9)] public string? Error { get; set; }
}

[ProtoContract]
public sealed class EffectBindingPreviewDiagnostic
{
    [ProtoMember(1)] public Guid ProviderId { get; set; }
    [ProtoMember(2)] public string? FieldId { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class EffectBindingPreviewResponse
{
    [ProtoMember(1)] public List<EffectBindingPreviewStep> Steps { get; set; } = [];
    [ProtoMember(2)] public Dictionary<string, EffectBindingPreviewValue> Sources { get; set; } = [];
    [ProtoMember(3)] public string? Error { get; set; }
    [ProtoMember(4)] public List<EffectBindingPreviewDiagnostic> Diagnostics { get; set; } = [];
    [ProtoMember(5)] public double ElapsedMilliseconds { get; set; }
    [ProtoMember(6)] public uint FrameIndex { get; set; }
    [ProtoMember(7)] public string Stage { get; set; } = "";
}
