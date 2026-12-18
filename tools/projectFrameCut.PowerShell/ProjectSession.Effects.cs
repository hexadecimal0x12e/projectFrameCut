using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

internal sealed partial class ProjectSession
{
    private const string NoConnection = "00001234-5678-90ab-cdef-012345678900";
    private const string InputAnchor = "00000000-0000-0000-0000-000000000000";
    private const string OutputAnchor = "ffffffff-ffff-ffff-ffff-ffffffffffff";
    private const string InputKey = "__Input__";
    private const string OutputKey = "__Output__";
    private const string OutputFieldKey = "__OutputField__";
    private const string EffectGroupsKey = "__EffectGroups_v1__";

    #region providers

    private JsonArray Providers(JsonObject clip)
        => ProjectDocument.GetArray(clip, "EffectProviders") ?? (JsonArray)(clip["EffectProviders"] = new JsonArray());

    private JsonObject? FindProvider(JsonObject clip, Guid id)
        => id == Guid.Empty ? null : Providers(clip).OfType<JsonObject>().FirstOrDefault(provider => ProjectDocument.GetGuid(provider, "Id") == id);

    private EffectCapability? Capability(string? typeName)
        => typeName is null ? null : Catalog().Effects.FirstOrDefault(effect => effect.TypeName.Equals(typeName, StringComparison.Ordinal));

    private static int StageValue(string? stage) => stage switch
    {
        "Text" => 100,
        "VectorContent" => 101,
        "SourceReplacement" => 102,
        "Render" or null or "" => 103,
        "Composition" => 104,
        "SpeedVariance" => 105,
        "Parameters" => 106,
        _ => 103,
    };

    private static string StageName(JsonObject provider) => ProjectDocument.GetInt(provider, "Stage", 103) switch
    {
        100 => "Text",
        101 => "VectorContent",
        102 => "SourceReplacement",
        103 => "Render",
        104 => "Composition",
        105 => "SpeedVariance",
        106 => "Parameters",
        _ => "Render",
    };

    private static int StageValueOf(JsonObject provider) => ProjectDocument.GetInt(provider, "Stage", 103);

    private object GetEffectProviderTypes()
    {
        var name = S("Name");
        return Catalog().Effects
            .Where(effect => string.IsNullOrEmpty(name) || effect.TypeName.Contains(name, StringComparison.OrdinalIgnoreCase)
                || (effect.Name ?? "").Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(effect => new
            {
                TypeName = effect.TypeName,
                Name = effect.Name,
                FromPlugin = effect.PluginId,
                EffectType = effect.EffectType,
                Target = effect.Target,
                SupportedStages = effect.SupportedStages,
                Fields = effect.Fields.Select(FieldSnapshot).ToArray(),
            }).ToArray();
    }

    private static object FieldSnapshot(FieldCapability field) => new
    {
        FieldId = field.Id,
        FieldType = field.TypeName,
        Value = (object?)null,
        field.DefaultValue,
        field.MinValue,
        field.MaxValue,
        field.DisplayName,
        field.Remarks,
        field.PresetOptions,
        field.IsDynamic,
    };

    private object GetEffectProviderFields()
    {
        var typeName = ReqS("TypeName");
        var capability = Catalog().Effects.FirstOrDefault(effect => effect.TypeName.Equals(typeName, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException("Effect provider type not found.");
        return capability.Fields.Select(FieldSnapshot).ToArray();
    }

    private object GetClipEffectProviders()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var providerId = GNull("ProviderId");
        var typeName = S("TypeName");
        return Providers(clip).OfType<JsonObject>()
            .Where(provider => providerId is null || ProjectDocument.GetGuid(provider, "Id") == providerId)
            .Where(provider => string.IsNullOrEmpty(typeName) || string.Equals(ProjectDocument.GetString(provider, "TypeName"), typeName, StringComparison.Ordinal))
            .Select(provider => ProviderSnapshot(ProjectDocument.GetGuid(clip, "Id"), provider)).ToArray();
    }

    private object ProviderSnapshot(Guid clipId, JsonObject provider)
    {
        var capability = Capability(ProjectDocument.GetString(provider, "TypeName"));
        var fields = ProviderFields(provider, capability);
        var outputField = ProjectDocument.GetObject(provider, "AnchorsBindingState") is { } state
            && ProjectDocument.GetString(state, OutputFieldKey) is { Length: > 0 } finalOutput ? finalOutput : OutputKey;
        var inputSource = ProjectDocument.GetObject(provider, "AnchorsBindingState") is { } bindings
            ? ProjectDocument.GetString(bindings, InputKey) : null;
        return new
        {
            ClipId = clipId,
            ProviderId = ProjectDocument.GetGuid(provider, "Id"),
            Name = ProjectDocument.GetString(provider, "Name"),
            TypeName = ProjectDocument.GetString(provider, "TypeName"),
            FromPlugin = ProjectDocument.GetString(provider, "FromPlugin"),
            Enabled = ProjectDocument.GetBool(provider, "Enabled", true),
            Target = capability?.Target,
            EffectType = capability?.EffectType,
            InputProviderId = inputSource is null || inputSource == NoConnection ? null
                : Guid.TryParse(inputSource, out var inputId) ? inputId : (Guid?)null,
            IsFinalOutput = ProjectDocument.GetObject(provider, "AnchorsBindingState") is { } output
                && ProjectDocument.GetString(output, OutputKey) == OutputAnchor,
            OutputFieldId = outputField,
            Fields = fields,
            InFields = fields,
            OutFields = new[] { new { FieldId = outputField, FieldType = "Any", Value = (object?)null } },
            AnchorsBindingState = ProjectDocument.GetObject(provider, "AnchorsBindingState"),
            MetaData = ProjectDocument.GetObject(provider, "MetaData"),
            Stage = StageName(provider),
            SupportsImplementTypes = Array.Empty<string>(),
            SupportsKeyFrames = false,
        };
    }

    private object[] ProviderFields(JsonObject provider, EffectCapability? capability)
    {
        var staticFields = ProjectDocument.GetObject(provider, "StaticFields");
        var bindings = ProjectDocument.GetObject(provider, "AnchorsBindingState");
        var result = new List<object>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (capability is not null)
            foreach (var field in capability.Fields)
            {
                known.Add(field.Id);
                result.Add(new
                {
                    FieldId = field.Id,
                    FieldType = field.TypeName,
                    Value = ProjectDocument.ReadNode(staticFields?[field.Id]),
                    field.DefaultValue,
                    field.MinValue,
                    field.MaxValue,
                    field.PresetOptions,
                    field.Remarks,
                    field.IsDynamic,
                    BoundSourceId = ProjectDocument.GetString(bindings, field.Id),
                });
            }
        if (staticFields is not null)
            foreach (var (key, value) in staticFields)
                if (!known.Contains(key))
                    result.Add(new { FieldId = key, FieldType = "Any", Value = ProjectDocument.ReadNode(value), DefaultValue = (string?)null,
                        MinValue = (string?)null, MaxValue = (string?)null, PresetOptions = (string[]?)null, Remarks = (string?)null,
                        IsDynamic = false, BoundSourceId = ProjectDocument.GetString(bindings, key) });
        return result.ToArray();
    }

    private JsonObject NewProvider(string typeName, string? name, bool enabled, string? stage)
    {
        var capability = Capability(typeName) ?? throw new KeyNotFoundException($"Effect provider type '{typeName}' is unavailable.");
        var stageName = stage ?? (capability.SupportedStages.FirstOrDefault() ?? "Render");
        return new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["TypeName"] = capability.TypeName,
            ["FromPlugin"] = capability.PluginId,
            ["Name"] = name ?? capability.Name ?? capability.TypeName,
            ["Enabled"] = enabled,
            ["Stage"] = StageValue(stageName),
            ["AnchorsBindingState"] = new JsonObject(),
            ["StaticFields"] = new JsonObject(),
            ["MetaData"] = new JsonObject(),
        };
    }

    private object AddClipEffectProvider()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = NewProvider(ReqS("TypeName"), S("Name"), B("Enabled", true), S("Stage"));
        if (Fields() is { } fields) ApplyProviderFields(provider, fields, reset: false);
        if (Has("InputProviderId")) SetBinding(provider, InputKey, G("InputProviderId"));
        if (B("IsFinalOutput")) SetFinalOutput(Providers(clip), provider, outputField: null);
        else if (!B("NoAutoConnect")) AutoConnect(Providers(clip), provider);
        if (ProjectDocument.GetObject(_p, "Metadata") is { } metadata)
            foreach (var (key, value) in metadata)
            {
                var data = ProjectDocument.GetObject(provider, "MetaData") ?? (JsonObject)(provider["MetaData"] = new JsonObject());
                if (value is null) data.Remove(key);
                else data[key] = value.DeepClone();
            }
        Providers(clip).Add(provider);
        Commit();
        return ProviderSnapshot(ProjectDocument.GetGuid(clip, "Id"), provider);
    }

    private object SetClipEffectProvider()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = FindProvider(clip, G("ProviderId")) ?? throw new KeyNotFoundException("Effect provider not found.");
        if (Has("Name")) provider["Name"] = S("Name") ?? "";
        if (Has("Enabled")) provider["Enabled"] = B("Enabled");
        if (Has("Stage")) provider["Stage"] = StageValue(ReqS("Stage"));
        if (Fields() is { } fields) ApplyProviderFields(provider, fields, B("ResetToDefaults"));
        if (B("ResetToDefaults")) provider["StaticFields"] = new JsonObject();
        if (Has("InputProviderId")) SetBinding(provider, InputKey, G("InputProviderId"));
        if (B("IsFinalOutput")) SetFinalOutput(Providers(clip), provider, null);
        if (ProjectDocument.GetObject(_p, "Metadata") is { } metadata)
        {
            var data = ProjectDocument.GetObject(provider, "MetaData") ?? (JsonObject)(provider["MetaData"] = new JsonObject());
            foreach (var (key, value) in metadata)
            {
                if (value is null) data.Remove(key);
                else data[key] = value.DeepClone();
            }
        }
        Commit();
        return ProviderSnapshot(ProjectDocument.GetGuid(clip, "Id"), provider);
    }

    private object? RemoveClipEffectProvider()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var id = G("ProviderId");
        var providers = Providers(clip);
        var provider = FindProvider(clip, id) ?? throw new KeyNotFoundException("Effect provider not found.");
        providers.Remove(provider);
        foreach (var target in providers.OfType<JsonObject>()) ClearReferences(target, id);
        PruneGroups(clip, providers);
        Commit();
        return null;
    }

    private object CopyClipEffectStage()
    {
        var sourceId = G("ClipId");
        var targetId = G("TargetClipId");
        if (sourceId == targetId) throw new ArgumentException("The source and target clips must be different.");
        var source = Document.RequireClip(sourceId);
        var target = Document.RequireEditableClip(targetId);
        var targetClipType = Document.FindRealSoundTrack(targetId) is not null
            ? (int)ClipType.AudioClip : ProjectDocument.GetInt(target, "ClipType");
        var stageName = StageName(new JsonObject { ["Stage"] = StageValue(S("Stage")) });
        var stage = StageValue(stageName);
        var sourceProviders = Providers(source).OfType<JsonObject>()
            .Where(provider => StageValueOf(provider) == stage && !IsClipArgumentsType(ProjectDocument.GetString(provider, "TypeName")))
            .ToList();
        if (!CanTargetReceiveStage(target, targetClipType, stageName, sourceProviders))
            throw new ArgumentException($"Clip {targetId} cannot own all effect node types from clip {sourceId} at stage '{stageName}'.");

        var targetProviders = Providers(target);
        var removedIds = targetProviders.OfType<JsonObject>()
            .Where(provider => StageValueOf(provider) == stage && !IsClipArgumentsType(ProjectDocument.GetString(provider, "TypeName")))
            .Select(provider => ProjectDocument.GetGuid(provider, "Id")).ToHashSet();
        foreach (var provider in targetProviders.OfType<JsonObject>().ToArray())
            if (removedIds.Contains(ProjectDocument.GetGuid(provider, "Id"))) targetProviders.Remove(provider);
        foreach (var provider in targetProviders.OfType<JsonObject>())
            foreach (var removed in removedIds) ClearReferences(provider, removed);

        var occupiedIds = targetProviders.OfType<JsonObject>().Select(provider => ProjectDocument.GetGuid(provider, "Id")).ToHashSet();
        var remainingIds = new HashSet<Guid>(occupiedIds);
        var idMap = new Dictionary<Guid, Guid>();
        foreach (var provider in sourceProviders)
        {
            var id = ProjectDocument.GetGuid(provider, "Id");
            if (id == Guid.Empty || !idMap.TryAdd(id, NewId(occupiedIds)))
                throw new InvalidDataException("The source stage contains duplicate or empty effect provider IDs.");
        }
        var variableMap = new Dictionary<Guid, Guid>();
        foreach (var provider in sourceProviders)
        {
            if (ProjectDocument.GetString(provider, "TypeName") is not ("EffectVariableRead" or "EffectVariableWrite")) continue;
            var variable = ReadGuid(ProjectDocument.GetObject(provider, "MetaData"), "VariableId") ?? ProjectDocument.GetGuid(provider, "Id");
            variableMap.TryAdd(variable, Guid.NewGuid());
        }
        foreach (var provider in sourceProviders)
        {
            var oldId = ProjectDocument.GetGuid(provider, "Id");
            var copy = (JsonObject)provider.DeepClone();
            copy["Id"] = idMap[oldId].ToString("D");
            var typeName = ProjectDocument.GetString(copy, "TypeName");
            if (typeName is "EffectVariableRead" or "EffectVariableWrite")
            {
                var meta = ProjectDocument.GetObject(copy, "MetaData") ?? (JsonObject)(copy["MetaData"] = new JsonObject());
                var variable = ReadGuid(meta, "VariableId") ?? oldId;
                if (variableMap.TryGetValue(variable, out var mappedVariable)) meta["VariableId"] = mappedVariable.ToString("D");
            }
            if ((typeName is "ClipValueInput" or "ClipValueOutput")
                && ProjectDocument.GetObject(copy, "MetaData") is { } endpointMetadata
                && ReadGuid(endpointMetadata, "SourceClipId") == sourceId
                && ReadGuid(endpointMetadata, "SourceEndpointId") is { } endpointId
                && idMap.TryGetValue(endpointId, out var mappedEndpoint))
            {
                endpointMetadata["SourceClipId"] = targetId.ToString("D");
                endpointMetadata["SourceEndpointId"] = mappedEndpoint.ToString("D");
            }
            RemapCopiedStageBindings(copy, idMap, remainingIds);
            targetProviders.Add(copy);
        }

        var finalIds = targetProviders.OfType<JsonObject>().Select(provider => ProjectDocument.GetGuid(provider, "Id")).ToHashSet();
        var targetGroups = ReadGroups(target);
        PruneStageGroups(targetGroups, finalIds);
        var sourceGroups = ReadGroups(source);
        var groupIdMap = new Dictionary<Guid, Guid>();
        foreach (var group in sourceGroups)
        {
            var members = Members(group, sourceGroups);
            if (members.Count > 0 && members.All(idMap.ContainsKey))
                groupIdMap[ProjectDocument.GetGuid(group, "Id")] = Guid.NewGuid();
        }
        var copiedGroups = new List<JsonObject>();
        foreach (var group in sourceGroups)
        {
            if (!groupIdMap.TryGetValue(ProjectDocument.GetGuid(group, "Id"), out var groupId)) continue;
            var copy = (JsonObject)group.DeepClone();
            copy["Id"] = groupId.ToString("D");
            copy["ProviderIds"] = new JsonArray(GuidArray(group, "ProviderIds").Where(idMap.ContainsKey)
                .Select(id => (JsonNode)idMap[id].ToString("D")).ToArray());
            copy["ChildGroupIds"] = new JsonArray(GuidArray(group, "ChildGroupIds").Where(groupIdMap.ContainsKey)
                .Select(id => (JsonNode)groupIdMap[id].ToString("D")).ToArray());
            if (ProjectDocument.GetArray(group, "Ports") is { } ports)
            {
                var mappedPorts = new JsonArray();
                foreach (var port in ports.OfType<JsonObject>())
                    if (Guid.TryParse(ProjectDocument.GetString(port, "ProviderId"), out var providerId)
                        && idMap.TryGetValue(providerId, out var mappedId))
                    {
                        var mappedPort = (JsonObject)port.DeepClone();
                        mappedPort["ProviderId"] = mappedId.ToString("D");
                        mappedPorts.Add(mappedPort);
                    }
                copy["Ports"] = mappedPorts;
            }
            copiedGroups.Add(copy);
        }
        targetGroups.AddRange(copiedGroups);
        WriteGroups(target, targetGroups);

        var variablePrefix = $"__EffectVariables_{stageName}_";
        foreach (var key in target.Select(pair => pair.Key).Where(key => key.StartsWith(variablePrefix, StringComparison.Ordinal)).ToArray())
            target.Remove(key);
        foreach (var (key, value) in source.ToArray())
            if (key.StartsWith(variablePrefix, StringComparison.Ordinal)
                && RemapVariableDefinitions(value, variableMap) is { } definitions)
                target[key] = definitions;

        Commit();
        return new
        {
            SourceClipId = sourceId,
            TargetClipId = targetId,
            Stage = stageName,
            CopiedProviderCount = sourceProviders.Count,
            Providers = targetProviders.OfType<JsonObject>().Where(provider => StageValueOf(provider) == stage)
                .Select(provider => ProviderSnapshot(targetId, provider)).ToArray(),
            Groups = ReadGroups(target).Select(group => GroupSnapshot(targetId, group)).ToArray(),
        };
    }

    private static bool IsClipArgumentsType(string? typeName) => typeName is ClipArgumentsType or "TextArguments";

    private static Guid NewId(HashSet<Guid> occupied)
    {
        Guid id;
        do { id = Guid.NewGuid(); } while (!occupied.Add(id));
        return id;
    }

    private static Guid? ReadGuid(JsonObject? obj, string name)
        => Guid.TryParse(ProjectDocument.GetString(obj, name), out var id) ? id : null;

    private static void RemapCopiedStageBindings(JsonObject provider, IReadOnlyDictionary<Guid, Guid> idMap, IReadOnlySet<Guid> remainingIds)
    {
        if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is not { } bindings) return;
        foreach (var (key, value) in bindings.ToArray())
        {
            if (key is OutputKey or OutputFieldKey || value is null) continue;
            var source = value.ToString();
            if (string.IsNullOrWhiteSpace(source) || source == InputAnchor || source == NoConnection
                || source.StartsWith("builtin://", StringComparison.Ordinal)) continue;
            if (source.StartsWith("provider://", StringComparison.Ordinal))
            {
                var rest = source["provider://".Length..];
                int slash = rest.IndexOf('/');
                if (slash <= 0 || !Guid.TryParse(rest[..slash], out var id)) continue;
                var output = rest[(slash + 1)..];
                if (idMap.TryGetValue(id, out var mapped)) bindings[key] = $"provider://{mapped:D}/{output}";
                else if (!remainingIds.Contains(id)) bindings[key] = NoConnection;
            }
            else if (Guid.TryParse(source, out var sourceId))
            {
                if (idMap.TryGetValue(sourceId, out var mapped)) bindings[key] = mapped.ToString("D");
                else if (!remainingIds.Contains(sourceId)) bindings[key] = NoConnection;
            }
        }
    }

    private static void PruneStageGroups(List<JsonObject> groups, IReadOnlySet<Guid> providerIds)
    {
        foreach (var group in groups)
        {
            foreach (var name in new[] { "ProviderIds", "Ports" })
                if (ProjectDocument.GetArray(group, name) is { } items)
                    for (int i = items.Count - 1; i >= 0; i--)
                    {
                        var id = name == "Ports"
                            ? items[i] is JsonObject port ? ReadGuid(port, "ProviderId") : null
                            : items[i] is not null && Guid.TryParse(items[i]!.ToString(), out var providerId) ? providerId : (Guid?)null;
                        if (id is null || !providerIds.Contains(id.Value)) items.RemoveAt(i);
                    }
        }
        while (true)
        {
            var empty = groups.Where(group => (ProjectDocument.GetArray(group, "ProviderIds")?.Count ?? 0) == 0
                    && (ProjectDocument.GetArray(group, "ChildGroupIds")?.Count ?? 0) == 0)
                .Select(group => ProjectDocument.GetGuid(group, "Id")).ToHashSet();
            if (empty.Count == 0) break;
            groups.RemoveAll(group => empty.Contains(ProjectDocument.GetGuid(group, "Id")));
            foreach (var group in groups)
                if (ProjectDocument.GetArray(group, "ChildGroupIds") is { } children)
                    for (int i = children.Count - 1; i >= 0; i--)
                        if (Guid.TryParse(children[i]?.ToString(), out var id) && empty.Contains(id)) children.RemoveAt(i);
        }
    }

    private static JsonArray? RemapVariableDefinitions(JsonNode? value, IReadOnlyDictionary<Guid, Guid> variableMap)
    {
        var array = value as JsonArray
            ?? (value is JsonValue textValue && textValue.TryGetValue<string>(out var text) ? JsonNode.Parse(text) as JsonArray : null);
        if (array is null) return null;
        var result = new JsonArray();
        foreach (var item in array)
        {
            if (item is not JsonObject obj) continue;
            var idKey = obj.Select(pair => pair.Key).FirstOrDefault(key => string.Equals(key, "Id", StringComparison.OrdinalIgnoreCase));
            if (idKey is null || !Guid.TryParse(ProjectDocument.AsString(obj[idKey]), out var id)
                || !variableMap.TryGetValue(id, out var mapped)) continue;
            var copy = (JsonObject)obj.DeepClone();
            copy[idKey] = mapped.ToString("D");
            result.Add(copy);
        }
        return result.Count > 0 ? result : null;
    }

    private static readonly string[] PictureStageNames = ["SpeedVariance", "Parameters", "SourceReplacement", "Render", "Composition"];
    private static readonly string[] TextStageNames = ["SpeedVariance", "Parameters", "Text", "VectorContent", "SourceReplacement", "Render", "Composition"];
    private static readonly string[] VectorStageNames = ["SpeedVariance", "Parameters", "VectorContent", "SourceReplacement", "Render", "Composition"];
    private static readonly string[] AudioStageNames = ["SpeedVariance", "Parameters", "Render", "Composition"];

    private bool SupportsNativeEffects(JsonObject clip, int clipType) => clipType is (int)ClipType.TextClip or (int)ClipType.SubtitleClip
        or (int)ClipType.VectorCanvasClip or (int)ClipType.VectorComponentClip
        || clipType == (int)ClipType.PhotoClip && (ProjectDocument.GetString(clip, "TypeName") == "VectorPhotoClip"
            || string.Equals(Path.GetExtension(ProjectDocument.GetString(clip, "FilePath")), ".svg", StringComparison.OrdinalIgnoreCase));

    private string[] SupportedStageNames(JsonObject clip, int clipType)
    {
        if (clipType == (int)ClipType.AudioClip) return AudioStageNames;
        if (clipType == (int)ClipType.MarkingClip && ProjectDocument.GetString(clip, "TypeName") == "RenderOutputClip")
            return ["Composition"];
        if (clipType is (int)ClipType.TextClip or (int)ClipType.SubtitleClip) return TextStageNames;
        if (clipType is (int)ClipType.VectorCanvasClip or (int)ClipType.VectorComponentClip) return VectorStageNames;
        return SupportsNativeEffects(clip, clipType) ? VectorStageNames : PictureStageNames;
    }

    private HashSet<string> TargetTokens(string? target) => (target ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(token => token is not ("IsKeyFramed" or "IsNotVisibleInEffectEditor" or "IsNotVisibleInNewEffectSelector"))
        .ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> SelectionTargetFor(string stageName, int clipType, bool hasBoundSoundTrack)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        bool audio = clipType == (int)ClipType.AudioClip;
        switch (stageName)
        {
            case "Text":
                result.UnionWith(["Text", "ValueProvider"]);
                break;
            case "VectorContent":
                result.UnionWith(["VectorComponent", "VectorPicture", "ValueProvider"]);
                break;
            case "SpeedVariance":
                result.UnionWith(["SpeedVariance", "ValueProvider"]);
                break;
            case "Composition":
                result.UnionWith(["Transform", "ValueProvider"]);
                if (audio) result.UnionWith(["Audio", "AudioMixture"]);
                else
                {
                    result.UnionWith(["Mixture", "Video", "ColorAdjustment"]);
                    if (clipType == (int)ClipType.VideoClip || hasBoundSoundTrack) result.UnionWith(["Audio", "AudioMixture"]);
                }
                break;
            case "SourceReplacement":
                result.UnionWith(["SourceReplacement", "ValueProvider"]);
                break;
            case "Render":
                result.Add("ValueProvider");
                if (audio) result.Add("Audio");
                else
                {
                    result.UnionWith(["Video", "ColorAdjustment", "ClipPosition"]);
                    if (hasBoundSoundTrack) result.Add("Audio");
                }
                break;
            default:
                result.UnionWith(["Video", "ColorAdjustment", "ClipPosition", "ValueProvider"]);
                break;
        }
        return result;
    }

    private HashSet<string>? EffectTargetFor(JsonObject clip, int clipType)
    {
        if (clipType is (int)ClipType.Special or (int)ClipType.MarkingClip) return null;
        if (clipType == (int)ClipType.AudioClip) return ["Audio"];
        if (clipType is (int)ClipType.TextClip or (int)ClipType.SubtitleClip)
            return ["Text", "Video", "VectorPicture", "ClipPosition"];
        if (clipType is (int)ClipType.VectorCanvasClip or (int)ClipType.VectorComponentClip)
            return ["Video", "VectorComponent", "VectorPicture", "ClipPosition"];
        var result = new HashSet<string>(["Video", "ClipPosition"], StringComparer.Ordinal);
        if (SupportsNativeEffects(clip, clipType)) result.Add("VectorPicture");
        return result;
    }

    private bool CanTargetReceiveStage(JsonObject target, int clipType, string stageName, List<JsonObject> sourceProviders)
    {
        if (!SupportedStageNames(target, clipType).Contains(stageName)) return false;
        var selection = SelectionTargetFor(stageName, clipType, !string.IsNullOrWhiteSpace(ProjectDocument.GetString(target, "BindedSoundTrack")));
        var effect = EffectTargetFor(target, clipType);
        foreach (var provider in sourceProviders)
        {
            var typeName = ProjectDocument.GetString(provider, "TypeName") ?? "";
            var capability = Catalog().Effects.FirstOrDefault(item => string.Equals(item.TypeName, typeName, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException($"Effect provider type '{typeName}' is unavailable.");
            bool render = capability.SupportedStages.Contains("Render");
            bool pictureEffect = capability.EffectType is "NormalEffect" or "ContinuousEffect";
            bool audioEffect = capability.EffectType is "AudioNormalEffect" or "AudioContinuousEffect";
            bool rendering = capability.EffectType == "Transform" ? stageName == "Composition"
                : capability.SupportedStages.Contains(stageName) || stageName == "Composition" && render
                    && (pictureEffect && (capability.Target.Contains("Video", StringComparison.Ordinal)
                            || capability.Target.Contains("ColorAdjustment", StringComparison.Ordinal))
                        || audioEffect && capability.Target.Contains("Audio", StringComparison.Ordinal));
            if (!rendering) return false;
            if (typeName is "RenderOutput" or "AudioOutput" or "ClipValueInput" or "ClipValueOutput"
                or "EffectVariableRead" or "EffectVariableWrite" or "__Self__" or "__Under__" or "__AudioSelf__" or "__AudioUnder__") continue;
            var tokens = TargetTokens(capability.Target);
            if (tokens.Contains("Pipeline") || tokens.Contains("ValueProvider") || tokens.Contains("InternalUse")) continue;
            if (capability.EffectType == "Transform") continue;
            if (tokens.Contains("NotSpecified")) continue;
            if (!tokens.Overlaps(selection) && (effect is null || !tokens.Overlaps(effect))) return false;
        }
        return true;
    }

    private void ApplyProviderFields(JsonObject provider, JsonObject values, bool reset)
    {
        var capability = Capability(ProjectDocument.GetString(provider, "TypeName"));
        if (capability is not null)
            foreach (var key in values.Select(pair => pair.Key))
                if (capability.Fields.All(field => field.Id != key && !key.StartsWith(field.Id + "_", StringComparison.Ordinal)))
                    throw new ArgumentException($"Unknown effect field '{key}'.");
        var staticFields = ProjectDocument.GetObject(provider, "StaticFields") ?? (JsonObject)(provider["StaticFields"] = new JsonObject());
        if (reset) staticFields.Clear();
        foreach (var (key, value) in values)
        {
            if (value is null) staticFields.Remove(key);
            else staticFields[key] = value.DeepClone();
            RemoveBinding(provider, key);
        }
    }

    private void AutoConnect(JsonArray providers, JsonObject provider)
    {
        var capability = Capability(ProjectDocument.GetString(provider, "TypeName"));
        var target = capability?.Target ?? "";
        bool content = target.Contains("Video", StringComparison.Ordinal) || target.Contains("Audio", StringComparison.Ordinal)
            || target.Contains("Mixture", StringComparison.Ordinal) || target.Contains("Transform", StringComparison.Ordinal)
            || target.Contains("ColorAdjustment", StringComparison.Ordinal);
        if (!content) return;
        var final = providers.OfType<JsonObject>().FirstOrDefault(item => ProjectDocument.GetObject(item, "AnchorsBindingState") is { } state
            && ProjectDocument.GetString(state, OutputKey) == OutputAnchor);
        if (final is not null)
        {
            var state = ProjectDocument.GetObject(final, "AnchorsBindingState")!;
            state[OutputKey] = NoConnection;
            state.Remove(OutputFieldKey);
        }
        var bindings = ProjectDocument.GetObject(provider, "AnchorsBindingState") ?? (JsonObject)(provider["AnchorsBindingState"] = new JsonObject());
        if (final is not null) bindings[InputKey] = ProjectDocument.GetGuid(final, "Id").ToString("D");
        bindings[OutputKey] = OutputAnchor;
    }

    private void SetFinalOutput(JsonArray providers, JsonObject provider, string? outputField)
    {
        foreach (var item in providers.OfType<JsonObject>())
        {
            var state = ProjectDocument.GetObject(item, "AnchorsBindingState") ?? (JsonObject)(item["AnchorsBindingState"] = new JsonObject());
            if (ProjectDocument.GetString(state, OutputKey) == OutputAnchor)
            {
                state[OutputKey] = NoConnection;
                state.Remove(OutputFieldKey);
            }
        }
        var target = ProjectDocument.GetObject(provider, "AnchorsBindingState") ?? (JsonObject)(provider["AnchorsBindingState"] = new JsonObject());
        target[OutputKey] = OutputAnchor;
        if (outputField is not null) target[OutputFieldKey] = outputField;
        else target.Remove(OutputFieldKey);
    }

    private static void ClearReferences(JsonObject provider, Guid id)
    {
        if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is not { } bindings) return;
        foreach (var (key, value) in bindings.ToArray())
            if (value is not null && (value.ToString() == id.ToString("D") || value.ToString()!.StartsWith($"provider://{id:D}/", StringComparison.Ordinal)))
                bindings.Remove(key);
    }

    private void SetBinding(JsonObject provider, string fieldId, Guid? sourceProviderId)
    {
        var bindings = ProjectDocument.GetObject(provider, "AnchorsBindingState") ?? (JsonObject)(provider["AnchorsBindingState"] = new JsonObject());
        if (sourceProviderId is null || sourceProviderId == Guid.Empty) bindings.Remove(fieldId);
        else bindings[fieldId] = sourceProviderId.Value.ToString("D");
    }

    private void RemoveBinding(JsonObject provider, string fieldId)
    {
        if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is { } bindings) bindings.Remove(fieldId);
    }

    #endregion

    #region bindings

    private object GetClipEffectBindings()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var providerId = GNull("ProviderId");
        var fieldId = S("FieldId");
        var result = new List<object>();
        foreach (var provider in Providers(clip).OfType<JsonObject>())
        {
            if (providerId is not null && ProjectDocument.GetGuid(provider, "Id") != providerId) continue;
            if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is not { } bindings) continue;
            foreach (var (key, value) in bindings)
            {
                if (key is OutputKey or OutputFieldKey || value is null || value.ToString() == NoConnection) continue;
                if (!string.IsNullOrEmpty(fieldId) && key != fieldId) continue;
                result.Add(new
                {
                    ClipId = ProjectDocument.GetGuid(clip, "Id"),
                    ProviderId = ProjectDocument.GetGuid(provider, "Id"),
                    FieldId = key,
                    SourceId = value.ToString(),
                    Stage = StageName(provider),
                    SupportedStages = new[] { StageName(provider) },
                });
            }
        }
        return result.ToArray();
    }

    private object GetClipEffectBindingSources()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var providerId = GNull("ProviderId");
        var fieldId = S("FieldId");
        var stage = StageValue(S("Stage"));
        var result = new List<object>();
        foreach (var candidate in Providers(clip).OfType<JsonObject>())
        {
            if (StageValueOf(candidate) != stage) continue;
            var candidateId = ProjectDocument.GetGuid(candidate, "Id");
            if (providerId is not null && candidateId != providerId)
            {
                var isFinal = ProjectDocument.GetObject(candidate, "AnchorsBindingState") is { } state
                    && ProjectDocument.GetString(state, OutputKey) == OutputAnchor;
                if (!isFinal) continue;
                result.Add(new
                {
                    SourceId = candidateId.ToString("D"),
                    Kind = "Provider",
                    ProviderId = candidateId,
                    ProviderName = ProjectDocument.GetString(candidate, "Name"),
                    OutputId = (string?)null,
                    IsCurrent = false,
                });
            }
            else result.Add(new
            {
                SourceId = candidateId.ToString("D"),
                Kind = "Provider",
                ProviderId = candidateId,
                ProviderName = ProjectDocument.GetString(candidate, "Name"),
                OutputId = (string?)null,
                IsCurrent = false,
            });
        }
        result.Add(new { SourceId = "builtin://frame", Kind = "BuiltIn", ProviderId = (Guid?)null, ProviderName = "Frame", OutputId = (string?)null, IsCurrent = false });
        result.Add(new { SourceId = "builtin://progress", Kind = "BuiltIn", ProviderId = (Guid?)null, ProviderName = "Progress", OutputId = (string?)null, IsCurrent = false });
        result.Add(new { SourceId = InputAnchor, Kind = "ClipInput", ProviderId = (Guid?)null, ProviderName = "Clip input", OutputId = (string?)null, IsCurrent = false });
        _ = fieldId;
        return result;
    }

    private string ResolveBindingSource()
    {
        if (Has("BuiltIn"))
        {
            var builtIn = ReqS("BuiltIn");
            return builtIn.ToLowerInvariant() switch
            {
                "frame" => "builtin://frame",
                "progress" => "builtin://progress",
                _ => throw new ArgumentException("Unknown built-in binding source."),
            };
        }
        if (B("ClipInput")) return InputAnchor;
        if (Has("SourceProviderId"))
        {
            var id = G("SourceProviderId");
            return Has("SourceOutputFieldId") ? $"provider://{id:D}/{Uri.EscapeDataString(ReqS("SourceOutputFieldId"))}" : id.ToString("D");
        }
        return ReqS("SourceId");
    }

    private object SetClipEffectBinding()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = ResolveTargetProvider(clip);
        var fieldId = ReqS("FieldId");
        var source = ResolveBindingSource();
        var bindings = ProjectDocument.GetObject(provider, "AnchorsBindingState") ?? (JsonObject)(provider["AnchorsBindingState"] = new JsonObject());
        bindings[fieldId] = source;
        Commit();
        return new { ClipId = ProjectDocument.GetGuid(clip, "Id"), ProviderId = ProjectDocument.GetGuid(provider, "Id"), FieldId = fieldId, SourceId = source };
    }

    private object RemoveClipEffectBinding()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = ResolveTargetProvider(clip);
        var fieldId = ReqS("FieldId");
        RemoveBinding(provider, fieldId);
        Commit();
        return new { ClipId = ProjectDocument.GetGuid(clip, "Id"), ProviderId = ProjectDocument.GetGuid(provider, "Id"), FieldId = fieldId };
    }

    private JsonObject ResolveTargetProvider(JsonObject clip)
    {
        var providerId = GNull("ProviderId");
        if (providerId is { } id && id != Guid.Empty)
        {
            var provider = FindProvider(clip, id) ?? throw new KeyNotFoundException("Effect provider not found.");
            if (Has("Stage") && StageValueOf(provider) != StageValue(S("Stage")))
                throw new ArgumentException("Provider is in another stage.");
            return provider;
        }
        return EnsureClipArguments(clip);
    }

    private object ClearClipEffectBinding()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var providers = Providers(clip);
        if (Has("ProviderId"))
        {
            var provider = FindProvider(clip, G("ProviderId")) ?? throw new KeyNotFoundException("Effect provider not found.");
            if (Has("Stage") && StageValueOf(provider) != StageValue(S("Stage")))
                throw new ArgumentException("Provider is in another stage.");
            var id = ProjectDocument.GetGuid(provider, "Id");
            foreach (var target in providers.OfType<JsonObject>()) ClearReferences(target, id);
            if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is { } state) state[OutputKey] = NoConnection;
        }
        else
        {
            int? stage = Has("Stage") ? StageValue(S("Stage")) : null;
            foreach (var provider in providers.OfType<JsonObject>())
                if (stage is null || StageValueOf(provider) == stage)
                    provider["AnchorsBindingState"] = new JsonObject();
        }
        Commit();
        return null;
    }

    private object SetClipEffectOutput()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var providerId = GNull("ProviderId");
        if (providerId is { } id && id != Guid.Empty)
        {
            var provider = FindProvider(clip, id) ?? throw new KeyNotFoundException("Effect provider not found.");
            SetFinalOutput(Providers(clip), provider, S("OutputFieldId"));
        }
        else
        {
            int stage = Has("Stage") ? StageValue(S("Stage")) : 103;
            foreach (var provider in Providers(clip).OfType<JsonObject>())
                if (StageValueOf(provider) == stage)
                {
                    var state = ProjectDocument.GetObject(provider, "AnchorsBindingState") ?? (JsonObject)(provider["AnchorsBindingState"] = new JsonObject());
                    state[OutputKey] = NoConnection;
                    state.Remove(OutputFieldKey);
                }
        }
        Commit();
        return null;
    }

    #endregion

    #region graph and groups

    private object GetClipEffectGraph()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var providers = Providers(clip).OfType<JsonObject>().ToArray();
        var groups = ReadGroups(clip);
        if (B("AsMermaid")) return BuildMermaid(providers, groups);
        var outputs = new List<object>();
        foreach (var provider in providers)
        {
            if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is not { } state
                || ProjectDocument.GetString(state, OutputKey) != OutputAnchor) continue;
            var outputField = ProjectDocument.GetString(state, OutputFieldKey);
            outputs.Add(new
            {
                ProviderId = ProjectDocument.GetGuid(provider, "Id"),
                OutputFieldId = outputField,
                SourceId = outputField is null ? ProjectDocument.GetGuid(provider, "Id").ToString("D")
                    : $"provider://{ProjectDocument.GetGuid(provider, "Id"):D}/{Uri.EscapeDataString(outputField)}",
                Stage = StageName(provider),
                SupportedStages = new[] { StageName(provider) },
            });
        }
        var diagnostics = new List<object>();
        foreach (var provider in providers)
        {
            if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is not { } bindings) continue;
            foreach (var (key, value) in bindings)
            {
                if (key is OutputKey or OutputFieldKey || value is null || value.ToString() == NoConnection) continue;
                var source = value.ToString()!;
                if (source.StartsWith("builtin://", StringComparison.Ordinal) || source == InputAnchor) continue;
                var target = source.StartsWith("provider://", StringComparison.Ordinal)
                    ? Guid.TryParse(source[("provider://".Length)..].Split('/')[0], out var id) ? id : Guid.Empty
                    : Guid.TryParse(source, out id) ? id : Guid.Empty;
                if (target == Guid.Empty || providers.All(item => ProjectDocument.GetGuid(item, "Id") != target))
                    diagnostics.Add(new { ProviderId = ProjectDocument.GetGuid(provider, "Id"), FieldId = key, Code = "MissingBindingSource", Message = "The binding source is not in this graph." });
            }
        }
        return new
        {
            ClipId = ProjectDocument.GetGuid(clip, "Id"),
            InputSourceId = Guid.Empty,
            Providers = providers.Select(provider => ProviderSnapshot(ProjectDocument.GetGuid(clip, "Id"), provider)).ToArray(),
            Bindings = GetClipEffectBindings(),
            Outputs = outputs.ToArray(),
            Groups = groups.Select(group => GroupSnapshot(ProjectDocument.GetGuid(clip, "Id"), group)).ToArray(),
            Diagnostics = diagnostics.ToArray(),
        };
    }

    private static string BuildMermaid(JsonObject[] providers, List<JsonObject> groups)
    {
        var builder = new StringBuilder();
        builder.AppendLine("flowchart LR");
        foreach (var provider in providers)
        {
            var id = ProjectDocument.GetGuid(provider, "Id").ToString("N")[..8];
            builder.AppendLine($"  {id}[\"{ProjectDocument.GetString(provider, "Name") ?? ProjectDocument.GetString(provider, "TypeName")}\"]");
        }
        foreach (var provider in providers)
        {
            if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is not { } bindings) continue;
            foreach (var (key, value) in bindings)
            {
                if (key is OutputKey or OutputFieldKey || value is null || value.ToString() == NoConnection) continue;
                var source = value.ToString()!;
                Guid sourceId = source.StartsWith("provider://", StringComparison.Ordinal)
                    ? Guid.TryParse(source[("provider://".Length)..].Split('/')[0], out var parsed) ? parsed : Guid.Empty
                    : Guid.TryParse(source, out parsed) ? parsed : Guid.Empty;
                if (sourceId == Guid.Empty || providers.All(item => ProjectDocument.GetGuid(item, "Id") != sourceId)) continue;
                builder.AppendLine($"  {sourceId.ToString("N")[..8]} -->|\"{key}\"| {ProjectDocument.GetGuid(provider, "Id").ToString("N")[..8]}");
            }
        }
        _ = groups;
        return builder.ToString();
    }

    private List<JsonObject> ReadGroups(JsonObject clip)
    {
        var raw = ProjectDocument.GetString(clip, EffectGroupsKey);
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try { return ProjectDocument.ParseArray(raw, "effect groups").OfType<JsonObject>().ToList(); }
        catch (InvalidDataException) { return []; }
    }

    private void WriteGroups(JsonObject clip, List<JsonObject> groups)
        => clip[EffectGroupsKey] = groups.Count == 0 ? null : new JsonArray(groups.Select(group => group.DeepClone()).ToArray()).ToJsonString();

    private static object GroupSnapshot(Guid clipId, JsonObject group) => new
    {
        ClipId = clipId,
        GroupId = ProjectDocument.GetGuid(group, "Id"),
        Name = ProjectDocument.GetString(group, "Name"),
        ProviderIds = ProjectDocument.GetArray(group, "ProviderIds")?.Select(node => Guid.TryParse(node?.ToString(), out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray(),
        ChildGroupIds = ProjectDocument.GetArray(group, "ChildGroupIds")?.Select(node => Guid.TryParse(node?.ToString(), out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray(),
        Ports = ProjectDocument.GetArray(group, "Ports"),
        Collapsed = ProjectDocument.GetBool(group, "Collapsed", true),
        X = ProjectDocument.GetDouble(group, "X"),
        Y = ProjectDocument.GetDouble(group, "Y"),
    };

    private object GetClipEffectGroups()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var groupId = GNull("GroupId");
        return ReadGroups(clip)
            .Where(group => groupId is null || ProjectDocument.GetGuid(group, "Id") == groupId)
            .Select(group => GroupSnapshot(ProjectDocument.GetGuid(clip, "Id"), group)).ToArray();
    }

    private object AddClipEffectGroup()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var groups = ReadGroups(clip);
        var providers = Providers(clip).OfType<JsonObject>().ToDictionary(provider => ProjectDocument.GetGuid(provider, "Id"));
        var group = new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["Name"] = ReqS("Name"),
            ["ProviderIds"] = new JsonArray(GuidArray("ProviderIds").Where(providers.ContainsKey).Select(id => (JsonNode)id.ToString("D")).ToArray()),
            ["ChildGroupIds"] = new JsonArray(GuidArray("ChildGroupIds").Where(id => groups.Any(item => ProjectDocument.GetGuid(item, "Id") == id))
                .Select(id => (JsonNode)id.ToString("D")).ToArray()),
            ["Ports"] = Ports(),
            ["Collapsed"] = B("Collapsed", true),
            ["X"] = D("X"),
            ["Y"] = D("Y"),
        };
        groups.Add(group);
        WriteGroups(clip, groups);
        Commit();
        return GroupSnapshot(ProjectDocument.GetGuid(clip, "Id"), group);
    }

    private JsonArray? Ports()
    {
        if (!Has("Ports")) return new JsonArray();
        var array = new JsonArray();
        if (ProjectDocument.GetArray(_p, "Ports") is { } ports)
            foreach (var port in ports.OfType<JsonObject>())
                if (Guid.TryParse(ProjectDocument.GetString(port, "ProviderId"), out var id))
                    array.Add(new JsonObject
                    {
                        ["ProviderId"] = id.ToString("D"),
                        ["FieldId"] = ProjectDocument.GetString(port, "FieldId") ?? "",
                        ["Name"] = ProjectDocument.GetString(port, "Name") ?? "",
                        ["IsInput"] = ProjectDocument.GetBool(port, "IsInput"),
                    });
        return array;
    }

    private object SetClipEffectGroup()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var groups = ReadGroups(clip);
        var group = groups.FirstOrDefault(item => ProjectDocument.GetGuid(item, "Id") == G("GroupId"))
            ?? throw new KeyNotFoundException("Effect group not found.");
        if (Has("Name")) group["Name"] = ReqS("Name");
        if (Has("Ports")) group["Ports"] = Ports();
        if (Has("Collapsed")) group["Collapsed"] = B("Collapsed");
        if (Has("X")) group["X"] = D("X");
        if (Has("Y")) group["Y"] = D("Y");
        WriteGroups(clip, groups);
        Commit();
        return GroupSnapshot(ProjectDocument.GetGuid(clip, "Id"), group);
    }

    private object? RemoveClipEffectGroup()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var groups = ReadGroups(clip);
        var id = G("GroupId");
        var group = groups.FirstOrDefault(item => ProjectDocument.GetGuid(item, "Id") == id)
            ?? throw new KeyNotFoundException("Effect group not found.");
        if (B("RemoveProviders"))
        {
            foreach (var providerId in Members(group, groups))
                if (FindProvider(clip, providerId) is { } provider)
                    Providers(clip).Remove(provider);
        }
        groups.Remove(group);
        foreach (var item in groups)
            if (ProjectDocument.GetArray(item, "ChildGroupIds") is { } children)
                for (int i = children.Count - 1; i >= 0; i--)
                    if (Guid.TryParse(children[i]?.ToString(), out var child) && child == id) children.RemoveAt(i);
        WriteGroups(clip, groups);
        Commit();
        return null;
    }

    private static HashSet<Guid> Members(JsonObject group, List<JsonObject> groups)
    {
        var result = new HashSet<Guid>();
        var visiting = new HashSet<Guid>();
        Visit(group);
        return result;

        void Visit(JsonObject current)
        {
            if (!visiting.Add(ProjectDocument.GetGuid(current, "Id"))) throw new InvalidOperationException("Effect group nesting cycle.");
            foreach (var id in GuidArray(current, "ProviderIds")) result.Add(id);
            foreach (var childId in GuidArray(current, "ChildGroupIds"))
            {
                var child = groups.FirstOrDefault(item => ProjectDocument.GetGuid(item, "Id") == childId)
                    ?? throw new InvalidOperationException("Missing child effect group.");
                Visit(child);
            }
            visiting.Remove(ProjectDocument.GetGuid(current, "Id"));
        }
    }

    private void PruneGroups(JsonObject clip, JsonArray providers)
    {
        var groups = ReadGroups(clip);
        if (groups.Count == 0) return;
        var ids = providers.OfType<JsonObject>().Select(provider => ProjectDocument.GetGuid(provider, "Id")).ToHashSet();
        foreach (var group in groups)
        {
            if (ProjectDocument.GetArray(group, "ProviderIds") is { } providerIds)
                for (int i = providerIds.Count - 1; i >= 0; i--)
                    if (!Guid.TryParse(providerIds[i]?.ToString(), out var id) || !ids.Contains(id)) providerIds.RemoveAt(i);
            if (ProjectDocument.GetArray(group, "Ports") is { } ports)
                for (int i = ports.Count - 1; i >= 0; i--)
                    if (ports[i] is not JsonObject port || !Guid.TryParse(ProjectDocument.GetString(port, "ProviderId"), out var id) || !ids.Contains(id)) ports.RemoveAt(i);
        }
        WriteGroups(clip, groups);
    }

    private object GetClipEffectGroupTemplate()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var groups = ReadGroups(clip);
        var group = groups.FirstOrDefault(item => ProjectDocument.GetGuid(item, "Id") == G("GroupId"))
            ?? throw new KeyNotFoundException("Effect group not found.");
        return TemplateJsonToMermaid(BuildTemplate(clip, group, groups));
    }

    private string TemplateJsonToMermaid(string templateJson)
    {
        var response = _connection.Render.SerializeEffectGroupAsync(new EffectGroupSerializeRequest { TemplateJson = templateJson }, _token)
            .AsTask().GetAwaiter().GetResult();
        return response.MermaidText;
    }

    private string BuildTemplate(JsonObject clip, JsonObject group, List<JsonObject> groups)
    {
        var members = Members(group, groups);
        var providers = new List<JsonNode>();
        foreach (var provider in Providers(clip).OfType<JsonObject>()
            .Where(provider => members.Contains(ProjectDocument.GetGuid(provider, "Id"))))
        {
            var copy = (JsonObject)provider.DeepClone();
            if (ProjectDocument.GetObject(copy, "AnchorsBindingState") is { } bindings)
            {
                foreach (var (key, value) in bindings.ToArray())
                {
                    if (key is OutputKey or OutputFieldKey) { bindings.Remove(key); continue; }
                    var source = value?.ToString();
                    if (source is null) { bindings.Remove(key); continue; }
                    if (source.StartsWith("provider://", StringComparison.Ordinal))
                    {
                        if (!Guid.TryParse(source["provider://".Length..].Split('/')[0], out var sourceId) || !members.Contains(sourceId))
                            bindings.Remove(key);
                        continue;
                    }
                    if (!Guid.TryParse(source, out var sourceGuid) || !members.Contains(sourceGuid))
                        bindings.Remove(key);
                }
            }
            if (ProjectDocument.GetObject(copy, "MetaData") is { } metadata)
            {
                foreach (var key in new[] { "TransformSide", "TransformNextClipId", "TransformInputMode", "TransformDuration", "TransformRenderOrder" })
                    metadata.Remove(key);
            }
            providers.Add(copy);
        }
        var subtree = groups.Where(item => item == group || IsDescendant(item, group, groups)).Select(item => (JsonNode)item.DeepClone()).ToArray();
        var template = new JsonObject
        {
            ["Version"] = 1,
            ["RootGroupId"] = ProjectDocument.GetGuid(group, "Id").ToString("D"),
            ["Groups"] = new JsonArray(subtree),
            ["Providers"] = new JsonArray(providers.ToArray()),
            ["DeclaredPorts"] = ProjectDocument.GetArray(group, "Ports")?.DeepClone() ?? new JsonArray(),
        };
        return template.ToJsonString(ProjectDocument.Options);
    }

    private static bool IsDescendant(JsonObject item, JsonObject root, List<JsonObject> groups)
    {
        var itemId = ProjectDocument.GetGuid(item, "Id");
        foreach (var group in groups)
            if (GuidArray(group, "ChildGroupIds").Contains(itemId) && (ProjectDocument.GetGuid(group, "Id") == ProjectDocument.GetGuid(root, "Id")
                || IsDescendant(group, root, groups)))
                return true;
        return false;
    }

    private object ImportClipEffectGroup()
    {
        var clip = Document.RequireClip(G("ClipId"));
        string mermaid;
        if (Has("Hash"))
        {
            var hash = ReqS("Hash").ToLowerInvariant();
            var path = Path.Combine(EffectGroupDirectory, hash + ".pjfcEBG");
            if (!File.Exists(path)) throw new FileNotFoundException("Effect group not found in the library.", path);
            mermaid = File.ReadAllText(path);
        }
        else mermaid = S("TemplateMermaid") ?? throw new ArgumentException("TemplateMermaid or Hash is required.");
        var parsed = _connection.Editing.ValidateEffectGraphAsync(new EffectGraphRequest { MermaidText = mermaid }, _token)
            .AsTask().GetAwaiter().GetResult();
        var template = ProjectDocument.ParseObject(parsed.TemplateJson, "effect group template");
        var newProviders = ProjectDocument.GetArray(template, "Providers")?.OfType<JsonObject>().ToArray() ?? [];
        var idMap = new Dictionary<Guid, Guid>();
        foreach (var provider in newProviders)
            idMap[ProjectDocument.GetGuid(provider, "Id")] = Guid.NewGuid();
        var providers = Providers(clip);
        foreach (var provider in newProviders)
        {
            var copy = (JsonObject)provider.DeepClone();
            copy["Id"] = idMap[ProjectDocument.GetGuid(provider, "Id")].ToString("D");
            RemapAnchors(copy, idMap);
            providers.Add(copy);
        }
        var groups = ReadGroups(clip);
        var groupIdMap = new Dictionary<Guid, Guid>();
        foreach (var group in ProjectDocument.GetArray(template, "Groups")?.OfType<JsonObject>() ?? [])
            groupIdMap[ProjectDocument.GetGuid(group, "Id")] = Guid.NewGuid();
        foreach (var group in ProjectDocument.GetArray(template, "Groups")?.OfType<JsonObject>() ?? [])
        {
            var copy = (JsonObject)group.DeepClone();
            copy["Id"] = groupIdMap[ProjectDocument.GetGuid(group, "Id")].ToString("D");
            copy["ProviderIds"] = new JsonArray(GuidArray(group, "ProviderIds").Where(idMap.ContainsKey).Select(id => (JsonNode)idMap[id].ToString("D")).ToArray());
            copy["ChildGroupIds"] = new JsonArray(GuidArray(group, "ChildGroupIds").Where(groupIdMap.ContainsKey).Select(id => (JsonNode)groupIdMap[id].ToString("D")).ToArray());
            copy["X"] = D("X");
            copy["Y"] = D("Y");
            if (ProjectDocument.GetArray(group, "Ports") is { } ports)
            {
                foreach (var port in ports.OfType<JsonObject>())
                    if (Guid.TryParse(ProjectDocument.GetString(port, "ProviderId"), out var providerId) && idMap.TryGetValue(providerId, out var mapped))
                        port["ProviderId"] = mapped.ToString("D");
            }
            groups.Add(copy);
        }
        WriteGroups(clip, groups);
        Commit();
        var rootId = Guid.TryParse(ProjectDocument.GetString(template, "RootGroupId"), out var root) ? root : Guid.Empty;
        return groupIdMap.TryGetValue(rootId, out var created) ? created : Guid.Empty;
    }

    private static void RemapAnchors(JsonObject provider, Dictionary<Guid, Guid> map)
    {
        if (ProjectDocument.GetObject(provider, "AnchorsBindingState") is not { } bindings) return;
        foreach (var (key, value) in bindings.ToArray())
        {
            if (key is OutputKey or OutputFieldKey || value is null) continue;
            var source = value.ToString()!;
            if (source.StartsWith("provider://", StringComparison.Ordinal)
                && Guid.TryParse(source[("provider://".Length)..].Split('/')[0], out var id) && map.TryGetValue(id, out var mapped))
                bindings[key] = $"provider://{mapped:D}/{source[("provider://".Length)..].Split('/')[1]}";
            else if (Guid.TryParse(source, out id) && map.TryGetValue(id, out mapped)) bindings[key] = mapped.ToString("D");
        }
    }

    private string EffectGroupDirectory => Path.Combine(_connection.UserDataRoot, "My EffectGroups");

    private object GetEffectGroupTemplate()
    {
        var hash = S("Hash");
        var items = new List<object>();
        if (!Directory.Exists(EffectGroupDirectory)) return items.ToArray();
        foreach (var path in Directory.EnumerateFiles(EffectGroupDirectory, "*.pjfcEBG", SearchOption.AllDirectories))
        {
            var itemHash = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            if (!string.IsNullOrEmpty(hash) && !itemHash.Equals(hash, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var mermaid = File.ReadAllText(path);
                var template = _connection.Editing.ValidateEffectGraphAsync(new EffectGraphRequest { MermaidText = mermaid }, _token)
                    .AsTask().GetAwaiter().GetResult();
                string? name = null;
                try
                {
                    var root = ProjectDocument.ParseObject(template.TemplateJson, "effect group template");
                    var rootId = ProjectDocument.GetString(root, "RootGroupId");
                    name = ProjectDocument.GetArray(root, "Groups")?.OfType<JsonObject>()
                        .Where(group => string.Equals(ProjectDocument.GetString(group, "Id"), rootId, StringComparison.OrdinalIgnoreCase))
                        .Select(group => ProjectDocument.GetString(group, "Name")).FirstOrDefault();
                }
                catch (Exception) { }
                items.Add(new { Hash = itemHash, Name = name ?? itemHash[..Math.Min(8, itemHash.Length)], TemplateMermaid = mermaid, Error = (string?)null });
            }
            catch (Exception ex)
            {
                items.Add(new { Hash = itemHash, Name = itemHash[..Math.Min(8, itemHash.Length)], TemplateMermaid = File.ReadAllText(path), Error = ex.Message });
            }
        }
        return items.ToArray();
    }

    private object SaveClipEffectGroup()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var groups = ReadGroups(clip);
        var group = groups.FirstOrDefault(item => ProjectDocument.GetGuid(item, "Id") == G("GroupId"))
            ?? throw new KeyNotFoundException("Effect group not found.");
        var mermaid = TemplateJsonToMermaid(BuildTemplate(clip, group, groups));
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(mermaid);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        Directory.CreateDirectory(EffectGroupDirectory);
        File.WriteAllBytes(Path.Combine(EffectGroupDirectory, hash + ".pjfcEBG"), bytes);
        var replace = S("ReplaceHash")?.ToLowerInvariant();
        if (!string.IsNullOrEmpty(replace) && replace != hash)
        {
            var old = Path.Combine(EffectGroupDirectory, replace + ".pjfcEBG");
            if (File.Exists(old)) File.Delete(old);
        }
        return new { ClipId = ProjectDocument.GetGuid(clip, "Id"), GroupId = ProjectDocument.GetGuid(group, "Id"), Hash = hash };
    }

    #endregion

    #region keyframes

    private (string Key, JsonArray Steps, bool PositionData) StepList(JsonObject provider)
    {
        var staticFields = ProjectDocument.GetObject(provider, "StaticFields") ?? new JsonObject();
        var typeName = ProjectDocument.GetString(provider, "TypeName");
        string? key = typeName switch
        {
            "ProgressPlacer" => "ProgressList",
            "ProgressCrop" => "CropList",
            _ => null,
        };
        key ??= staticFields.Select(pair => pair.Key)
            .FirstOrDefault(name => name.EndsWith("List", StringComparison.Ordinal) && staticFields[name] is not null);
        if (key is null) throw new ArgumentException("Provider does not support keyframes.");
        var raw = staticFields[key];
        JsonArray steps;
        if (raw is JsonArray array) steps = array;
        else if (ProjectDocument.AsString(raw) is { Length: > 0 } json) steps = ProjectDocument.ParseArray(json, "keyframes");
        else steps = new JsonArray();
        return (key, steps, string.Equals(typeName, "ProgressPlacer", StringComparison.Ordinal));
    }

    private void SaveSteps(JsonObject provider, string key, JsonArray steps)
    {
        var fields = ProjectDocument.GetObject(provider, "StaticFields") ?? (JsonObject)(provider["StaticFields"] = new JsonObject());
        fields[key] = steps.ToJsonString();
    }

    private static double StepProgress(JsonObject step)
        => ProjectDocument.GetDouble(step, "Progress", ProjectDocument.GetDouble(step, "Index"));

    private static object StepSnapshot(int index, JsonObject step, bool positionData)
    {
        var values = positionData ? ProjectDocument.GetObject(step, "Position") : step;
        return new
        {
            StepIndex = index,
            Progress = StepProgress(step),
            Fields = values?.Where(pair => !positionData || pair.Key is not ("Index" or "Progress"))
                .Select(pair => new { FieldId = pair.Key, Value = ProjectDocument.ReadNode(pair.Value) }).ToArray(),
        };
    }

    private object GetClipEffectSteps()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = FindProvider(clip, G("ProviderId")) ?? throw new KeyNotFoundException("Effect provider not found.");
        var (_, steps, positionData) = StepList(provider);
        var index = INull("StepIndex");
        return new
        {
            ClipId = ProjectDocument.GetGuid(clip, "Id"),
            ProviderId = ProjectDocument.GetGuid(provider, "Id"),
            DefaultFields = new object[0],
            Steps = steps.OfType<JsonObject>().OrderBy(StepProgress).Select((step, i) => (Step: step, Index: i))
                .Where(item => index is null || item.Index == index)
                .Select(item => StepSnapshot(item.Index, item.Step, positionData)).ToArray(),
        };
    }

    private object AddClipEffectStep()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = FindProvider(clip, G("ProviderId")) ?? throw new KeyNotFoundException("Effect provider not found.");
        var (key, steps, positionData) = StepList(provider);
        var step = positionData
            ? new JsonObject
            {
                ["Index"] = 0d,
                ["Position"] = new JsonObject
                {
                    ["TargetX"] = 0, ["TargetY"] = 0, ["TargetWidth"] = Document.ProjectWidth(),
                    ["TargetHeight"] = Document.ProjectHeight(), ["Rotation"] = 0d, ["Opacity"] = 1d, ["IsDelta"] = false,
                },
            }
            : new JsonObject
            {
                ["Index"] = 0d, ["StartX"] = 0, ["StartY"] = 0,
                ["Width"] = Document.ProjectWidth(), ["Height"] = Document.ProjectHeight(), ["Angle"] = 0f,
            };
        ApplyStepFields(step, positionData, FieldMap());
        steps.Add(step);
        SortSteps(steps);
        SaveSteps(provider, key, steps);
        Commit();
        return GetClipEffectSteps();
    }

    private object SetClipEffectStep()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = FindProvider(clip, G("ProviderId")) ?? throw new KeyNotFoundException("Effect provider not found.");
        var (key, steps, positionData) = StepList(provider);
        int index = I("StepIndex");
        var ordered = steps.OfType<JsonObject>().OrderBy(StepProgress).ToArray();
        if (index < 0 || index >= ordered.Length) throw new ArgumentOutOfRangeException(nameof(index));
        ApplyStepFields(ordered[index], positionData, FieldMap());
        SortSteps(steps);
        SaveSteps(provider, key, steps);
        Commit();
        return GetClipEffectSteps();
    }

    private void ApplyStepFields(JsonObject step, bool positionData, Dictionary<string, JsonNode?> fields)
    {
        var target = positionData ? ProjectDocument.GetObject(step, "Position") ?? (JsonObject)(step["Position"] = new JsonObject()) : step;
        foreach (var (field, value) in fields)
        {
            if (string.Equals(field, "Progress", StringComparison.OrdinalIgnoreCase) || string.Equals(field, "Index", StringComparison.OrdinalIgnoreCase))
            {
                double progress = ProjectDocument.GetDouble(new JsonObject { ["v"] = value?.DeepClone() }, "v");
                if (!double.IsFinite(progress) || progress is < 0 or > 1) throw new ArgumentException("Progress must be between 0 and 1.");
                step["Index"] = progress;
                continue;
            }
            target[field] = value?.DeepClone();
        }
    }

    private static void SortSteps(JsonArray steps)
    {
        var sorted = steps.OfType<JsonObject>().OrderBy(StepProgress).ToArray();
        steps.Clear();
        foreach (var step in sorted) steps.Add(step);
    }

    private object RemoveClipEffectStep()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var provider = FindProvider(clip, G("ProviderId")) ?? throw new KeyNotFoundException("Effect provider not found.");
        var (key, steps, _) = StepList(provider);
        int index = I("StepIndex");
        var ordered = steps.OfType<JsonObject>().OrderBy(StepProgress).ToArray();
        if (index < 0 || index >= ordered.Length) throw new ArgumentOutOfRangeException(nameof(index));
        steps.Remove(ordered[index]);
        SaveSteps(provider, key, steps);
        Commit();
        return GetClipEffectSteps();
    }

    #endregion

    #region value endpoints

    private static bool IsEndpoint(JsonObject provider)
        => ProjectDocument.GetString(provider, "TypeName") is "ClipValueOutput" or "ClipValueInput";

    private object GetClipValueEndpoints()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var stage = Has("Stage") ? StageValue(S("Stage")) : (int?)null;
        var endpointId = GNull("EndpointId");
        if (B("Available"))
        {
            var result = new List<object>();
            foreach (var sourceClip in Document.Clips.OfType<JsonObject>())
            {
                if (ProjectDocument.GetGuid(sourceClip, "Id") != ProjectDocument.GetGuid(clip, "Id")
                    && ProjectDocument.GetUInt(sourceClip, "StartFrame") >= ProjectDocument.GetUInt(clip, "StartFrame")) continue;
                foreach (var endpoint in Providers(sourceClip).OfType<JsonObject>().Where(provider => IsEndpoint(provider)
                    && string.Equals(ProjectDocument.GetString(provider, "TypeName"), "ClipValueOutput", StringComparison.Ordinal)))
                {
                    if (endpointId is not null && ProjectDocument.GetGuid(endpoint, "Id") != endpointId) continue;
                    if (stage is not null && StageValueOf(endpoint) != stage) continue;
                    result.Add(EndpointSnapshot(ProjectDocument.GetGuid(sourceClip, "Id"), endpoint, available: true));
                }
            }
            return result.ToArray();
        }
        return Providers(clip).OfType<JsonObject>()
            .Where(IsEndpoint)
            .Where(endpoint => endpointId is null || ProjectDocument.GetGuid(endpoint, "Id") == endpointId)
            .Where(endpoint => stage is null || StageValueOf(endpoint) == stage)
            .Select(endpoint => EndpointSnapshot(ProjectDocument.GetGuid(clip, "Id"), endpoint, available: false)).ToArray();
    }

    private static object EndpointSnapshot(Guid clipId, JsonObject endpoint, bool available)
    {
        var meta = ProjectDocument.GetObject(endpoint, "MetaData");
        return new
        {
            ClipId = clipId,
            EndpointId = ProjectDocument.GetGuid(endpoint, "Id"),
            ProviderId = ProjectDocument.GetGuid(endpoint, "Id"),
            Name = ProjectDocument.GetString(endpoint, "Name"),
            Enabled = ProjectDocument.GetBool(endpoint, "Enabled", true),
            IsExport = string.Equals(ProjectDocument.GetString(endpoint, "TypeName"), "ClipValueOutput", StringComparison.Ordinal),
            AllowCrossClip = ProjectDocument.GetBool(meta, "AllowCrossClip", true),
            ValueType = ProjectDocument.GetString(meta, "ValueType") ?? "Numeric",
            Stage = StageName(endpoint),
            SourceClipId = ProjectDocument.GetString(meta, "SourceClipId") is { } sourceClip && Guid.TryParse(sourceClip, out var sourceClipId) ? sourceClipId : Guid.Empty,
            SourceEndpointId = ProjectDocument.GetString(meta, "SourceEndpointId") is { } sourceEndpoint && Guid.TryParse(sourceEndpoint, out var sourceEndpointId) ? sourceEndpointId : Guid.Empty,
            Status = available ? "Available" : null,
        };
    }

    private object AddClipValueEndpoint()
    {
        var clip = Document.RequireClip(G("ClipId"));
        bool isInput = Has("SourceClipId");
        var endpoint = new JsonObject
        {
            ["Id"] = Guid.NewGuid().ToString("D"),
            ["TypeName"] = isInput ? "ClipValueInput" : "ClipValueOutput",
            ["FromPlugin"] = ProjectDocument.InternalPluginId,
            ["Name"] = S("Name") ?? (isInput ? "Clip Value Input" : "Clip Value Output"),
            ["Enabled"] = true,
            ["Stage"] = StageValue(S("Stage")),
            ["AnchorsBindingState"] = new JsonObject(),
            ["StaticFields"] = new JsonObject(),
            ["MetaData"] = new JsonObject
            {
                ["ValueType"] = S("ValueType") ?? "Numeric",
                ["AllowCrossClip"] = true,
            },
        };
        if (isInput)
        {
            var meta = (JsonObject)endpoint["MetaData"]!;
            meta["SourceClipId"] = G("SourceClipId").ToString("D");
            meta["SourceEndpointId"] = G("SourceEndpointId").ToString("D");
            endpoint["AnchorsBindingState"] = new JsonObject { [InputKey] = G("SourceEndpointId").ToString("D") };
        }
        Providers(clip).Add(endpoint);
        Commit();
        return EndpointSnapshot(ProjectDocument.GetGuid(clip, "Id"), endpoint, available: false);
    }

    private object SetClipValueEndpoint()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var endpoint = FindProvider(clip, G("EndpointId")) is { } found && IsEndpoint(found) ? found
            : throw new KeyNotFoundException("Clip value endpoint not found.");
        if (Has("Name")) endpoint["Name"] = ReqS("Name");
        if (Has("Enabled")) endpoint["Enabled"] = B("Enabled");
        if (Has("Stage")) endpoint["Stage"] = StageValue(ReqS("Stage"));
        var meta = ProjectDocument.GetObject(endpoint, "MetaData") ?? (JsonObject)(endpoint["MetaData"] = new JsonObject());
        if (Has("ValueType")) meta["ValueType"] = ReqS("ValueType");
        if (Has("SourceClipId")) meta["SourceClipId"] = G("SourceClipId").ToString("D");
        if (Has("SourceEndpointId")) meta["SourceEndpointId"] = G("SourceEndpointId").ToString("D");
        Commit();
        return EndpointSnapshot(ProjectDocument.GetGuid(clip, "Id"), endpoint, available: false);
    }

    private object? RemoveClipValueEndpoint()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var endpoint = FindProvider(clip, G("EndpointId")) ?? throw new KeyNotFoundException("Clip value endpoint not found.");
        var id = ProjectDocument.GetGuid(endpoint, "Id");
        Providers(clip).Remove(endpoint);
        foreach (var provider in Providers(clip).OfType<JsonObject>()) ClearReferences(provider, id);
        Commit();
        return null;
    }

    #endregion

    #region transforms

    private object GetTransformTypes()
    {
        bool audio = B("Audio");
        var typeName = S("TypeName");
        return Catalog().Effects
            .Where(effect => string.Equals(effect.EffectType, "Transform", StringComparison.Ordinal))
            .Where(effect => audio == effect.TypeName.StartsWith("Audio", StringComparison.OrdinalIgnoreCase))
            .Where(effect => string.IsNullOrEmpty(typeName) || effect.TypeName.Equals(typeName, StringComparison.OrdinalIgnoreCase))
            .Select(effect => new
            {
                TypeName = effect.TypeName,
                Name = effect.Name,
                Definition = "SupportOneInput, SupportTwoInput",
                SupportsOneInput = true,
                SupportsTwoInput = true,
                Fields = effect.Fields.Select(FieldSnapshot).ToArray(),
            }).ToArray();
    }

    private object GetClipTransforms()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var side = S("Side");
        var sides = side is null ? new[] { "Left", "Right" } : new[] { side };
        var result = new List<object>();
        foreach (var candidate in Document.Clips.OfType<JsonObject>())
            foreach (var provider in Providers(candidate).OfType<JsonObject>())
            {
                var metadata = ProjectDocument.GetObject(provider, "MetaData");
                var providerSide = ProjectDocument.GetString(metadata, "TransformSide");
                if (providerSide is null || !sides.Contains(providerSide, StringComparer.OrdinalIgnoreCase)) continue;
                var next = ProjectDocument.GetString(metadata, "TransformNextClipId");
                if (ProjectDocument.GetGuid(candidate, "Id") != ProjectDocument.GetGuid(clip, "Id")
                    && !string.Equals(next, ProjectDocument.GetGuid(clip, "Id").ToString("D"), StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(TransformSnapshot(clip, candidate, provider, providerSide));
            }
        return result.ToArray();
    }

    private object TransformSnapshot(JsonObject requested, JsonObject owner, JsonObject provider, string side)
    {
        var metadata = ProjectDocument.GetObject(provider, "MetaData");
        return new
        {
            ClipId = ProjectDocument.GetGuid(requested, "Id"),
            OwnerClipId = ProjectDocument.GetGuid(owner, "Id"),
            ProviderId = ProjectDocument.GetGuid(provider, "Id"),
            Side = side,
            TypeName = ProjectDocument.GetString(provider, "TypeName"),
            Name = ProjectDocument.GetString(provider, "Name"),
            Enabled = ProjectDocument.GetBool(provider, "Enabled", true),
            NeighborClipId = Guid.TryParse(ProjectDocument.GetString(metadata, "TransformNextClipId"), out var next) ? next : (Guid?)null,
            InputMode = ProjectDocument.GetString(metadata, "TransformInputMode") ?? "OneInput",
            DurationFrames = ProjectDocument.GetUInt(metadata, "TransformDuration"),
            RenderOrder = ProjectDocument.GetString(metadata, "TransformRenderOrder") ?? "BeforeEffects",
            ResolvedDurationFrames = ProjectDocument.GetUInt(metadata, "TransformDuration"),
            Provider = ProviderSnapshot(ProjectDocument.GetGuid(owner, "Id"), provider),
        };
    }

    private object SetClipTransform()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var side = ReqS("Side");
        var existing = FindTransform(clip, side);
        var provider = existing ?? NewProvider(ReqS("TypeName"), null, true, null);
        if (existing is not null && Has("TypeName") && !string.Equals(ProjectDocument.GetString(provider, "TypeName"), S("TypeName"), StringComparison.Ordinal))
        {
            Providers(clip).Remove(existing);
            existing = null;
            provider = NewProvider(ReqS("TypeName"), null, true, null);
        }
        var stageCapability = Capability(ProjectDocument.GetString(provider, "TypeName"));
        if (stageCapability is not null)
            provider["Stage"] = StageValue(stageCapability.SupportedStages.FirstOrDefault() ?? "Render");
        if (Fields() is { } fields) ApplyProviderFields(provider, fields, B("ResetToDefaults"));
        if (B("ResetToDefaults")) provider["StaticFields"] = new JsonObject();
        var metadata = ProjectDocument.GetObject(provider, "MetaData") ?? (JsonObject)(provider["MetaData"] = new JsonObject());
        metadata["TransformSide"] = side;
        metadata["TransformInputMode"] = S("InputMode") ?? ProjectDocument.GetString(metadata, "TransformInputMode") ?? "OneInput";
        metadata["TransformDuration"] = U("DurationFrames", ProjectDocument.GetUInt(metadata, "TransformDuration", Document.FrameRate() / 2));
        metadata["TransformRenderOrder"] = S("RenderOrder") ?? ProjectDocument.GetString(metadata, "TransformRenderOrder") ?? "BeforeEffects";
        if (Has("Enabled")) provider["Enabled"] = B("Enabled");
        if (string.Equals(ProjectDocument.GetString(metadata, "TransformInputMode"), "TwoInput", StringComparison.Ordinal))
        {
            var neighbor = NeighborClip(clip, side);
            if (neighbor is null) throw new ArgumentException("A two-input transform requires a neighboring clip.");
            metadata["TransformNextClipId"] = ProjectDocument.GetGuid(neighbor, "Id").ToString("D");
        }
        if (existing is null) Providers(clip).Add(provider);
        Commit();
        return TransformSnapshot(clip, clip, provider, side);
    }

    private JsonObject? FindTransform(JsonObject clip, string side)
        => Providers(clip).OfType<JsonObject>().FirstOrDefault(provider =>
            string.Equals(ProjectDocument.GetString(ProjectDocument.GetObject(provider, "MetaData"), "TransformSide"), side, StringComparison.OrdinalIgnoreCase));

    private JsonObject? NeighborClip(JsonObject clip, string side)
    {
        int track = ProjectDocument.GetInt(clip, "LayerIndex");
        uint start = ProjectDocument.GetUInt(clip, "StartFrame");
        var candidates = Document.Clips.OfType<JsonObject>()
            .Where(item => ProjectDocument.GetInt(item, "LayerIndex") == track
                && ProjectDocument.GetBool(item, "ShouldDisplayInUI", true)
                && ProjectDocument.GetInt(item, "ClipType") != (int)ClipType.AudioClip)
            .OrderBy(item => ProjectDocument.GetUInt(item, "StartFrame"));
        return side == "Right"
            ? candidates.FirstOrDefault(item => ProjectDocument.GetUInt(item, "StartFrame") >= start + ProjectDocument.GetUInt(clip, "Duration"))
            : candidates.LastOrDefault(item => ProjectDocument.GetUInt(item, "StartFrame") + ProjectDocument.GetUInt(item, "Duration") <= start);
    }

    private object? RemoveClipTransform()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var side = ReqS("Side");
        var provider = FindTransform(clip, side) ?? throw new KeyNotFoundException("Clip transform not found.");
        Providers(clip).Remove(provider);
        Commit();
        return null;
    }

    private object GetClipTransformPreview()
    {
        var clip = Document.RequireClip(G("ClipId"));
        var side = ReqS("Side");
        var provider = FindTransform(clip, side)
            ?? throw new InvalidOperationException("The clip has no saved transform on that side. Configure it with Set-ProjectClipTransform first.");
        var metadata = ProjectDocument.GetObject(provider, "MetaData");
        uint duration = ProjectDocument.GetUInt(metadata, "TransformDuration");
        if (duration == 0) duration = Math.Max(1, Document.FrameRate() / 2);
        uint start = ProjectDocument.GetUInt(clip, "StartFrame");
        uint clipEnd = start + ProjectDocument.GetUInt(clip, "Duration");
        uint from = side.Equals("Right", StringComparison.OrdinalIgnoreCase)
            ? Math.Min(clipEnd, Document.RenderDuration() > duration ? clipEnd : start)
            : start + Math.Max(0, ProjectDocument.GetUInt(clip, "Duration") - duration);
        if ((ulong)from + duration > Document.RenderDuration())
            duration = (uint)Math.Max(1, (long)Document.RenderDuration() - from);
        var sessionId = _connection.EnsureRenderSession(_token);
        var artifact = _connection.Render.RenderTimelineSegmentAsync(new TimelineSegmentRequest
        {
            SessionId = sessionId,
            StartFrame = from,
            Length = duration,
            Width = Document.ProjectWidth(),
            Height = Document.ProjectHeight(),
            FrameRate = checked((int)Document.FrameRate()),
            IncludeAudio = false,
        }, _token).AsTask().GetAwaiter().GetResult();
        return new
        {
            ClipId = ProjectDocument.GetGuid(clip, "Id"),
            Side = side,
            Path = _connection.ResolveArtifactPath(artifact, Document.ProjectRoot, _token),
            StartFrame = from,
            DurationFrames = duration,
            WidthPixels = artifact.Width,
            HeightPixels = artifact.Height,
        };
    }

    #endregion

    #region external sources

    private object GetExternalSources()
    {
        var catalog = _connection.Render.ListProjectExternalSourcesAsync(new() { ProjectRoot = Document.ProjectRoot }, _token)
            .AsTask().GetAwaiter().GetResult();
        var clientId = GNull("ClientId");
        var importId = GNull("ImportId");
        var result = catalog.Sources
            .Where(source => importId is null || source.ImportId == importId)
            .Where(source => clientId is null || source.ImportId == clientId)
            .Select(source => new
            {
                Kind = "Project",
                ImportId = source.ImportId,
                source.Name,
                source.Version,
                source.Author,
                source.Description,
                source.Directory,
                source.Loaded,
                source.Error,
                source.ManifestId,
                source.ManifestSha256,
                VideoSources = source.Sources,
                AudioSources = source.AudioSources,
                MaskSources = source.MaskSources,
            }).ToList();
        if (importId is null)
        {
            var clients = _connection.Render.ListExternalVideoSourceClientsAsync(_token).AsTask().GetAwaiter().GetResult();
            foreach (var client in clients.Clients.Where(item => clientId is null || item.ClientId == clientId))
                result.Add(new
                {
                    Kind = "Rpc",
                    ImportId = client.ClientId,
                    Name = client.ClientName,
                    Version = "",
                    Author = "",
                    Description = "",
                    Directory = "",
                    Loaded = client.Loaded,
                    Error = "",
                    ManifestId = "",
                    ManifestSha256 = "",
                    VideoSources = client.Sources,
                    AudioSources = client.AudioSources,
                    MaskSources = client.MaskSources,
                });
        }
        return result.ToArray();
    }

    private object AddExternalSource()
    {
        var path = GetUnresolvedPath(ReqS("FilePath"));
        var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;
        var manifestPath = Path.Combine(directory, "external-source.json");
        if (!File.Exists(manifestPath)) throw new FileNotFoundException("External source manifest not found.", manifestPath);
        var importId = Guid.NewGuid();
        var relative = Path.Combine("externalSource", importId.ToString("N"));
        var destination = Path.Combine(Document.ProjectRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (Directory.Exists(destination)) Directory.Delete(destination, true);
        CopyDirectory(directory, destination);
        var manifestBytes = File.ReadAllBytes(Path.Combine(destination, "external-source.json"));
        var manifest = JsonSerializer.Deserialize<ProjectExternalSourceManifest>(manifestBytes,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidDataException("Invalid external source manifest.");
        var index = ReadExternalIndex();
        index["Assets"]!.AsArray().Add(new JsonObject
        {
            ["ImportId"] = importId.ToString("D"),
            ["Directory"] = relative.Replace('\\', '/'),
            ["ManifestSha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifestBytes)).ToLowerInvariant(),
            ["Manifest"] = JsonSerializer.SerializeToNode(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            ["CreatedAt"] = DateTime.UtcNow.ToString("O"),
            ["Sources"] = new JsonArray(),
            ["AudioSources"] = new JsonArray(),
            ["MaskSources"] = new JsonArray(),
        });
        WriteExternalIndex(index);
        if (B("Loaded", true)) SetExternalSourcesLoaded(importId, true);
        Commit();
        return new { ImportId = importId, Name = manifest.Name, Directory = relative };
    }

    private JsonObject ReadExternalIndex()
    {
        var path = Path.Combine(Document.ProjectRoot, "externalSource", "index.json");
        if (!File.Exists(path)) return new JsonObject { ["Version"] = 1, ["Assets"] = new JsonArray() };
        return ProjectDocument.ParseObject(File.ReadAllText(path), "external source index");
    }

    private void WriteExternalIndex(JsonObject index)
    {
        var directory = Path.Combine(Document.ProjectRoot, "externalSource");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "index.json"), index.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private object SetExternalSource()
    {
        bool loaded = B("Loaded");
        if (Has("ClientId") && !Has("ImportId"))
        {
            var clientId = G("ClientId");
            _connection.Render.ManageExternalVideoSourceClientAsync(new()
            {
                ClientId = clientId,
                Action = loaded ? ExternalVideoSourceClientAction.Load : ExternalVideoSourceClientAction.Unload,
            }, _token).AsTask().GetAwaiter().GetResult();
            return new { ClientId = clientId, Loaded = loaded };
        }
        var importId = G("ImportId");
        SetExternalSourcesLoaded(importId, loaded);
        return new { ImportId = importId, Loaded = loaded };
    }

    private void SetExternalSourcesLoaded(Guid importId, bool loaded)
    {
        var index = ReadExternalIndex();
        var approvals = new List<ProjectExternalSourceApproval>();
        foreach (var asset in index["Assets"]!.AsArray().OfType<JsonObject>())
        {
            var id = ProjectDocument.GetGuid(asset, "ImportId");
            if (!loaded && id != importId) continue;
            approvals.Add(new ProjectExternalSourceApproval
            {
                ImportId = id,
                ManifestSha256 = ProjectDocument.GetString(asset, "ManifestSha256") ?? "",
            });
        }
        _connection.Render.SetProjectExternalSourcesAsync(new()
        {
            ProjectRoot = Document.ProjectRoot,
            AllowedSources = approvals,
        }, _token).AsTask().GetAwaiter().GetResult();
    }

    private object RemoveExternalSource()
    {
        if (Has("ClientId") && !Has("ImportId"))
        {
            var clientId = G("ClientId");
            _connection.Render.ManageExternalVideoSourceClientAsync(new()
            {
                ClientId = clientId,
                Action = ExternalVideoSourceClientAction.Remove,
            }, _token).AsTask().GetAwaiter().GetResult();
            return new { ClientId = clientId, Removed = true };
        }
        var importId = G("ImportId");
        var index = ReadExternalIndex();
        var assets = index["Assets"]!.AsArray();
        for (int i = assets.Count - 1; i >= 0; i--)
            if (assets[i] is JsonObject asset && ProjectDocument.GetGuid(asset, "ImportId") == importId)
            {
                var directory = ProjectDocument.GetString(asset, "Directory");
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    var path = Path.Combine(Document.ProjectRoot, directory.Replace('/', Path.DirectorySeparatorChar));
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                }
                assets.RemoveAt(i);
            }
        WriteExternalIndex(index);
        SetExternalSourcesLoaded(Guid.Empty, true);
        Commit();
        return null;
    }

    #endregion

    #region preview and export

    private object GetFramePreview(bool clipPreview)
    {
        var sessionId = _connection.EnsureRenderSession(_token);
        var document = Document;
        if (clipPreview)
        {
            var clipId = G("ClipId");
            var clip = document.RequireClip(clipId);
            uint frame = U("FrameIndex");
            uint start = ProjectDocument.GetUInt(clip, "StartFrame");
            if (frame < start || frame >= start + ProjectDocument.GetUInt(clip, "Duration"))
                throw new ArgumentOutOfRangeException("FrameIndex", "FrameIndex must be inside the clip.");
            var artifact = _connection.Render.RenderClipPreviewAsync(new ClipPreviewRequest
            {
                SessionId = sessionId,
                ClipId = clipId,
                FrameIndex = frame,
                CanvasWidth = document.ProjectWidth(),
                CanvasHeight = document.ProjectHeight(),
                ProjectWidth = document.ProjectWidth(),
                ProjectHeight = document.ProjectHeight(),
                PreferredPixelFormat = PreviewPixelFormat.PngImage,
            }, _token).AsTask().GetAwaiter().GetResult();
            return ArtifactSnapshot(document, artifact, frame, clipId);
        }
        else
        {
            uint frame = U("FrameIndex");
            var artifact = _connection.Render.RenderTimelineFrameAsync(new TimelineFrameRequest
            {
                SessionId = sessionId,
                FrameIndex = frame,
                Width = I("WidthPixels", document.ProjectWidth()),
                Height = I("HeightPixels", document.ProjectHeight()),
                PreferredPixelFormat = PreviewPixelFormat.PngImage,
            }, _token).AsTask().GetAwaiter().GetResult();
            return ArtifactSnapshot(document, artifact, frame, null);
        }
    }

    private object ArtifactSnapshot(ProjectDocument document, RenderArtifact artifact, uint frame, Guid? clipId) => new
    {
        Path = _connection.ResolveArtifactPath(artifact, document.ProjectRoot, _token),
        artifact.ProjectRelativePath,
        FrameIndex = frame,
        ClipId = clipId,
        WidthPixels = artifact.Width,
        HeightPixels = artifact.Height,
        CacheHit = artifact.CacheHit,
    };

    private object ExportFrameSequence()
    {
        var document = Document;
        uint start = U("StartFrame");
        int count = checked((int)U("FrameCount"));
        int width = I("WidthPixels", document.ProjectWidth());
        int height = I("HeightPixels", document.ProjectHeight());
        if (count <= 0 || (ulong)start + (ulong)count > document.RenderDuration())
            throw new ArgumentOutOfRangeException("FrameCount", "The requested range is outside the project timeline.");
        var sessionId = _connection.EnsureRenderSession(_token);
        var job = _connection.Render.RenderProjectAsync(new RenderProjectRequest
        {
            SessionId = sessionId,
            Width = width,
            Height = height,
            FrameRate = checked((int)document.FrameRate()),
            ExportFrameSequence = true,
            StartFrame = start,
            FrameCount = (uint)count,
            FrameSequenceOptions = new FrameSequenceRenderOptions(),
        }, _token).AsTask().GetAwaiter().GetResult();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(5, I("TimeoutSeconds", 60)));
        while (job.State is RenderJobState.Queued or RenderJobState.Running)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Frame sequence export timed out; rendered frames remain in the project cache.");
            Thread.Sleep(250);
            job = _connection.Render.GetJobStatusAsync(job.JobId, _token).AsTask().GetAwaiter().GetResult();
            _progress?.Invoke((int)Math.Clamp(job.Progress * 100, 0, 100));
        }
        if (job.State == RenderJobState.Failed) throw new InvalidOperationException(job.Error?.Message ?? "Frame sequence export failed.");
        if (job.State == RenderJobState.Canceled) throw new OperationCanceledException("Frame sequence export was canceled.");
        return job.FrameArtifacts.Select((artifact, index) => new
        {
            Path = _connection.ResolveArtifactPath(artifact, document.ProjectRoot, _token),
            FrameIndex = start + (uint)index,
            WidthPixels = artifact.Width,
            HeightPixels = artifact.Height,
            FrameRate = artifact.FrameRate,
        }).ToArray();
    }

    private object ExportAudioSamples()
    {
        var document = Document;
        uint start = U("StartFrame");
        uint count = U("FrameCount");
        if (count == 0 || (ulong)start + count > document.RenderDuration())
            throw new ArgumentOutOfRangeException("FrameCount", "The requested range is outside the project timeline.");
        int sampleRate = I("SampleRate", 96000);
        int channels = I("Channels", 2);
        if (sampleRate < 8000) throw new ArgumentOutOfRangeException("SampleRate");
        if (channels is < 1 or > 8) throw new ArgumentOutOfRangeException("Channels");
        var sessionId = _connection.EnsureRenderSession(_token);
        var artifact = _connection.Render.RenderAudioSegmentAsync(new AudioSegmentRequest
        {
            SessionId = sessionId,
            StartFrame = start,
            Length = count,
            FrameRate = checked((int)document.FrameRate()),
            SampleRate = sampleRate,
            Channels = channels,
            Temporary = false,
        }, _token).AsTask().GetAwaiter().GetResult();
        return new
        {
            Path = _connection.ResolveArtifactPath(artifact, document.ProjectRoot, _token),
            StartFrame = start,
            FrameCount = count,
            FrameRate = document.FrameRate(),
            SampleRate = sampleRate,
            Channels = channels,
            BitsPerSample = 16,
        };
    }

    #endregion
}
