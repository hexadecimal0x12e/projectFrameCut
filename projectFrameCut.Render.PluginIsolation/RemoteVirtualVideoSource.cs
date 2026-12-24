using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;

namespace projectFrameCut.Render.PluginIsolation;

public class RemoteVirtualVideoSource : IVirtualVideoSource
{
    protected readonly IPluginIsolationSession Session;
    protected readonly IsolationVirtualVideoSourceDescriptor Descriptor;
    private readonly IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> _argumentFields;
    private bool _disposed;

    public RemoteVirtualVideoSource(IPluginIsolationSession session, IsolationVirtualVideoSourceDescriptor descriptor)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _argumentFields = descriptor.ArgumentFields.ToDictionary(
            f => f.Id,
            ToClipArgumentFieldDescriptor,
            StringComparer.Ordinal);
    }

    public string TypeName => Descriptor.TypeName;
    public string FromPlugin => Descriptor.FromPlugin;
    public bool IsDeterministic => Descriptor.IsDeterministic;
    public bool IsFrameIndependent => Descriptor.IsFrameIndependent;
    public IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields => _argumentFields;

    public void Init(int width, int height, int fps, uint targetDuration, IPicture.PicturePixelMode targetPPB)
        => Init(width, height, fps, targetDuration, targetPPB, new Dictionary<string, object>());

    public void Init(
        int width,
        int height,
        int fps,
        uint targetDuration,
        IPicture.PicturePixelMode targetPPB,
        IReadOnlyDictionary<string, object> arguments)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IsolationPayloadLease? packageLease = null;
        IsolationResourceBindingDto? bindingDto = null;
        try
        {
            if (this is IResourceBoundVirtualSource resourceBound)
            {
                if (resourceBound.BoundResource is { IsValid: true } binding)
                {
                    bindingDto = new IsolationResourceBindingDto
                    {
                        Scope = binding.Scope,
                        ResourceId = binding.ResourceId.ToString("D"),
                        Kind = binding.Kind,
                        Name = binding.Name,
                        ContentHash = binding.ContentHash,
                    };
                }

                if (resourceBound.ResourcePackage is { Files.Count: > 0 } package)
                {
                    var kind = !string.IsNullOrWhiteSpace(package.Manifest.Kind)
                        ? package.Manifest.Kind
                        : resourceBound.ResourceKind;
                    var schema = package.Manifest.PayloadSchema > 0 ? package.Manifest.PayloadSchema : 1;
                    var name = !string.IsNullOrWhiteSpace(package.Manifest.Name)
                        ? package.Manifest.Name
                        : (resourceBound.BoundResource?.Name ?? TypeName);
                    var description = package.Manifest.Description ?? string.Empty;
                    var packageBytes = ProjectResourcePackageIO.BuildPackage(kind, schema, name, description, package.Files);
                    packageLease = Session.Payloads.PublishAsync(packageBytes, Session.PreferredPayloadKind).AsTask().GetAwaiter().GetResult();
                }
            }

            var request = new IsolationInitVirtualVideoSourceRequest
            {
                ObjectId = Descriptor.ObjectId,
                Width = width,
                Height = height,
                Fps = fps,
                TargetDuration = targetDuration,
                TargetPixelMode = (int)targetPPB,
                Arguments = ConvertArguments(arguments),
                BoundResource = bindingDto,
                ResourcePackagePayload = packageLease?.Reference,
            };

            Invoke<IsolationInitVirtualVideoSourceRequest, EmptyResponse>(
                RenderOperation.IsolationInitVirtualVideoSource,
                request);
        }
        finally
        {
            if (packageLease is not null)
            {
                try { packageLease.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            }
        }
    }

    public IPicture Generate(uint index, bool hasAlpha)
        => Generate(index, hasAlpha, new Dictionary<string, object>());

    public IPicture Generate(uint index, bool hasAlpha, IReadOnlyDictionary<string, object> arguments)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var response = Invoke<IsolationGenerateVirtualVideoFrameRequest, IsolationPictureResponse>(
            RenderOperation.IsolationGenerateVirtualVideoFrame,
            new IsolationGenerateVirtualVideoFrameRequest
            {
                ObjectId = Descriptor.ObjectId,
                Index = index,
                HasAlpha = hasAlpha,
                Arguments = ConvertArguments(arguments),
            });
        try
        {
            return PicturePayloadCodec.ReadAsync(response.Picture, Session.Payloads).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            Session.Payloads.ReleaseAsync(response.Picture).AsTask().GetAwaiter().GetResult();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Descriptor.ObjectId != 0)
        {
            try
            {
                Invoke<IsolationReleaseObjectRequest, EmptyResponse>(
                    RenderOperation.IsolationReleaseObject,
                    new IsolationReleaseObjectRequest { ObjectId = Descriptor.ObjectId });
            }
            catch { }
        }
        GC.SuppressFinalize(this);
    }

    private TResponse Invoke<TRequest, TResponse>(RenderOperation operation, TRequest request)
        => Session.InvokeAsync<TRequest, TResponse>(operation, request).AsTask().GetAwaiter().GetResult();

    private static Dictionary<string, IsolationValue> ConvertArguments(IReadOnlyDictionary<string, object>? arguments)
    {
        var result = new Dictionary<string, IsolationValue>(StringComparer.Ordinal);
        if (arguments is null) return result;
        foreach (var (key, value) in arguments)
            result[key] = IsolationValueConverter.FromObject(value);
        return result;
    }

    internal static IsolationClipArgumentFieldDescriptor ToIsolationField(ClipArgumentFieldDescriptor field) => new()
    {
        Id = field.Id,
        DisplayName = field.DisplayName ?? string.Empty,
        LocalizedNameKey = field.LocalizedNameKey ?? string.Empty,
        TypeName = field.TypeName,
        FromPlugin = field.FromPlugin,
        FieldType = (ulong)field.FieldType,
        DefaultValue = field.DefaultValue,
        MinValue = field.MinValue,
        MaxValue = field.MaxValue,
        HasPresetOptions = field.PresetOptions is not null,
        PresetOptions = field.PresetOptions is null ? [] : [.. field.PresetOptions],
        Remarks = field.Remarks ?? string.Empty,
        IsDynamic = field.IsDynamic,
        Evaluation = (int)field.Evaluation,
    };

    internal static ClipArgumentFieldDescriptor ToClipArgumentFieldDescriptor(IsolationClipArgumentFieldDescriptor field)
    {
        var fieldType = (EffectArgumentFieldType)field.FieldType;
        var storageKey = "VirtualSourceArg." + field.Id;
        ClipArgumentFieldDescriptor descriptor = null!;
        descriptor = new ClipArgumentFieldDescriptor
        {
            Id = field.Id,
            DisplayName = string.IsNullOrEmpty(field.DisplayName) ? null : field.DisplayName,
            LocalizedNameKey = string.IsNullOrEmpty(field.LocalizedNameKey) ? null : field.LocalizedNameKey,
            TypeName = field.TypeName,
            FromPlugin = field.FromPlugin,
            FieldType = fieldType,
            DefaultValue = field.DefaultValue,
            MinValue = field.MinValue,
            MaxValue = field.MaxValue,
            PresetOptions = field.HasPresetOptions ? [.. field.PresetOptions] : null,
            Remarks = string.IsNullOrEmpty(field.Remarks) ? null : field.Remarks,
            IsDynamic = field.IsDynamic,
            Evaluation = (ClipArgumentEvaluation)field.Evaluation,
            ReadValue = clip =>
            {
                if (clip?.ExtraData is { } extra && extra.TryGetValue(storageKey, out var raw) && raw is not null)
                    return EffectFieldTypes.ConvertInput(fieldType, raw) ?? raw;
                return EffectFieldTypes.DefaultValue(descriptor)
                    ?? EffectFieldTypes.ConvertInput(fieldType, field.DefaultValue)
                    ?? field.DefaultValue;
            },
            WriteValue = (clip, value) =>
            {
                (clip.ExtraData ??= new())[storageKey] = EffectFieldTypes.ConvertInput(fieldType, value) ?? value;
            },
        };
        return descriptor;
    }
}

public sealed class RemoteResourceBoundVirtualVideoSource : RemoteVirtualVideoSource, IResourceBoundVirtualVideoSource
{
    public RemoteResourceBoundVirtualVideoSource(
        IPluginIsolationSession session,
        IsolationVirtualVideoSourceDescriptor descriptor)
        : base(session, descriptor)
    {
    }

    public string ResourceKind => Descriptor.ResourceKind;
    public ProjectResourceBinding? BoundResource { get; set; }
    public ProjectResourcePackageContent? ResourcePackage { get; set; }
}
