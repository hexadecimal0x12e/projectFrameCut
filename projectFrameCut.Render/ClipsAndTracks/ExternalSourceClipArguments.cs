using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.ClipsAndTracks;

/// <summary>
/// Bridges the bindable parameter schema of an external (assembly/RPC) media source into the
/// <c>Source.*</c> argument fields of the clip that plays that source.
/// </summary>
public static class ExternalSourceClipArguments
{
    public const string Prefix = "Source.";
    public const string StoragePrefix = "__ExternalSource_";

    public static IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> CreateFields(IReadOnlyList<IsolationFieldDescriptor> fields)
    {
        var result = new Dictionary<string, ClipArgumentFieldDescriptor>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var descriptor = new ClipArgumentFieldDescriptor
            {
                Id = Prefix + field.Id,
                TypeName = field.TypeName,
                FromPlugin = field.FromPlugin,
                FieldType = (EffectArgumentFieldType)field.FieldType,
                DefaultValue = field.DefaultValue,
                MinValue = field.MinimumValue,
                MaxValue = field.MaximumValue,
                PresetOptions = field.PresetOptions.ToArray(),
                Remarks = field.Remarks,
                IsDynamic = field.IsDynamic,
                Evaluation = ClipArgumentEvaluation.Automatic,
            };
            result[descriptor.Id] = descriptor with
            {
                ReadValue = clip => ReadValue(clip, descriptor),
                WriteValue = (clip, value) => WriteValue(clip, descriptor, value),
            };
        }
        return result;
    }

    public static IReadOnlyList<IsolationFieldDescriptor>? GetVideoSourceFields(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (ProjectExternalVideoSource.TryGetDescriptor(path, out var project)) return project.Fields;
        return RemoteRpcVideoSource.TryGetDescriptor(path, out var rpc) ? rpc.Fields : null;
    }

    public static IReadOnlyList<IsolationFieldDescriptor>? GetAudioSourceFields(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (ProjectExternalAudioSource.TryGetDescriptor(path, out var project)) return project.Fields;
        return RemoteRpcAudioSource.TryGetDescriptor(path, out var rpc) ? rpc.Fields : null;
    }

    /// <summary>Reads the current <c>Source.*</c> values of <paramref name="clip"/> without the prefix.</summary>
    public static Dictionary<string, object> ReadArguments(IClip clip)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (id, field) in clip.ArgumentFields)
            if (id.StartsWith(Prefix, StringComparison.Ordinal) && field.ReadValue is not null)
                result[id[Prefix.Length..]] = field.ReadValue(clip);
        return result;
    }

    private static object ReadValue(IClip clip, ClipArgumentFieldDescriptor field)
    {
        var stored = clip.ExtraData?.GetValueOrDefault(StorageKey(field.Id));
        if (stored is not null && EffectFieldTypes.ConvertInput(field.FieldType, stored) is { } converted) return converted;
        return EffectFieldTypes.DefaultValue(field) ?? string.Empty;
    }

    private static void WriteValue(IClip clip, ClipArgumentFieldDescriptor field, object value)
    {
        clip.ExtraData ??= new();
        clip.ExtraData[StorageKey(field.Id)] = EffectFieldTypes.ConvertInput(field.FieldType, value) ?? value;
    }

    private static string StorageKey(string id) => StoragePrefix + id[Prefix.Length..];
}
