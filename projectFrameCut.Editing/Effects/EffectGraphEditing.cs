using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

public interface IEffectGraphEditingRuntime
{
    EffectGroupTemplate ParseMermaid(string text);
    Dictionary<Guid, IEffectProvider> InspectTemplate(EffectGroupTemplate template, out IReadOnlyList<EffectPanelDiagnostic> diagnostics);
    void ValidateGroups(List<EffectGroup> groups, IReadOnlyDictionary<Guid, IEffectProvider> providers);
}

internal sealed partial class EffectEditingService
{
    internal EffectGraphResponse ValidateGraph(EffectGraphRequest request)
    {
        if (_runtime is IEffectGraphEditingRuntime graph && (!string.IsNullOrWhiteSpace(request.MermaidText) || !string.IsNullOrWhiteSpace(request.TemplateJson)))
        {
            var template = string.IsNullOrWhiteSpace(request.MermaidText)
                ? Decode<EffectGroupTemplate>(request.TemplateJson) : graph.ParseMermaid(request.MermaidText);
            IReadOnlyList<EffectPanelDiagnostic> diagnostics = [];
            if (_runtime.IsAvailable) _ = graph.InspectTemplate(template, out diagnostics);
            return new() { TemplateJson = Encode(template), DiagnosticsJson = Encode(diagnostics) };
        }

        if (!_runtime.IsAvailable) throw new InvalidOperationException(_runtime.UnavailableReason);
        _ = RestoreGraph(ParseProviders(request.ProvidersJson), request.DynamicEffects, out var problems);
        return new() { DiagnosticsJson = Encode(problems) };
    }

    internal IReadOnlyList<EffectPanelDiagnostic> SetGraph(ClipDraftDTO clip, JsonElement args)
    {
        var nodes = args.GetProperty("Providers").Deserialize<EffectProviderJSONStructure[]>(Options) ?? [];
        bool dynamicEffects = args.TryGetProperty("DynamicEffects", out var dynamicValue) && dynamicValue.GetBoolean();
        bool allowUnresolved = args.TryGetProperty("AllowUnresolved", out var unresolved) && unresolved.GetBoolean();
        if (!allowUnresolved && !_runtime.IsAvailable) throw new InvalidOperationException(_runtime.UnavailableReason);
        IReadOnlyList<EffectPanelDiagnostic> diagnostics = [];
        var providers = _runtime.IsAvailable ? RestoreGraph(nodes, dynamicEffects, out diagnostics) : [];
        if (!allowUnresolved && diagnostics.Count > 0)
            throw new ArgumentException(diagnostics[0].Message);
        if (args.TryGetProperty("Groups", out var groupsJson))
        {
            var groups = groupsJson.Deserialize<List<EffectGroup>>(Options) ?? [];
            if (_runtime.IsAvailable && _runtime is IEffectGraphEditingRuntime graph)
            {
                try { graph.ValidateGroups(groups, providers); }
                catch (InvalidOperationException ex) when (allowUnresolved)
                {
                    diagnostics = [.. diagnostics, new() { Code = "InvalidGroup", Message = ex.Message }];
                }
            }
            var data = clip.MetaData ??= new();
            if (groups.Count == 0) data.Remove("__EffectGroups_v1__");
            else data["__EffectGroups_v1__"] = Encode(groups);
        }
        clip.EffectProviders = nodes;
        return diagnostics;
    }

    private Dictionary<Guid, IEffectProvider> RestoreGraph(EffectProviderJSONStructure[]? nodes, bool dynamicEffects,
        out IReadOnlyList<EffectPanelDiagnostic> diagnostics)
    {
        var providers = _runtime.RestoreProviders(nodes, out var restoration);
        var types = EffectFieldTypeResolution.ResolveAsync(providers).GetAwaiter().GetResult();
        diagnostics = restoration.Concat(_runtime.ValidateBindings(providers, types, dynamicEffects)).ToArray();
        return providers;
    }
}
