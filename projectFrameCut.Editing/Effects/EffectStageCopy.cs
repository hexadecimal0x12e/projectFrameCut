using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class EffectStageCopyResult
{
    public EffectProviderJSONStructure[] TargetProviders { get; set; } = [];
    public Dictionary<string, object?> MetadataChanges { get; set; } = [];
}

internal sealed partial class EffectEditingService
{
    private const string EffectGroupsMetadataKey = "__EffectGroups_v1__";
    private const string VariableMetadataPrefix = "__EffectVariables_";
    private const string VariableIdKey = "VariableId";

    internal EffectStageCopyResult CopyStage(ClipDraftDTO source, ClipDraftDTO target, EffectStage stage,
        IReadOnlyCollection<EffectStage>? targetSupportedStages)
    {
        if (!_runtime.IsAvailable) throw new InvalidOperationException(_runtime.UnavailableReason ?? "The effect provider runtime is unavailable.");
        if (!Enum.IsDefined(stage)) throw new ArgumentException("Invalid effect stage.");
        if (source.Id == target.Id) throw new ArgumentException("The source and target clips must be different.");
        var stages = targetSupportedStages is { Count: > 0 } ? targetSupportedStages : GetFallbackSupportedStages(target);
        if (!stages.Contains(stage)) throw new ArgumentException($"Clip {target.Id} does not support effect stage '{stage}'.");

        var sourceStructures = (source.EffectProviders ?? [])
            .Where(p => p.Stage == stage && !IsClipArgumentsProvider(p.TypeName)).ToArray();
        var restored = _runtime.RestoreProviders(source.EffectProviders, out _);
        var sourceProviders = new Dictionary<Guid, IEffectProvider>();
        foreach (var structure in sourceStructures)
        {
            if (!restored.TryGetValue(structure.Id, out var provider))
                throw new InvalidOperationException(
                    $"Effect provider type '{structure.TypeName}' from the source stage '{stage}' could not be restored.");
            sourceProviders[structure.Id] = provider;
        }
        if (sourceProviders.Count != sourceStructures.Length)
            throw new InvalidOperationException("Some effect providers in the source stage could not be restored.");

        var selectionTarget = GetSelectionTarget(stage, target.ClipType, !string.IsNullOrWhiteSpace(target.BindedSoundTrack));
        var effectTarget = GetEffectTarget(target.ClipType, SupportsNativeEffects(target));
        foreach (var provider in sourceProviders.Values)
            if (!CanTargetOwnProvider(provider, selectionTarget, effectTarget, stage))
                throw new ArgumentException(
                    $"Effect provider type '{provider.TypeName}' from the source stage '{stage}' cannot be applied to clip {target.Id} ({target.ClipType}).");

        var targetStructures = target.EffectProviders ?? [];
        var removedIds = targetStructures
            .Where(p => p.Stage == stage && !IsClipArgumentsProvider(p.TypeName))
            .Select(p => p.Id).ToHashSet();
        var remaining = targetStructures.Where(p => !removedIds.Contains(p.Id)).ToList();
        foreach (var provider in remaining) ClearReferencesTo(provider, removedIds);

        var occupiedIds = targetStructures.Select(p => p.Id).ToHashSet();
        var remainingIds = remaining.Select(p => p.Id).ToHashSet();
        var idMap = sourceProviders.Keys.ToDictionary(id => id, _ => NewProviderId(occupiedIds));
        var variableMap = new Dictionary<Guid, Guid>();
        foreach (var (oldId, provider) in sourceProviders.ToArray())
        {
            if (!IsVariableProvider(provider.TypeName)) continue;
            var variableId = ReadGuid(provider.MetaData, VariableIdKey) ?? oldId;
            if (!variableMap.ContainsKey(variableId)) variableMap[variableId] = Guid.NewGuid();
        }

        foreach (var (oldId, provider) in sourceProviders.ToArray())
        {
            provider.Id = idMap[oldId];
            if (IsVariableProvider(provider.TypeName))
            {
                var variableId = ReadGuid(provider.MetaData, VariableIdKey) ?? oldId;
                if (variableMap.TryGetValue(variableId, out var mapped))
                    (provider.MetaData ??= new())[VariableIdKey] = mapped.ToString();
            }
            if (provider is IClipValueEndpointProvider endpoint && endpoint.SourceClipId == source.Id
                && idMap.TryGetValue(endpoint.SourceEndpointId, out var mappedEndpoint))
            {
                endpoint.SourceClipId = target.Id;
                endpoint.SourceEndpointId = mappedEndpoint;
            }
            RemapBindings(provider, idMap, remainingIds);
        }

        var copies = sourceProviders.Values.Select(_runtime.SerializeProvider).ToArray();
        var finalProviders = remaining.Concat(copies).ToArray();
        var finalIds = finalProviders.Select(p => p.Id).ToHashSet();
        var metadataChanges = new Dictionary<string, object?>();
        var targetMetadata = target.MetaData ??= new();
        var sourceMetadata = source.MetaData ?? [];

        // Replace the groups of the copied stage while keeping unrelated target groups usable.
        var targetGroups = ReadGroups(targetMetadata);
        PruneGroups(targetGroups, finalIds);
        var sourceGroups = ReadGroups(sourceMetadata);
        var copiedSourceGroups = new List<EffectGroup>();
        foreach (var group in sourceGroups)
        {
            var members = Members(group, sourceGroups);
            if (members.Count > 0 && members.All(idMap.ContainsKey)) copiedSourceGroups.Add(group);
        }
        var groupIds = copiedSourceGroups.ToDictionary(g => g.Id, _ => Guid.NewGuid());
        var groups = targetGroups.Concat(copiedSourceGroups.Select(g => RemapGroup(g, groupIds, idMap))).ToList();
        SetMetadata(targetMetadata, EffectGroupsMetadataKey,
            groups.Count == 0 ? null : JsonSerializer.SerializeToElement(groups), metadataChanges);

        // Variables are defined per stage; replace the target definitions with the copied ones.
        var variablePrefix = $"{VariableMetadataPrefix}{stage}_";
        foreach (var key in targetMetadata.Keys.Where(k => k.StartsWith(variablePrefix, StringComparison.Ordinal)).ToArray())
            SetMetadata(targetMetadata, key, null, metadataChanges);
        foreach (var (key, value) in sourceMetadata.Where(p => p.Key.StartsWith(variablePrefix, StringComparison.Ordinal)))
        {
            var definitions = RemapVariableDefinitions(value, variableMap);
            if (definitions is not null) SetMetadata(targetMetadata, key, definitions, metadataChanges);
        }

        Logger.Log($"Copied effect stage {stage} from clip {source.Id} to clip {target.Id} ({copies.Length} providers).", "info");
        return new() { TargetProviders = finalProviders, MetadataChanges = metadataChanges };
    }

    private static bool CanTargetOwnProvider(IEffectProvider provider, EffectTarget selectionTarget,
        EffectTarget effectTarget, EffectStage stage)
    {
        if (!provider.SupportsStage(stage)) return false;
        if (provider.TypeOfEffect == EffectType.Transform)
            return selectionTarget.HasFlag(EffectTarget.Transform);
        if (provider is RenderOutputProvider or AudioOutputProvider or IClipValueEndpointProvider) return true;
        if (provider.Target.HasFlag(EffectTarget.Pipeline) || provider.Target.HasFlag(EffectTarget.ValueProvider)
            || provider.Target.HasFlag(EffectTarget.InternalUse)) return true;
        if (IsVariableProvider(provider.TypeName)) return true;
        if (AreTargetsCompatible(provider.Target, selectionTarget)) return true;
        return effectTarget != EffectTarget.NotSpecified && AreTargetsCompatible(provider.Target, effectTarget);
    }

    private static IReadOnlyList<EffectStage> GetFallbackSupportedStages(ClipDraftDTO clip)
    {
        if (clip.ClipType == ClipMode.AudioClip) return EffectStages.Audio;
        if (clip.ClipType is ClipMode.TextClip or ClipMode.SubtitleClip) return EffectStages.Text;
        if (clip.ClipType is ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip) return EffectStages.Vector;
        return SupportsNativeEffects(clip) ? EffectStages.VectorImage : EffectStages.Picture;
    }

    private static bool SupportsNativeEffects(ClipDraftDTO clip) => clip.ClipType is ClipMode.TextClip or ClipMode.SubtitleClip
        or ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip
        || clip.ClipType == ClipMode.PhotoClip && (clip.TypeName == "VectorPhotoClip"
            || string.Equals(Path.GetExtension(clip.FilePath), ".svg", StringComparison.OrdinalIgnoreCase));

    private static bool IsClipArgumentsProvider(string? typeName)
        => typeName is ClipArgumentProvider.ProviderTypeName or ClipArgumentProvider.LegacyProviderTypeName;

    private static bool IsVariableProvider(string? typeName) => typeName is "EffectVariableRead" or "EffectVariableWrite";

    private static Guid NewProviderId(HashSet<Guid> occupied)
    {
        Guid id;
        do { id = Guid.NewGuid(); } while (!occupied.Add(id));
        return id;
    }

    private static void RemapBindings(IEffectProvider provider, IReadOnlyDictionary<Guid, Guid> idMap,
        IReadOnlySet<Guid> remainingIds)
    {
        if (provider.AnchorsBindingState is not { Count: > 0 } state) return;
        foreach (var key in state.Keys.ToArray())
        {
            if (EffectProviderAnchorExtensions.IsOutputBindingKey(key)) continue;
            var value = state[key];
            if (string.IsNullOrWhiteSpace(value) || value == IEffectProvider.InputAnchorGUID.ToString()
                || value == IEffectProvider.NoConnectionGUID.ToString() || ValueProviderFrameContext.IsBuiltInSource(value)) continue;
            if (!EffectProviderOutputExtensions.TryParseOutputSourceId(value, out var sourceId, out var outputId)) continue;
            if (idMap.TryGetValue(sourceId, out var mapped))
                state[key] = outputId is null ? mapped.ToString() : EffectProviderOutputExtensions.CreateOutputSourceId(mapped, outputId);
            else if (!remainingIds.Contains(sourceId))
                state[key] = IEffectProvider.NoConnectionGUID.ToString();
        }
    }

    private static void ClearReferencesTo(EffectProviderJSONStructure provider, IReadOnlySet<Guid> removedIds)
    {
        if (provider.AnchorsBindingState is not { Count: > 0 } state) return;
        foreach (var key in state.Keys.ToArray())
        {
            if (EffectProviderAnchorExtensions.IsOutputBindingKey(key)) continue;
            if (EffectProviderOutputExtensions.TryParseOutputSourceId(state[key], out var sourceId, out _)
                && removedIds.Contains(sourceId))
                state[key] = IEffectProvider.NoConnectionGUID.ToString();
        }
    }

    private static Guid? ReadGuid(Dictionary<string, object>? metadata, string key)
    {
        if (metadata?.TryGetValue(key, out var value) != true) return null;
        if (value is Guid guid) return guid;
        return Guid.TryParse(value?.ToString(), out var parsed) ? parsed : null;
    }

    private static List<EffectGroup> ReadGroups(Dictionary<string, object> metadata)
    {
        if (!metadata.TryGetValue(EffectGroupsMetadataKey, out var value) || value is null) return [];
        var json = value is string text ? text : JsonSerializer.Serialize(value);
        return JsonSerializer.Deserialize<List<EffectGroup>>(json) ?? [];
    }

    private static HashSet<Guid> Members(EffectGroup group, IReadOnlyList<EffectGroup> groups)
    {
        var ids = new HashSet<Guid>();
        var visited = new HashSet<Guid>();
        void Visit(EffectGroup current)
        {
            if (!visited.Add(current.Id)) return;
            ids.UnionWith(current.ProviderIds);
            foreach (var id in current.ChildGroupIds)
                if (groups.FirstOrDefault(g => g.Id == id) is { } child) Visit(child);
        }
        Visit(group);
        return ids;
    }

    private static void PruneGroups(List<EffectGroup> groups, IReadOnlySet<Guid> providerIds)
    {
        foreach (var group in groups)
        {
            group.ProviderIds.RemoveAll(id => !providerIds.Contains(id));
            group.Ports.RemoveAll(p => !providerIds.Contains(p.ProviderId));
        }
        while (true)
        {
            var empty = groups.Where(g => g.ProviderIds.Count == 0 && g.ChildGroupIds.Count == 0)
                .Select(g => g.Id).ToHashSet();
            if (empty.Count == 0) break;
            groups.RemoveAll(g => empty.Contains(g.Id));
            foreach (var group in groups) group.ChildGroupIds.RemoveAll(empty.Contains);
        }
    }

    private static EffectGroup RemapGroup(EffectGroup group, IReadOnlyDictionary<Guid, Guid> groupIds,
        IReadOnlyDictionary<Guid, Guid> providerIds) => new()
    {
        Id = groupIds[group.Id],
        Name = group.Name,
        Collapsed = group.Collapsed,
        X = group.X,
        Y = group.Y,
        ProviderIds = group.ProviderIds.Where(providerIds.ContainsKey).Select(id => providerIds[id]).ToList(),
        ChildGroupIds = group.ChildGroupIds.Where(groupIds.ContainsKey).Select(id => groupIds[id]).ToList(),
        Ports = group.Ports.Where(p => providerIds.ContainsKey(p.ProviderId)).Select(p => new EffectGroupPort
        {
            ProviderId = providerIds[p.ProviderId], FieldId = p.FieldId, Name = p.Name, IsInput = p.IsInput,
        }).ToList(),
    };

    private static JsonArray? RemapVariableDefinitions(object? value, IReadOnlyDictionary<Guid, Guid> variableMap)
    {
        if (JsonSerializer.SerializeToNode(value) is not JsonArray array) return null;
        var result = new JsonArray();
        foreach (var item in array)
        {
            if (item is not JsonObject obj) continue;
            var idKey = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, "Id", StringComparison.OrdinalIgnoreCase));
            if (idKey is null || !Guid.TryParse(obj[idKey]?.ToString(), out var id)
                || !variableMap.TryGetValue(id, out var mapped)) continue;
            var copy = obj.DeepClone().AsObject();
            copy[idKey] = mapped.ToString();
            result.Add(copy);
        }
        return result.Count > 0 ? result : null;
    }

    private static void SetMetadata(Dictionary<string, object> metadata, string key, object? value,
        Dictionary<string, object?> changes)
    {
        if (value is null) metadata.Remove(key);
        else metadata[key] = value;
        changes[key] = value;
    }
}
