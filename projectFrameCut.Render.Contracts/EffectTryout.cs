using ProtoBuf;

namespace projectFrameCut.Render.Contracts;

[ProtoContract]
public enum EffectTryoutInputKind
{
    /// <summary>Scalar or structured JSON value (numbers, bool, string, color hex/json, ClipPositionTuple JSON, CustomEffectPortValue JSON).</summary>
    [ProtoEnum] Value = 0,
    /// <summary>Image file path or project asset reference ($assetId) decoded as FP16 picture.</summary>
    [ProtoEnum] PictureFile = 1,
    /// <summary>Inline encoded image bytes (e.g. PNG) decoded as FP16 picture.</summary>
    [ProtoEnum] PicturePng = 2,
    /// <summary>Synthetic solid-color picture specified by TextValue (#RRGGBB or #AARRGGBB).</summary>
    [ProtoEnum] PictureSolidColor = 3,
    /// <summary>Synthetic test pattern picture: checkerboard, gradient, colorbars, or transparent.</summary>
    [ProtoEnum] PicturePattern = 4,
    /// <summary>Frame read from a clip in the active session (or supplied TimelineJson).</summary>
    [ProtoEnum] ClipFrame = 5,
    /// <summary>VectorPicture created from inline SVG XML, an SVG/JSON file path, or a built-in sample.</summary>
    [ProtoEnum] VectorSvg = 6,
    /// <summary>Synthetic audio tone (sine wave); optional JsonValue with Frequency, Amplitude, SampleRate, Channels, SampleCount.</summary>
    [ProtoEnum] AudioTone = 7,
    /// <summary>Silent audio samples.</summary>
    [ProtoEnum] AudioSilence = 8,
    /// <summary>Linear speed variance provider; optional JsonValue or TextValue with speed ratio (default 1.0).</summary>
    [ProtoEnum] SpeedLinear = 9,
    /// <summary>Explicitly inactive branch value.</summary>
    [ProtoEnum] Inactive = 10,
    /// <summary>Inline PCM16 RIFF/WAVE audio bytes decoded as float audio samples.</summary>
    [ProtoEnum] AudioWav = 11,
}

[ProtoContract]
public sealed class EffectTryoutInput
{
    [ProtoMember(1)] public EffectTryoutInputKind Kind { get; set; } = EffectTryoutInputKind.Value;
    [ProtoMember(2)] public string TextValue { get; set; } = "";
    [ProtoMember(3)] public string JsonValue { get; set; } = "";
    [ProtoMember(4)] public byte[] BinaryData { get; set; } = [];
    [ProtoMember(5)] public int Width { get; set; }
    [ProtoMember(6)] public int Height { get; set; }
    [ProtoMember(7)] public Guid ClipId { get; set; }
    [ProtoMember(8)] public uint FrameIndex { get; set; }
    /// <summary>Optional EffectArgumentFieldType flags hint (useful for Any-typed ports).</summary>
    [ProtoMember(9)] public int FieldTypeHint { get; set; }
    /// <summary>Optional custom port contract ID when feeding a CustomType into an Any port.</summary>
    [ProtoMember(10)] public string? CustomContractId { get; set; }
}

[ProtoContract]
public sealed class EffectTryoutRequest
{
    /// <summary>Optional active render session ID (required only for project assets or ClipFrame inputs without TimelineJson).</summary>
    [ProtoMember(1)] public Guid SessionId { get; set; }
    /// <summary>Effect provider TypeName (used when ProviderJson is empty).</summary>
    [ProtoMember(2)] public string TypeName { get; set; } = "";
    /// <summary>Optional serialized EffectProviderJSONStructure; preserves existing fields, stage, and metadata.</summary>
    [ProtoMember(3)] public string ProviderJson { get; set; } = "";
    /// <summary>Optional EffectStage override.</summary>
    [ProtoMember(4)] public int? Stage { get; set; }
    /// <summary>Optional EffectImplementType override.</summary>
    [ProtoMember(5)] public int? ImplementType { get; set; }
    /// <summary>Controlled input values keyed by input port or parameter field ID (e.g. "__Input__", "__Upper__", "Radius").</summary>
    [ProtoMember(6)] public Dictionary<string, EffectTryoutInput> Inputs { get; set; } = [];
    [ProtoMember(7)] public uint FrameIndex { get; set; }
    [ProtoMember(8)] public float Progress { get; set; }
    [ProtoMember(9)] public int Width { get; set; } = 512;
    [ProtoMember(10)] public int Height { get; set; } = 512;
    [ProtoMember(11)] public int ProjectWidth { get; set; }
    [ProtoMember(12)] public int ProjectHeight { get; set; }
    /// <summary>Maximum width/height for returned PNG previews. 0 keeps full resolution.</summary>
    [ProtoMember(13)] public int MaxPreviewDimension { get; set; } = 1024;
    [ProtoMember(14)] public uint TotalProjectFrames { get; set; } = 300;
    [ProtoMember(15)] public uint ClipDuration { get; set; } = 300;
    [ProtoMember(16)] public int AudioSampleRate { get; set; } = 48000;
    [ProtoMember(17)] public int AudioChannels { get; set; } = 2;
    /// <summary>Optional timeline snapshot JSON used to resolve ClipFrame inputs against unsaved edits.</summary>
    [ProtoMember(18)] public string TimelineJson { get; set; } = "";
    /// <summary>Optional ClipPositionTuple JSON for the synthetic clip context.</summary>
    [ProtoMember(19)] public string PositionJson { get; set; } = "";
}

[ProtoContract]
public sealed class EffectTryoutPortDescriptor
{
    [ProtoMember(1)] public string FieldId { get; set; } = "";
    [ProtoMember(2)] public string DisplayName { get; set; } = "";
    [ProtoMember(3)] public string FieldType { get; set; } = "";
    [ProtoMember(4)] public string DefaultValue { get; set; } = "";
    [ProtoMember(5)] public bool IsInput { get; set; }
    [ProtoMember(6)] public bool IsRequired { get; set; }
    [ProtoMember(7)] public string? TypeContractId { get; set; }
}

[ProtoContract]
public sealed class EffectTryoutOutputValue
{
    [ProtoMember(1)] public string FieldId { get; set; } = "";
    [ProtoMember(2)] public string DisplayName { get; set; } = "";
    [ProtoMember(3)] public string FieldType { get; set; } = "";
    [ProtoMember(4)] public string ValueKind { get; set; } = "";
    [ProtoMember(5)] public string Text { get; set; } = "";
    [ProtoMember(6)] public string JsonValue { get; set; } = "";
    [ProtoMember(7)] public byte[] Png { get; set; } = [];
    [ProtoMember(8)] public int ImageWidth { get; set; }
    [ProtoMember(9)] public int ImageHeight { get; set; }
    [ProtoMember(10)] public bool Inactive { get; set; }
    [ProtoMember(11)] public bool IsVector { get; set; }
    [ProtoMember(12)] public string? Error { get; set; }
    /// <summary>Optional PCM16 RIFF/WAVE preview bytes for AudioSample outputs.</summary>
    [ProtoMember(13)] public byte[] AudioWav { get; set; } = [];
}

[ProtoContract]
public sealed class EffectTryoutResponse
{
    [ProtoMember(1)] public bool Success { get; set; }
    [ProtoMember(2)] public string TypeName { get; set; } = "";
    [ProtoMember(3)] public string ProviderName { get; set; } = "";
    [ProtoMember(4)] public string Stage { get; set; } = "";
    [ProtoMember(5)] public string ImplementType { get; set; } = "";
    [ProtoMember(6)] public List<string> SupportedImplementTypes { get; set; } = [];
    [ProtoMember(7)] public Dictionary<string, EffectTryoutOutputValue> Inputs { get; set; } = [];
    [ProtoMember(8)] public Dictionary<string, EffectTryoutOutputValue> Outputs { get; set; } = [];
    [ProtoMember(9)] public List<EffectTryoutPortDescriptor> InputPorts { get; set; } = [];
    [ProtoMember(10)] public List<EffectTryoutPortDescriptor> OutputPorts { get; set; } = [];
    [ProtoMember(11)] public double ElapsedMilliseconds { get; set; }
    [ProtoMember(12)] public string? Error { get; set; }
    [ProtoMember(13)] public List<EffectBindingPreviewDiagnostic> Diagnostics { get; set; } = [];
}
