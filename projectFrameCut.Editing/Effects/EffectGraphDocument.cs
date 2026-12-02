using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

public static class EffectGraphDocument
{
    public static void Connect(EffectGroupTemplate template, Guid from, string output, Guid to, string input, string source)
    {
        template.Providers.Single(p => p.Id == to).AnchorsBindingState[input] = source;
        foreach (var group in template.Groups)
        {
            var members = Members(group, template.Groups);
            bool sourceInGroup = members.Contains(from), targetInGroup = members.Contains(to);
            if (sourceInGroup && targetInGroup)
                group.Ports.RemoveAll(p => p.IsInput && p.ProviderId == to && p.FieldId == input);
            if (sourceInGroup == targetInGroup) continue;
            var port = new EffectGroupPort
            {
                ProviderId = targetInGroup ? to : from, FieldId = targetInGroup ? input : output,
                IsInput = targetInGroup, Name = targetInGroup ? input : output
            };
            if (!group.Ports.Any(p => SamePort(p, port))) group.Ports.Add(port);
        }
    }

    public static void Disconnect(EffectGroupTemplate template, Guid target, string field)
        => template.Providers.Single(p => p.Id == target).AnchorsBindingState.Remove(field);

    public static void SetPublicPort(EffectGroupTemplate template, EffectGroupPort port, string? field)
    {
        foreach (var group in template.Groups)
        {
            if (field is null) group.Ports.RemoveAll(p => SamePort(p, port));
            else foreach (var matched in group.Ports.Where(p => SamePort(p, port))) matched.FieldId = field;
        }
    }

    public static bool SamePort(EffectGroupPort a, EffectGroupPort b)
        => a.ProviderId == b.ProviderId && a.FieldId == b.FieldId && a.IsInput == b.IsInput;

    public static string ResolveSource(JsonElement parameters, IReadOnlyDictionary<Guid, IEffectProvider> providers, Func<IEffectProvider, bool> canBindOutput)
    {
        string source;
        if (parameters.TryGetProperty("BuiltIn", out var builtin))
        {
            switch (builtin.GetString()?.ToLowerInvariant())
            {
                case "frame":
                    source = ValueProviderFrameContext.BuiltInFrameProviderId;
                    break;
                case "progress":
                    source = ValueProviderFrameContext.BuiltInProgressProviderId;
                    break;
                default:
                    throw new ArgumentException("Unknown built-in binding source.");
            }
        }
        else if (parameters.TryGetProperty("ClipInput", out var input) && input.GetBoolean())
        {
            source = IEffectProvider.InputAnchorGUID.ToString();
        }
        else if (parameters.TryGetProperty("SourceProviderId", out var provider))
        {
            if (parameters.TryGetProperty("SourceOutputFieldId", out var output))
            {
                source = EffectProviderOutputExtensions.CreateOutputSourceId(provider.GetGuid(), output.GetString()!);
            }
            else
            {
                source = provider.GetGuid().ToString();
            }
        }
        else
        {
            if (!parameters.TryGetProperty("SourceId", out var id))
            {
                throw new ArgumentException("A binding source is required.");
            }
            source = id.GetString()!;
        }

        if (ValueProviderFrameContext.IsBuiltInSource(source))
        {
            return source;
        }
        if (!EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var sourceId, out var outputId))
        {
            throw new ArgumentException($"Invalid binding source '{source}'.");
        }
        if (sourceId == IEffectProvider.InputAnchorGUID && outputId is null)
        {
            return sourceId.ToString();
        }
        if (!providers.TryGetValue(sourceId, out var from) || !canBindOutput(from)
            || !from.TryGetOutputField(outputId, out _))
        {
            throw new ArgumentException("Select an available provider output port.");
        }
        return outputId is null ? sourceId.ToString() : EffectProviderOutputExtensions.CreateOutputSourceId(sourceId, outputId);
    }

    public static void SetBinding(IEffectProvider provider, string fieldId, string? source, IReadOnlyDictionary<string, IEffectArgumentField> inputFields)
    {
        if (string.IsNullOrWhiteSpace(fieldId) || EffectProviderAnchorExtensions.IsOutputBindingKey(fieldId))
        {
            throw new ArgumentException("Select an input field.");
        }
        bool declared = inputFields.TryGetValue(fieldId, out var field);
        if (!declared && (source is not null || !provider.AnchorsBindingState.ContainsKey(fieldId)))
        {
            throw new ArgumentException($"Unknown input field '{fieldId}'.");
        }
        if (source is not null && field!.FieldType.HasFlag(EffectArgumentFieldType.CannotBeDynamic))
        {
            throw new ArgumentException($"Field '{fieldId}' cannot be bound.");
        }
        if (fieldId == EffectProviderAnchorExtensions.InputKey)
        {
            if (source is null)
            {
                provider.DisconnectMainInput();
            }
            else
            {
                provider.SetMainInputSource(source);
            }
        }
        else if (source is null)
        {
            provider.ClearFieldBinding(fieldId);
        }
        else
        {
            provider.SetFieldBinding(fieldId, source);
        }
    }

    public static HashSet<Guid> Members(EffectGroup group, IReadOnlyList<EffectGroup> groups)
    {
        var result = new HashSet<Guid>();
        var visiting = new HashSet<Guid>();
        void Visit(EffectGroup g)
        {
            if (!visiting.Add(g.Id)) throw new InvalidOperationException("Effect group nesting cycle.");
            result.UnionWith(g.ProviderIds);
            foreach (var id in g.ChildGroupIds)
                Visit(groups.SingleOrDefault(c => c.Id == id) ?? throw new InvalidOperationException("Missing child effect group."));
            visiting.Remove(g.Id);
        }
        Visit(group);
        return result;
    }

}
