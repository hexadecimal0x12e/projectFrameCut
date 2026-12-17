using ProtoBuf;
using System.ComponentModel;

namespace projectFrameCut.Render.Contracts;

[ProtoContract]
public sealed class RegisterExternalVideoSourcesRequest
{
    [ProtoMember(1)] public List<ExternalVideoSourceDescriptor> Sources { get; set; } = [];
}

[ProtoContract]
public sealed class ExternalVideoSourceCatalog
{
    [ProtoMember(1)] public List<ExternalVideoSourceDescriptor> Sources { get; set; } = [];
}

[ProtoContract]
public sealed class ExternalVideoSourceClientCatalog
{
    [ProtoMember(1)] public List<ExternalVideoSourceClientStatus> Clients { get; set; } = [];
}

[ProtoContract]
public sealed class ExternalVideoSourceClientStatus
{
    [ProtoMember(1)] public Guid ClientId { get; set; }
    [ProtoMember(2)] public string ClientName { get; set; } = string.Empty;
    [ProtoMember(3)] public bool Loaded { get; set; }
    [ProtoMember(4)] public List<ExternalVideoSourceDescriptor> Sources { get; set; } = [];
    [ProtoMember(5)] public List<ExternalAudioSourceDescriptor> AudioSources { get; set; } = [];
    [ProtoMember(6)] public List<ExternalMaskSourceDescriptor> MaskSources { get; set; } = [];
}

[ProtoContract]
public enum ExternalVideoSourceClientAction
{
    [ProtoEnum] Load = 0,
    [ProtoEnum] Unload = 1,
    [ProtoEnum] Remove = 2,
}

[ProtoContract]
public sealed class ManageExternalVideoSourceClientRequest
{
    [ProtoMember(1)] public Guid ClientId { get; set; }
    [ProtoMember(2)] public ExternalVideoSourceClientAction Action { get; set; }
}

[ProtoContract]
public sealed class ExternalVideoSourceDescriptor
{
    [ProtoMember(17)] public bool IsDeterministic { get; set; }
    [ProtoMember(1)] public Guid ClientId { get; set; }
    [ProtoMember(2)] public string SourceId { get; set; } = string.Empty;
    [ProtoMember(3)] public string Name { get; set; } = string.Empty;
    [ProtoMember(4)] public string DecoderName { get; set; } = string.Empty;
    [ProtoMember(5)] public List<string> PreferredExtensions { get; set; } = [];
    [ProtoMember(6)] public long TotalFrames { get; set; }
    [ProtoMember(7)] public double Fps { get; set; }
    [ProtoMember(8)] public int Width { get; set; }
    [ProtoMember(9)] public int Height { get; set; }
    [ProtoMember(10)] public int ResultBitsPerPixel { get; set; }
    [ProtoMember(11)] public bool HasKnownResultBitsPerPixel { get; set; }
    [ProtoMember(12)] public bool SupportsHdr { get; set; }
    [ProtoMember(13)] public bool SupportsAlpha { get; set; }
    [ProtoMember(14)] public string ClientName { get; set; } = string.Empty;
    [ProtoMember(15)] public Dictionary<string, string> Metadata { get; set; } = [];
    /// <summary>Whether repeated reads of the same frame produce identical content.</summary>
    [ProtoMember(16), DefaultValue(true)] public bool AllowCachingResult { get; set; } = true;
    /// <summary>Bindable parameters exposed to the clip as <c>Source.&lt;Id&gt;</c> argument fields.</summary>
    [ProtoMember(18)] public List<IsolationFieldDescriptor> Fields { get; set; } = [];
}

[ProtoContract]
public sealed class ExternalVideoSourceReference
{
    [ProtoMember(1)] public Guid ClientId { get; set; }
    [ProtoMember(2)] public string SourceId { get; set; } = string.Empty;
    [ProtoMember(3)] public string DecoderName { get; set; } = string.Empty;
    [ProtoMember(4)] public Dictionary<string, string> Metadata { get; set; } = [];
    [ProtoMember(5)] public ExternalVideoSourceDescriptor Descriptor { get; set; } = new();

    public string Encode()
    {
        var value = Convert.ToBase64String(RenderRpcSerializer.Serialize(this));
        return value.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static ExternalVideoSourceReference Decode(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 262144) throw new InvalidDataException("External video source reference is too large.");
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        return RenderRpcSerializer.Deserialize<ExternalVideoSourceReference>(Convert.FromBase64String(base64));
    }
}

[ProtoContract]
public sealed class ExternalVideoSourceCreateRequest
{
    [ProtoMember(1)] public ExternalVideoSourceReference Source { get; set; } = new();
    /// <summary>Initialization-time source parameters.</summary>
    [ProtoMember(2)] public Dictionary<string, IsolationValue> Arguments { get; set; } = [];
}

[ProtoContract]
public sealed class ExternalVideoSourceInstance
{
    [ProtoMember(1)] public Guid InstanceId { get; set; }
    [ProtoMember(2)] public ExternalVideoSourceDescriptor Descriptor { get; set; } = new();
}

[ProtoContract]
public sealed class ExternalVideoSourceStateRequest
{
    [ProtoMember(1)] public Guid InstanceId { get; set; }
    [ProtoMember(2)] public uint Index { get; set; }
    [ProtoMember(3)] public bool EnableLock { get; set; }
    [ProtoMember(4)] public bool StrictMode { get; set; }
    /// <summary>Current source parameters; providers may use them during initialization.</summary>
    [ProtoMember(5)] public Dictionary<string, IsolationValue> Arguments { get; set; } = [];
}

[ProtoContract]
public sealed class ExternalVideoSourceReadRequest
{
    [ProtoMember(1)] public ExternalVideoSourceStateRequest State { get; set; } = new();
    [ProtoMember(2)] public uint TargetFrame { get; set; }
    [ProtoMember(3)] public int SourceX { get; set; }
    [ProtoMember(4)] public int SourceY { get; set; }
    [ProtoMember(5)] public int SourceWidth { get; set; }
    [ProtoMember(6)] public int SourceHeight { get; set; }
    [ProtoMember(7)] public int TargetWidth { get; set; }
    [ProtoMember(8)] public int TargetHeight { get; set; }
    [ProtoMember(9)] public bool UseRegion { get; set; }
    [ProtoMember(10)] public bool RequestHdr { get; set; }
    [ProtoMember(11)] public bool HasAlpha { get; set; }
    /// <summary>Per-frame source parameters evaluated from the clip's <c>Source.*</c> argument fields.</summary>
    [ProtoMember(12)] public Dictionary<string, IsolationValue> Arguments { get; set; } = [];
}

[ProtoContract]
public sealed class ExternalVideoFrame
{
    [ProtoMember(10)] public bool UsesFloat16 { get; set; }
    [ProtoMember(1)] public int Width { get; set; }
    [ProtoMember(2)] public int Height { get; set; }
    [ProtoMember(3)] public int BitsPerChannel { get; set; }
    [ProtoMember(4)] public byte[] Red { get; set; } = [];
    [ProtoMember(5)] public byte[] Green { get; set; } = [];
    [ProtoMember(6)] public byte[] Blue { get; set; } = [];
    /// <summary>Little-endian IEEE 754 binary16, two bytes per pixel.</summary>
    [ProtoMember(7)] public byte[] Alpha { get; set; } = [];
    /// <summary>Little-endian IEEE 754 binary16, two bytes per pixel.</summary>
    [ProtoMember(8)] public byte[] Brightness { get; set; } = [];
    [ProtoIgnore] public Half MaximumBrightness { get; set; }
    [ProtoMember(9)] private ushort MaximumBrightnessBits { get => BitConverter.HalfToUInt16Bits(MaximumBrightness); set => MaximumBrightness = BitConverter.UInt16BitsToHalf(value); }

    public void Validate()
    {
        if (Width <= 0 || Height <= 0 || Width > 65536 || Height > 65536)
            throw new InvalidDataException("External video frame dimensions are invalid.");
        int bytes = BitsPerChannel switch { 116 when UsesFloat16 => 2, 8 when !UsesFloat16 => 1, 16 when !UsesFloat16 => 2, _ => throw new InvalidDataException("External video frame bit depth must be 8 or 16.") };
        long pixels = checked((long)Width * Height);
        long colorLength = checked(pixels * bytes);
        long halfLength = checked(pixels * sizeof(ushort));
        if (Red.LongLength != colorLength || Green.LongLength != colorLength || Blue.LongLength != colorLength
            || Alpha.LongLength != 0 && Alpha.LongLength != halfLength
            || Brightness.LongLength != 0 && Brightness.LongLength != halfLength)
            throw new InvalidDataException("External video frame plane lengths are invalid.");
    }
}
