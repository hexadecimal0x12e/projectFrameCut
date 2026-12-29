using ProtoBuf;

namespace projectFrameCut.Render.Contracts;

[ProtoContract]
public enum IsolationValueKind
{
    [ProtoEnum] Null = 0,
    [ProtoEnum] String = 1,
    [ProtoEnum] Boolean = 2,
    [ProtoEnum] Int32 = 3,
    [ProtoEnum] UInt32 = 4,
    [ProtoEnum] Int64 = 5,
    [ProtoEnum] UInt64 = 6,
    [ProtoEnum] Single = 7,
    [ProtoEnum] Double = 8,
    [ProtoEnum] Color = 9,
    [ProtoEnum] Position = 10,
    [ProtoEnum] VectorPicture = 11,
    [ProtoEnum] Half = 12,
    [ProtoEnum] CustomPort = 13,
}

[ProtoContract]
public sealed class IsolationValue
{
    [ProtoMember(1)] public IsolationValueKind Kind { get; set; }
    [ProtoMember(2)] public string StringValue { get; set; } = string.Empty;
    [ProtoMember(3)] public bool BooleanValue { get; set; }
    [ProtoMember(4)] public long SignedValue { get; set; }
    [ProtoMember(5)] public ulong UnsignedValue { get; set; }
    [ProtoMember(6)] public double NumberValue { get; set; }
    [ProtoMember(7)] public long X { get; set; }
    [ProtoMember(8)] public long Y { get; set; }
    [ProtoMember(9)] public long Width { get; set; }
    [ProtoMember(10)] public long Height { get; set; }
    [ProtoIgnore] public Half Alpha { get; set; }
    [ProtoMember(11)] private ushort AlphaBits { get => BitConverter.HalfToUInt16Bits(Alpha); set => Alpha = BitConverter.UInt16BitsToHalf(value); }
    [ProtoMember(12)] public bool HasAlpha { get; set; }
    [ProtoMember(13)] public float Rotation { get; set; }
    [ProtoMember(14)] public List<IsolationVectorElement> VectorElements { get; set; } = [];
    [ProtoIgnore] public Half HalfValue { get; set; }
    [ProtoMember(15)] private ushort HalfBits { get => BitConverter.HalfToUInt16Bits(HalfValue); set => HalfValue = BitConverter.UInt16BitsToHalf(value); }
    [ProtoMember(16), System.ComponentModel.DefaultValue(1f)] public float Opacity { get; set; } = 1;
    [ProtoMember(17)] public string ContractId { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationNegotiateRequest
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; } = PluginIsolationProtocol.CurrentVersion;
    [ProtoMember(2)] public string AuthenticationToken { get; set; } = string.Empty;
    [ProtoMember(3)] public int HostProcessId { get; set; }
    [ProtoMember(4)] public IsolationPayloadKind PreferredPayloadKind { get; set; } = IsolationPayloadKind.SharedMemory;
}

[ProtoContract]
public sealed class IsolationPluginAuthorizationRequest
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; } = PluginIsolationProtocol.CurrentVersion;
    [ProtoMember(2)] public string AuthenticationToken { get; set; } = string.Empty;
    [ProtoMember(3)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(4)] public string InstancePackageName { get; set; } = string.Empty;
    [ProtoMember(5)] public string EncryptedAssemblyHash { get; set; } = string.Empty;
    [ProtoMember(6)] public byte[] Challenge { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationPluginAuthorizationResponse
{
    [ProtoMember(1)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(2)] public byte[] Challenge { get; set; } = [];
    [ProtoMember(3)] public string DecryptionKey { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationExternalBackendAuthorizationRequest
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; } = PluginIsolationProtocol.CurrentVersion;
    [ProtoMember(2)] public string AuthenticationToken { get; set; } = string.Empty;
    [ProtoMember(3)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(4)] public string InstancePackageName { get; set; } = string.Empty;
    [ProtoMember(5)] public byte[] Challenge { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationExternalBackendAuthorizationResponse
{
    [ProtoMember(1)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(2)] public byte[] Challenge { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationLoadPluginRequest
{
    [ProtoMember(1)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(2)] public string Locale { get; set; } = "en-US";
    [ProtoMember(3)] public IsolationPayloadReference Assembly { get; set; } = new();
    [ProtoMember(4)] public string DependencyDirectoryLocator { get; set; } = string.Empty;
    [ProtoMember(5)] public Dictionary<string, string> Configuration { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationPluginDescriptor
{
    [ProtoMember(1)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(2)] public int PluginApiVersion { get; set; }
    [ProtoMember(3)] public List<IsolationProviderCatalogItem> Providers { get; set; } = [];
    [ProtoMember(4)] public List<IsolationVideoSourceDescriptor> VideoSources { get; set; } = [];
    [ProtoMember(5)] public List<string> ProjectTools { get; set; } = [];
    [ProtoMember(6)] public int PluginApiMinorVersion { get; set; }
    [ProtoMember(7)] public string Name { get; set; } = string.Empty;
    [ProtoMember(8)] public string Author { get; set; } = string.Empty;
    [ProtoMember(9)] public string Description { get; set; } = string.Empty;
    [ProtoMember(10)] public string Version { get; set; } = string.Empty;
    [ProtoMember(11)] public string AuthorUrl { get; set; } = string.Empty;
    [ProtoMember(12)] public string PublishingUrl { get; set; } = string.Empty;
    [ProtoMember(13)] public Dictionary<string, string> Properties { get; set; } = [];
    [ProtoMember(14)] public Dictionary<string, IsolationStringMap> Localization { get; set; } = [];
    [ProtoMember(15)] public Dictionary<string, string> Configuration { get; set; } = [];
    [ProtoMember(16)] public Dictionary<string, IsolationStringMap> ConfigurationDisplayStrings { get; set; } = [];
    [ProtoMember(17)] public List<string> SoundTracks { get; set; } = [];
    [ProtoMember(20)] public List<IsolationAudioSourceCatalogItem> AudioSources { get; set; } = [];
    [ProtoMember(21)] public List<string> VideoWriters { get; set; } = [];
    [ProtoMember(22)] public bool ProvidesClips { get; set; }
    [ProtoMember(23)] public bool ProvidesVectorComponents { get; set; }
    [ProtoMember(25)] public List<IsolationEffectImplementationCatalogItem> EffectImplementations { get; set; } = [];
    [ProtoMember(26)] public List<IsolationResourceKindDescriptor> ResourceKinds { get; set; } = [];
    [ProtoMember(27)] public List<IsolationVirtualVideoSourceCatalogItem> VirtualVideoSources { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationEffectImplementationCatalogItem
{
    [ProtoMember(3)] public int PictureDataFormat { get; set; }
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public int ImplementType { get; set; }
}

[ProtoContract]
public sealed class IsolationStringMap
{
    [ProtoMember(1)] public Dictionary<string, string> Values { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationPluginProjectRequest
{
    [ProtoMember(1)] public string ProjectJson { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationPluginProjectResponse
{
    [ProtoMember(1)] public string ProjectJson { get; set; } = string.Empty;
    [ProtoMember(2)] public bool HasProject { get; set; }
}

[ProtoContract]
public sealed class IsolationAudioSourceCatalogItem
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public List<string> PreferredExtensions { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationCreateAudioSourceRequest
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string Source { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationAudioSourceDescriptor
{
    [ProtoMember(7)] public bool IsDeterministic { get; set; }
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(3)] public List<string> PreferredExtensions { get; set; } = [];
    [ProtoMember(4)] public uint Duration { get; set; }
    [ProtoMember(5)] public int ChannelCount { get; set; }
    [ProtoMember(6)] public int SamplePerSecond { get; set; }
}

[ProtoContract]
public sealed class IsolationReadAudioSamplesRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public uint StartIndex { get; set; }
    [ProtoMember(3)] public long Count { get; set; }
}

[ProtoContract]
public sealed class IsolationAudioSamplesResponse
{
    [ProtoMember(1)] public IsolationPayloadReference Samples { get; set; } = new();
    [ProtoMember(2)] public int ChannelCount { get; set; }
    [ProtoMember(3)] public int SamplePerSecond { get; set; }
    [ProtoMember(4)] public int SampleCount { get; set; }
}

[ProtoContract]
public sealed class IsolationCreateVideoWriterRequest
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string FactoryArgument { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationVideoWriterState
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public int Width { get; set; }
    [ProtoMember(3)] public int Height { get; set; }
    [ProtoMember(4)] public string OutputPath { get; set; } = string.Empty;
    [ProtoMember(5)] public int FramePerSecond { get; set; }
    [ProtoMember(6)] public string CodecName { get; set; } = string.Empty;
    [ProtoMember(7)] public string PixelFormat { get; set; } = string.Empty;
    [ProtoMember(8)] public long BitRate { get; set; }
    [ProtoMember(9)] public bool PreferToSpeed { get; set; }
    [ProtoMember(10)] public Dictionary<string, string> Metadata { get; set; } = [];
    [ProtoMember(11)] public uint DurationWritten { get; set; }
    [ProtoMember(12)] public int TargetPixelMode { get; set; }
    [ProtoMember(13)] public bool HasTargetPixelMode { get; set; }
}

[ProtoContract]
public sealed class IsolationVideoWriterCodecRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string CodecName { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationVideoWriterFrameRequest
{
    [ProtoMember(1)] public IsolationVideoWriterState State { get; set; } = new();
    [ProtoMember(2)] public IsolationPayloadReference Picture { get; set; } = new();
}

[ProtoContract]
public sealed class IsolationCreateSerializedObjectRequest
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string Json { get; set; } = string.Empty;
    [ProtoMember(3)] public string FirstId { get; set; } = string.Empty;
    [ProtoMember(4)] public string SecondId { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationClipObjectDescriptor
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public IsolationClipSnapshot State { get; set; } = new();
    [ProtoMember(3)] public string EffectsJson { get; set; } = string.Empty;
    [ProtoMember(4)] public string EffectProvidersJson { get; set; } = string.Empty;
    [ProtoMember(5)] public string ExtraDataJson { get; set; } = string.Empty;
    /// <summary>Serialized <c>ClipArgumentFieldDescriptor</c> values of the remote clip.</summary>
    [ProtoMember(6)] public string ArgumentFieldsJson { get; set; } = string.Empty;
    /// <summary>Current argument values keyed by field id.</summary>
    [ProtoMember(7)] public Dictionary<string, IsolationValue> ArgumentValues { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationClipFrameRequest
{
    [ProtoMember(1)] public IsolationClipObjectDescriptor Clip { get; set; } = new();
    [ProtoMember(2)] public uint FrameIndex { get; set; }
    [ProtoMember(3)] public int Width { get; set; }
    [ProtoMember(4)] public int Height { get; set; }
    [ProtoMember(5)] public int PixelMode { get; set; }
    /// <summary>Evaluated clip arguments applied to the remote clip before reading.</summary>
    [ProtoMember(6)] public Dictionary<string, IsolationValue> Arguments { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationSoundTrackDescriptor
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(3)] public int TrackType { get; set; }
    [ProtoMember(4)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(5)] public string Id { get; set; } = string.Empty;
    [ProtoMember(6)] public string Name { get; set; } = string.Empty;
    [ProtoMember(7)] public uint LayerIndex { get; set; }
    [ProtoMember(8)] public uint StartFrame { get; set; }
    [ProtoMember(9)] public uint RelativeStartFrame { get; set; }
    [ProtoMember(10)] public uint Duration { get; set; }
    [ProtoMember(11)] public string FilePath { get; set; } = string.Empty;
    [ProtoMember(12)] public bool NeedFilePath { get; set; }
    [ProtoMember(13)] public float Ratio { get; set; }
    [ProtoMember(14)] public float Volume { get; set; }
    [ProtoMember(15)] public int SamplePerSecond { get; set; }
    [ProtoMember(16)] public string EffectsJson { get; set; } = string.Empty;
    [ProtoMember(17)] public string ExtraDataJson { get; set; } = string.Empty;
    [ProtoMember(18)] public string EffectProvidersJson { get; set; } = string.Empty;
    [ProtoMember(19)] public uint SubLayerIndex { get; set; }
    [ProtoMember(20)] public List<int> SupportedStages { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationSoundTrackSamplesRequest
{
    [ProtoMember(1)] public IsolationSoundTrackDescriptor Track { get; set; } = new();
    [ProtoMember(2)] public uint StartIndex { get; set; }
    [ProtoMember(3)] public int Length { get; set; }
}

[ProtoContract]
public sealed class IsolationInvokeProjectToolRequest
{
    [ProtoMember(1)] public string ToolId { get; set; } = string.Empty;
    [ProtoMember(2)] public string InputJson { get; set; } = "{}";
}

[ProtoContract]
public sealed class IsolationInvokeProjectToolResponse
{
    [ProtoMember(1)] public string OutputJson { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationUpdateProjectPluginConfigurationRequest
{
    [ProtoMember(1)] public Dictionary<string, string> Configuration { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationProviderCatalogItem
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationCreateProviderRequest
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationPortTypeContract
{
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
    [ProtoMember(2)] public string DisplayName { get; set; } = string.Empty;
    [ProtoMember(3)] public string Description { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationCustomEffectPortEditorLaunchOption
{
    [ProtoMember(1)] public string EntryPoint { get; set; } = string.Empty;
    [ProtoMember(2)] public List<string> Arguments { get; set; } = [];
    [ProtoMember(3)] public bool UseShellExecute { get; set; }
    [ProtoMember(4), System.ComponentModel.DefaultValue(true)] public bool CreateNoWindow { get; set; } = true;
}

[ProtoContract]
public sealed class IsolationCustomEffectPortEditorConfiguration
{
    [ProtoMember(1)] public IsolationCustomEffectPortEditorLaunchOption? Windows { get; set; }
    [ProtoMember(2)] public IsolationCustomEffectPortEditorLaunchOption? MacOS { get; set; }
    [ProtoMember(3)] public IsolationCustomEffectPortEditorLaunchOption? Linux { get; set; }
}

[ProtoContract]
public sealed class IsolationFieldDescriptor
{
    [ProtoMember(17)] public IsolationCustomEffectPortEditorConfiguration? EditorConfiguration { get; set; }
    [ProtoMember(16)] public IsolationPortTypeContract? TypeContract { get; set; }
    [ProtoMember(15)] public int DataFormat { get; set; }
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
    [ProtoMember(2)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(3)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(4)] public ulong FieldType { get; set; }
    [ProtoMember(5)] public string DefaultValue { get; set; } = string.Empty;
    [ProtoMember(6)] public string MinimumValue { get; set; } = string.Empty;
    [ProtoMember(7)] public string MaximumValue { get; set; } = string.Empty;
    [ProtoMember(8)] public List<string> PresetOptions { get; set; } = [];
    [ProtoMember(9)] public string Remarks { get; set; } = string.Empty;
    [ProtoMember(10)] public bool IsDynamic { get; set; }
    [ProtoMember(11)] public string BoundProviderId { get; set; } = string.Empty;
    [ProtoMember(12)] public IsolationValue Value { get; set; } = new();
    [ProtoMember(13)] public IsolationPayloadReference? PictureValue { get; set; }
    [ProtoMember(14)] public IsolationAudioSamplesResponse? AudioValue { get; set; }
}

[ProtoContract]
public sealed class IsolationProviderDescriptor
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(3)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(4)] public int EffectType { get; set; }
    [ProtoMember(5)] public int Target { get; set; }
    [ProtoMember(6)] public bool Enabled { get; set; }
    [ProtoMember(7)] public string InstanceId { get; set; } = string.Empty;
    [ProtoMember(8)] public string Name { get; set; } = string.Empty;
    [ProtoMember(9)] public List<IsolationFieldDescriptor> InputFields { get; set; } = [];
    [ProtoMember(10)] public IsolationFieldDescriptor OutputField { get; set; } = new();
    [ProtoMember(11)] public List<int> SupportedImplementTypes { get; set; } = [];
    [ProtoMember(12)] public int DefaultImplementType { get; set; }
    [ProtoMember(13)] public List<IsolationFieldDescriptor> Fields { get; set; } = [];
    [ProtoMember(14)] public bool HasMultipleOutputs { get; set; }
    [ProtoMember(15)] public List<IsolationFieldDescriptor> OutputFields { get; set; } = [];
    [ProtoMember(16)] public bool IsDeterministic { get; set; }
    [ProtoMember(17)] public bool HasKeyFrames { get; set; }
    [ProtoMember(18)] public List<int> SupportedStages { get; set; } = [];
    [ProtoMember(19)] public int Stage { get; set; }
}

[ProtoContract]
public sealed class IsolationProviderState
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public bool Enabled { get; set; }
    [ProtoMember(3)] public string InstanceId { get; set; } = string.Empty;
    [ProtoMember(4)] public string Name { get; set; } = string.Empty;
    [ProtoMember(5)] public Dictionary<string, string> AnchorBindings { get; set; } = [];
    [ProtoMember(6)] public List<IsolationFieldDescriptor> Fields { get; set; } = [];
    [ProtoMember(7)] public Dictionary<string, IsolationValue> Metadata { get; set; } = [];
    [ProtoMember(8)] public int Stage { get; set; }
}

[ProtoContract]
public sealed class IsolationBuildProviderRequest
{
    [ProtoMember(2)] public int PictureDataFormat { get; set; }
    [ProtoMember(1)] public IsolationProviderState Provider { get; set; } = new();
}

[ProtoContract]
public enum IsolationKeyFrameOperation
{
    [ProtoEnum] Get = 0,
    [ProtoEnum] Create = 1,
    [ProtoEnum] Add = 2,
    [ProtoEnum] Update = 3,
    [ProtoEnum] Remove = 4,
}

[ProtoContract]
public sealed class IsolationKeyFrameStep
{
    [ProtoMember(1)] public double Progress { get; set; }
    [ProtoMember(2)] public List<IsolationFieldDescriptor> Fields { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationKeyFrameRequest
{
    [ProtoMember(1)] public IsolationProviderState Provider { get; set; } = new();
    [ProtoMember(2)] public IsolationKeyFrameOperation Operation { get; set; }
    [ProtoMember(3)] public int Index { get; set; }
    [ProtoMember(4)] public double Progress { get; set; }
    [ProtoMember(5)] public IsolationKeyFrameStep? Step { get; set; }
}

[ProtoContract]
public sealed class IsolationKeyFrameResult
{
    [ProtoMember(1)] public IsolationProviderState Provider { get; set; } = new();
    [ProtoMember(2)] public List<IsolationKeyFrameStep> Steps { get; set; } = [];
    [ProtoMember(3)] public IsolationKeyFrameStep? Step { get; set; }
}

[ProtoContract]
public sealed class IsolationFieldTypeState
{
    [ProtoMember(1)] public IsolationProviderState State { get; set; } = new();
    [ProtoMember(2)] public string TypeName { get; set; } = "";
    [ProtoMember(3)] public string FromPlugin { get; set; } = "";
    [ProtoMember(4)] public List<IsolationFieldDescriptor> Outputs { get; set; } = [];
    [ProtoMember(5)] public List<string> DynamicParameters { get; set; } = [];
    [ProtoMember(6)] public int EffectType { get; set; }
    [ProtoMember(7)] public int Target { get; set; }
}

[ProtoContract]
public sealed class IsolationResolveFieldTypesRequest
{
    [ProtoMember(5)] public Dictionary<string, int> InputDataFormats { get; set; } = [];
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public IsolationFieldTypeState State { get; set; } = new();
    [ProtoMember(3)] public Dictionary<string, IsolationFieldTypeState> BoundProviders { get; set; } = [];
    [ProtoMember(4)] public Dictionary<string, ulong> InputTypes { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationResolvedFieldTypes
{
    [ProtoMember(3)] public Dictionary<string, int> InputDataFormats { get; set; } = [];
    [ProtoMember(4)] public Dictionary<string, int> OutputDataFormats { get; set; } = [];
    [ProtoMember(1)] public Dictionary<string, ulong> Inputs { get; set; } = [];
    [ProtoMember(2)] public Dictionary<string, ulong> Outputs { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationEffectDescriptor
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(3)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(4)] public int EffectType { get; set; }
    [ProtoMember(5)] public int ImplementType { get; set; }
    [ProtoMember(6)] public string Name { get; set; } = string.Empty;
    [ProtoMember(7)] public string InstanceId { get; set; } = string.Empty;
    [ProtoMember(8)] public bool Enabled { get; set; }
    [ProtoMember(9)] public int Index { get; set; }
    [ProtoMember(10)] public bool IsReorderable { get; set; }
    [ProtoMember(11)] public bool CanProcessFromCanvas { get; set; }
    [ProtoMember(13)] public int RelativeWidth { get; set; }
    [ProtoMember(14)] public int RelativeHeight { get; set; }
    [ProtoMember(15)] public int StartPoint { get; set; }
    [ProtoMember(16)] public int EndPoint { get; set; }
    [ProtoMember(17)] public bool IsScoped { get; set; }
    [ProtoMember(18)] public int ProjectFrameRate { get; set; }
    [ProtoMember(19)] public Dictionary<string, IsolationValue> Parameters { get; set; } = [];
    [ProtoMember(20)] public List<string> DynamicProviderIds { get; set; } = [];
    [ProtoMember(21)] public bool IsColorAdjust { get; set; }
    [ProtoMember(22)] public IsolationFieldDescriptor? ValueField { get; set; }
    [ProtoMember(23)] public int TransformDefinition { get; set; }
    [ProtoMember(24), System.ComponentModel.DefaultValue(true)] public bool PreserveAspectRatio { get; set; } = true;
    [ProtoMember(25)] public bool HasMultipleOutputs { get; set; }
    [ProtoMember(26)] public bool IsDeterministic { get; set; }
    [ProtoMember(27)] public bool IsFullDynamic { get; set; }
    [ProtoMember(28)] public bool HasSideEffects { get; set; }
    [ProtoMember(29)] public List<string> FeedbackPorts { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationEffectList
{
    [ProtoMember(1)] public List<IsolationEffectDescriptor> Effects { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationCloneEffectRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public Dictionary<string, IsolationValue> Parameters { get; set; } = [];
    [ProtoMember(3)] public Dictionary<string, string> DynamicParameters { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationReleaseObjectRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
}

[ProtoContract]
public sealed class IsolationEffectFrameRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public IsolationPayloadReference Source { get; set; } = new();
    [ProtoMember(3)] public IsolationPayloadReference? SecondSource { get; set; }
    [ProtoMember(4)] public int TargetWidth { get; set; }
    [ProtoMember(5)] public int TargetHeight { get; set; }
    [ProtoMember(6)] public int TargetPixelMode { get; set; }
    [ProtoMember(7)] public float Progress { get; set; }
    [ProtoMember(8)] public int TopStartX { get; set; }
    [ProtoMember(9)] public int TopStartY { get; set; }
    [ProtoMember(10)] public bool UsePositionedMixture { get; set; }
    [ProtoMember(11)] public uint TargetFrame { get; set; }
    [ProtoMember(12)] public IsolationClipSnapshot? Clip { get; set; }
    [ProtoMember(13)] public Dictionary<string, IsolationValue> DynamicValues { get; set; } = [];
    [ProtoMember(17)] public List<IsolationVectorElement> VectorElements { get; set; } = [];
    [ProtoMember(14)] public IsolationEffectMutableState State { get; set; } = new();
    [ProtoMember(15)] public Dictionary<string, IsolationPayloadReference> DynamicPictures { get; set; } = [];
    [ProtoMember(16)] public int TransformSide { get; set; }
    [ProtoMember(18)] public float ClipProgress { get; set; }
    [ProtoMember(19)] public Dictionary<string, IsolationAudioSamplesResponse> DynamicAudio { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationEffectMutableState
{
    [ProtoMember(1)] public string Name { get; set; } = string.Empty;
    [ProtoMember(2)] public string InstanceId { get; set; } = string.Empty;
    [ProtoMember(3)] public bool Enabled { get; set; }
    [ProtoMember(4)] public int Index { get; set; }
    [ProtoMember(5)] public int RelativeWidth { get; set; }
    [ProtoMember(6)] public int RelativeHeight { get; set; }
    [ProtoMember(7)] public string BoundProviderId { get; set; } = string.Empty;
    [ProtoMember(8)] public int StartPoint { get; set; }
    [ProtoMember(9)] public int EndPoint { get; set; }
    [ProtoMember(10)] public bool IsScoped { get; set; }
    [ProtoMember(11)] public int ProjectFrameRate { get; set; }
}

[ProtoContract]
public sealed class IsolationEffectComputeRequest
{
    [ProtoMember(1)] public IsolationEffectFrameRequest Frame { get; set; } = new();
    [ProtoMember(2)] public IsolationValue Input { get; set; } = new();
    [ProtoMember(3)] public IsolationPayloadReference? InputPicture { get; set; }
    [ProtoMember(4)] public List<string> ParameterNames { get; set; } = [];
    [ProtoMember(5)] public int RelativeWidth { get; set; }
    [ProtoMember(6)] public int RelativeHeight { get; set; }
    [ProtoMember(7)] public Dictionary<string, int> InputTypes { get; set; } = [];
    [ProtoMember(8)] public IsolationAudioSamplesResponse? InputAudio { get; set; }
    [ProtoMember(9)] public int AudioSampleIndex { get; set; }
    [ProtoMember(10)] public IsolationFullDynamicRequest? FullDynamic { get; set; }
}

[ProtoContract]
public enum IsolationFullDynamicFieldKind
{
    [ProtoEnum] Value = 0,
    [ProtoEnum] Picture = 1,
    [ProtoEnum] Audio = 2,
    [ProtoEnum] CustomContract = 3,
    [ProtoEnum] Inactive = 4,
    [ProtoEnum] Failed = 5,
    [ProtoEnum] Array = 6,
    [ProtoEnum] StringDictionary = 7,
    [ProtoEnum] ReadOnlyArray = 8,
    [ProtoEnum] ReadOnlyStringDictionary = 9,
}

[ProtoContract]
public sealed class IsolationFullDynamicField
{
    [ProtoMember(1)] public string Key { get; set; } = "";
    [ProtoMember(2)] public int FieldType { get; set; }
    [ProtoMember(3)] public IsolationFullDynamicFieldKind PayloadKind { get; set; }
    [ProtoMember(4)] public IsolationValue Value { get; set; } = new();
    [ProtoMember(5)] public IsolationPayloadReference? Picture { get; set; }
    [ProtoMember(6)] public IsolationAudioSamplesResponse? Audio { get; set; }
    [ProtoMember(7)] public string ContractId { get; set; } = "";
    [ProtoMember(8)] public string ContractDataJson { get; set; } = "";
    [ProtoMember(9)] public int InactiveReason { get; set; }
    [ProtoMember(10)] public string ErrorMessage { get; set; } = "";
    [ProtoMember(11)] public List<IsolationFullDynamicField> ArrayItems { get; set; } = [];
    [ProtoMember(12)] public Dictionary<string, IsolationFullDynamicField> DictionaryItems { get; set; } = [];
    [ProtoMember(13)] public long AccessorObjectId { get; set; }
}

[ProtoContract]
public sealed class IsolationReadDynamicCollectionItemRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public bool IsStringKey { get; set; }
    [ProtoMember(3)] public int IntKey { get; set; }
    [ProtoMember(4)] public string StringKey { get; set; } = "";
    [ProtoMember(5)] public int FieldType { get; set; }
}

[ProtoContract]
public sealed class IsolationReadDynamicCollectionItemResponse
{
    [ProtoMember(1)] public IsolationFullDynamicField Item { get; set; } = new();
}

[ProtoContract]
public sealed class IsolationFullDynamicRequest
{
    [ProtoMember(1)] public List<IsolationFullDynamicField> Inputs { get; set; } = [];
    [ProtoMember(2)] public Dictionary<string, int> OutputTypes { get; set; } = [];
    [ProtoMember(3)] public Dictionary<string, IsolationPortTypeContract> OutputContracts { get; set; } = [];
    [ProtoMember(4)] public Dictionary<string, IsolationValue> Metadata { get; set; } = [];
    [ProtoMember(5)] public Dictionary<string, IsolationValue> Variables { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationFullDynamicResponse
{
    [ProtoMember(1)] public List<IsolationFullDynamicField> Outputs { get; set; } = [];
    [ProtoMember(2)] public Dictionary<string, IsolationValue> VariableWrites { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationEffectComputeResponse
{
    [ProtoMember(1)] public IsolationValue Value { get; set; } = new();
    [ProtoMember(2)] public IsolationPayloadReference? Picture { get; set; }
    [ProtoMember(3)] public bool HasMultipleOutputs { get; set; }
    [ProtoMember(4)] public Dictionary<string, IsolationValue> Values { get; set; } = [];
    [ProtoMember(5)] public Dictionary<string, IsolationPayloadReference> Pictures { get; set; } = [];
    [ProtoMember(6)] public IsolationAudioSamplesResponse? Audio { get; set; }
    [ProtoMember(7)] public Dictionary<string, IsolationAudioSamplesResponse> Audios { get; set; } = [];
    [ProtoMember(8)] public IsolationFullDynamicResponse? FullDynamic { get; set; }
}

[ProtoContract]
public sealed class IsolationPictureResponse
{
    [ProtoMember(1)] public IsolationPayloadReference Picture { get; set; } = new();
}

[ProtoContract]
public sealed class IsolationSupportsSourceReplacementRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public IsolationClipSnapshot Clip { get; set; } = new();
    [ProtoMember(3)] public int TargetWidth { get; set; }
    [ProtoMember(4)] public int TargetHeight { get; set; }
    [ProtoMember(5)] public IsolationEffectMutableState State { get; set; } = new();
}

[ProtoContract]
public sealed class IsolationBooleanResponse
{
    [ProtoMember(1)] public bool Value { get; set; }
}

[ProtoContract]
public sealed class IsolationClipSnapshot
{
    [ProtoMember(1)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(2)] public int ClipType { get; set; }
    [ProtoMember(3)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(4)] public string Id { get; set; } = string.Empty;
    [ProtoMember(5)] public string Name { get; set; } = string.Empty;
    [ProtoMember(6)] public string BoundSoundTrack { get; set; } = string.Empty;
    [ProtoMember(7)] public uint LayerIndex { get; set; }
    [ProtoMember(8)] public uint SubLayerIndex { get; set; }
    [ProtoMember(9)] public uint StartFrame { get; set; }
    [ProtoMember(10)] public uint RelativeStartFrame { get; set; }
    [ProtoMember(11)] public uint Duration { get; set; }
    [ProtoMember(12)] public int TargetWidth { get; set; }
    [ProtoMember(13)] public int TargetHeight { get; set; }
    [ProtoMember(14)] public int TargetX { get; set; }
    [ProtoMember(15)] public int TargetY { get; set; }
    [ProtoMember(16)] public int StartingX { get; set; }
    [ProtoMember(17)] public int StartingY { get; set; }
    [ProtoMember(18)] public float FrameTime { get; set; }
    [ProtoMember(19)] public bool ExtendToWholeDraft { get; set; }
    [ProtoMember(20)] public string FileName { get; set; } = string.Empty;
    [ProtoMember(21)] public bool NeedFilePath { get; set; }
    [ProtoMember(22)] public Dictionary<string, IsolationValue> Metadata { get; set; } = [];
    [ProtoMember(23)] public string FilePath { get; set; } = string.Empty;
    [ProtoMember(24)] public float Rotation { get; set; }
    [ProtoMember(25)] public List<int> SupportedStages { get; set; } = [];
    [ProtoMember(26), System.ComponentModel.DefaultValue(1f)] public float Opacity { get; set; } = 1;
}

[ProtoContract]
public sealed class IsolationVideoSourceDescriptor
{
    [ProtoMember(12)] public bool IsDeterministic { get; set; }
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(3)] public List<string> PreferredExtensions { get; set; } = [];
    [ProtoMember(4)] public int ResultBitsPerPixel { get; set; }
    [ProtoMember(5)] public bool HasKnownResultBitsPerPixel { get; set; }
    [ProtoMember(6)] public long TotalFrames { get; set; }
    [ProtoMember(7)] public double Fps { get; set; }
    [ProtoMember(8)] public int Width { get; set; }
    [ProtoMember(9)] public int Height { get; set; }
    [ProtoMember(10)] public bool SupportsHdr { get; set; }
    [ProtoMember(11), System.ComponentModel.DefaultValue(true)] public bool AllowCachingResult { get; set; } = true;
}

[ProtoContract]
public sealed class IsolationCreateVideoSourceRequest
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public IsolationPayloadReference Source { get; set; } = new();
}

[ProtoContract]
public sealed class IsolationVideoSourceStateRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public uint Index { get; set; }
    [ProtoMember(3)] public bool EnableLock { get; set; }
    [ProtoMember(4)] public bool StrictMode { get; set; }
}

[ProtoContract]
public sealed class IsolationReadVideoFrameRequest
{
    [ProtoMember(1)] public IsolationVideoSourceStateRequest State { get; set; } = new();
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
}

[ProtoContract]
public sealed class IsolationVectorComponentRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string Json { get; set; } = string.Empty;
    [ProtoMember(3)] public string Name { get; set; } = string.Empty;
    [ProtoMember(4)] public string InstanceId { get; set; } = string.Empty;
    [ProtoMember(5)] public int Index { get; set; }
    [ProtoMember(6)] public Dictionary<string, IsolationValue> Parameters { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationVectorComponentDescriptor
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(3)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(4)] public string Name { get; set; } = string.Empty;
    [ProtoMember(5)] public string InstanceId { get; set; } = string.Empty;
    [ProtoMember(6)] public int Index { get; set; }
    [ProtoMember(7)] public Dictionary<string, IsolationValue> Parameters { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationVectorElementList
{
    [ProtoMember(1)] public List<IsolationVectorElement> Elements { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationVectorElement
{
    [ProtoMember(1)] public float RelativeX { get; set; }
    [ProtoMember(2)] public float RelativeY { get; set; }
    [ProtoMember(3)] public float BaseX { get; set; }
    [ProtoMember(4)] public float BaseY { get; set; }
    [ProtoMember(5)] public int LayerIndex { get; set; }
    [ProtoMember(6)] public float Rotation { get; set; }
    [ProtoMember(7)] public bool UseUniformScale { get; set; }
    [ProtoMember(8)] public List<IsolationVectorSegment> Segments { get; set; } = [];
    [ProtoMember(9)] public string SourceClipId { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationVectorSegment
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string Json { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationEffectInvokeRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public IsolationPayloadReference? Audio { get; set; }
    [ProtoMember(3)] public string Json { get; set; } = string.Empty;
    [ProtoMember(4)] public float Progress { get; set; }
    [ProtoMember(5)] public uint Value { get; set; }
    [ProtoMember(6)] public IsolationClipSnapshot? Clip { get; set; }
    [ProtoMember(7)] public int TargetWidth { get; set; }
    [ProtoMember(8)] public int TargetHeight { get; set; }
    [ProtoMember(9)] public int ChannelCount { get; set; }
    [ProtoMember(10)] public int SamplePerSecond { get; set; }
    [ProtoMember(11)] public int SampleCount { get; set; }
    [ProtoMember(12)] public IsolationEffectMutableState State { get; set; } = new();
    [ProtoMember(13)] public Dictionary<string, IsolationValue> DynamicValues { get; set; } = [];
    [ProtoMember(14)] public List<IsolationVectorElement> VectorElements { get; set; } = [];
    [ProtoIgnore] public Half HalfValue { get; set; }
    [ProtoMember(15)] private ushort HalfBits { get => BitConverter.HalfToUInt16Bits(HalfValue); set => HalfValue = BitConverter.UInt16BitsToHalf(value); }
    [ProtoMember(15)] public IsolationPayloadReference? RightAudio { get; set; }
    [ProtoMember(16)] public long SampleOffset { get; set; }
    [ProtoMember(17)] public long DurationSamples { get; set; }
    [ProtoMember(18)] public int TransformSide { get; set; }
    [ProtoMember(19)] public float ClipProgress { get; set; }
    [ProtoMember(20)] public Dictionary<string, IsolationAudioSamplesResponse> DynamicAudio { get; set; } = [];
    [ProtoMember(21)] public uint? SpeedClipLength { get; set; }
    [ProtoMember(22)] public uint? SpeedSourceLength { get; set; }
}

[ProtoContract]
public sealed class IsolationEffectInvokeResponse
{
    [ProtoMember(1)] public IsolationPayloadReference? Audio { get; set; }
    [ProtoMember(2)] public string Json { get; set; } = string.Empty;
    [ProtoMember(3)] public uint Value { get; set; }
    [ProtoMember(4)] public int TargetX { get; set; }
    [ProtoMember(5)] public int TargetY { get; set; }
    [ProtoMember(6)] public int TargetWidth { get; set; }
    [ProtoMember(7)] public int TargetHeight { get; set; }
    [ProtoMember(8)] public bool IsDelta { get; set; }
    [ProtoMember(9)] public float Rotation { get; set; }
    [ProtoMember(10), System.ComponentModel.DefaultValue(1f)] public float Opacity { get; set; } = 1;
}

[ProtoContract]
public sealed class IsolationResourceKindDescriptor
{
    [ProtoMember(1)] public string Kind { get; set; } = string.Empty;
    [ProtoMember(2)] public string DisplayName { get; set; } = string.Empty;
    [ProtoMember(3)] public string Icon { get; set; } = "□";
    [ProtoMember(4)] public string Description { get; set; } = string.Empty;
    [ProtoMember(5)] public string ActionHint { get; set; } = string.Empty;
    [ProtoMember(6)] public string CategoryDirectory { get; set; } = string.Empty;
    [ProtoMember(7)] public string DisplayNameKey { get; set; } = string.Empty;
    [ProtoMember(8)] public string DescriptionKey { get; set; } = string.Empty;
    [ProtoMember(9)] public int PayloadSchema { get; set; } = 1;
    [ProtoMember(10)] public string CanonicalPayloadPath { get; set; } = string.Empty;
    [ProtoMember(11)] public List<string> ImportExtensions { get; set; } = [];
    [ProtoMember(12)] public bool SupportsOpen { get; set; }
}

[ProtoContract]
public sealed class IsolationClipArgumentFieldDescriptor
{
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
    [ProtoMember(2)] public string DisplayName { get; set; } = string.Empty;
    [ProtoMember(3)] public string LocalizedNameKey { get; set; } = string.Empty;
    [ProtoMember(4)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(5)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(6)] public ulong FieldType { get; set; }
    [ProtoMember(7)] public string DefaultValue { get; set; } = string.Empty;
    [ProtoMember(8)] public string MinValue { get; set; } = string.Empty;
    [ProtoMember(9)] public string MaxValue { get; set; } = string.Empty;
    [ProtoMember(10)] public List<string> PresetOptions { get; set; } = [];
    [ProtoMember(11)] public string Remarks { get; set; } = string.Empty;
    [ProtoMember(12)] public bool IsDynamic { get; set; }
    [ProtoMember(13)] public int Evaluation { get; set; }
    [ProtoMember(14)] public bool HasPresetOptions { get; set; }
}

[ProtoContract]
public sealed class IsolationVirtualVideoSourceCatalogItem
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(3)] public bool IsDeterministic { get; set; }
    [ProtoMember(4)] public bool IsFrameIndependent { get; set; }
    [ProtoMember(5)] public bool IsResourceBound { get; set; }
    [ProtoMember(6)] public string ResourceKind { get; set; } = string.Empty;
    [ProtoMember(7)] public List<IsolationClipArgumentFieldDescriptor> ArgumentFields { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationCreateVirtualVideoSourceRequest
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationVirtualVideoSourceDescriptor
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(3)] public string FromPlugin { get; set; } = string.Empty;
    [ProtoMember(4)] public bool IsDeterministic { get; set; }
    [ProtoMember(5)] public bool IsFrameIndependent { get; set; }
    [ProtoMember(6)] public bool IsResourceBound { get; set; }
    [ProtoMember(7)] public string ResourceKind { get; set; } = string.Empty;
    [ProtoMember(8)] public List<IsolationClipArgumentFieldDescriptor> ArgumentFields { get; set; } = [];
}

[ProtoContract]
public sealed class IsolationResourceBindingDto
{
    [ProtoMember(1)] public string Scope { get; set; } = "global";
    [ProtoMember(2)] public string ResourceId { get; set; } = string.Empty;
    [ProtoMember(3)] public string Kind { get; set; } = string.Empty;
    [ProtoMember(4)] public string Name { get; set; } = string.Empty;
    [ProtoMember(5)] public string ContentHash { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class IsolationInitVirtualVideoSourceRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public int Width { get; set; }
    [ProtoMember(3)] public int Height { get; set; }
    [ProtoMember(4)] public int Fps { get; set; }
    [ProtoMember(5)] public uint TargetDuration { get; set; }
    [ProtoMember(6)] public int TargetPixelMode { get; set; }
    [ProtoMember(7)] public Dictionary<string, IsolationValue> Arguments { get; set; } = [];
    [ProtoMember(8)] public IsolationResourceBindingDto? BoundResource { get; set; }
    [ProtoMember(9)] public IsolationPayloadReference? ResourcePackagePayload { get; set; }
}

[ProtoContract]
public sealed class IsolationGenerateVirtualVideoFrameRequest
{
    [ProtoMember(1)] public long ObjectId { get; set; }
    [ProtoMember(2)] public uint Index { get; set; }
    [ProtoMember(3)] public bool HasAlpha { get; set; }
    [ProtoMember(4)] public Dictionary<string, IsolationValue> Arguments { get; set; } = [];
}
