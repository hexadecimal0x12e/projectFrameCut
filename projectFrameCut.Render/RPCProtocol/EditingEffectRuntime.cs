using projectFrameCut.Editing;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

/// <summary>
/// Bridges the plugin/render runtime into the editing backend. All effect parameter
/// decisions live in <see cref="EffectEditingService"/>; this adapter only exposes the
/// provider factories and graph operations that require loaded plugins.
/// </summary>
public sealed partial class EditingEffectRuntime : IEffectEditingRuntime, IEffectGraphEditingRuntime
{
    public static EditingEffectRuntime Instance { get; } = new();

    private readonly Action? initialize;
    private bool initialized;
    private string? initializationError;

    public EditingEffectRuntime(Action? initialize = null) => this.initialize = initialize;

    private bool Ensured()
    {
        if (PluginManager.Inited) return true;
        if (initialize is null || initialized) return false;
        initialized = true;
        try { initialize(); }
        catch (Exception ex)
        {
            initializationError = ex.Message;
            Logger.Log(ex, "Initialize effect provider runtime for the editing backend");
        }
        return PluginManager.Inited;
    }

    public bool IsAvailable => Ensured() && EffectHelper.EffectsProviderEnum.Count > 0;

    public string? UnavailableReason => IsAvailable
        ? null
        : initializationError is not null
            ? $"The effect provider runtime failed to initialize: {initializationError}"
            : PluginManager.Inited
                ? "No effect providers were registered by the loaded plugins."
                : "The render runtime (plugin manager) has not been initialized in this editing process.";

    public IReadOnlyDictionary<string, Func<IEffectProvider>> Factories => EffectHelper.EffectsProviderEnum;

    public Dictionary<Guid, IEffectProvider> RestoreProviders(EffectProviderJSONStructure[]? providers,
        out IReadOnlyList<EffectPanelDiagnostic> diagnostics)
    {
        var restored = EffectBindingHelper.MigrateToEffectProviders(providers, null, out var problems);
        diagnostics = problems.Select(p => new EffectPanelDiagnostic
        {
            ProviderId = p.ProviderId, Code = p.Code, Message = p.Message, FieldId = p.FieldId,
        }).ToArray();
        return restored;
    }

    public EffectProviderJSONStructure SerializeProvider(IEffectProvider provider)
        => EffectBindingHelper.SerializeProvider(provider);

    public IReadOnlyList<EffectPanelDiagnostic> ValidateBindings(IReadOnlyDictionary<Guid, IEffectProvider> providers,
        EffectFieldTypeResolution types, bool dynamicEffects)
        => EffectBindingHelper.ValidateBindings(providers, types, dynamicEffects)
            .Select(d => new EffectPanelDiagnostic { ProviderId = d.ProviderId, Code = d.Code, Message = d.Message, FieldId = d.FieldId })
            .ToArray();

    public bool HasTypeErrors(EffectFieldTypeResolution types, bool dynamicEffects)
        => types.Diagnostics.Any(d => d.Code != "BindingCycle" || !dynamicEffects);

    public void NormalizeDraftProviders(DraftStructureJSON draft)
        => EffectBindingHelper.NormalizeDraftProviders(draft);

    public void NormalizeClipProviders(ClipDraftDTO clip)
        => EffectBindingHelper.NormalizeClipProviders(clip);

    public void AutoConnectProviderToOutput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider, EffectTarget target)
        => EffectBindingHelper.AutoConnectProviderToOutput(providers, provider, target);

    public void AutoConnectProviderToInput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider)
        => EffectBindingHelper.AutoConnectProviderToInput(providers, provider);

    public void MaterializeFields(IEnumerable<IEffectProvider> providers)
        => EffectBindingHelper.MaterializeFields(providers);

    public bool RemoveProvider(IDictionary<Guid, IEffectProvider> providers, Guid providerId)
        => EffectBindingHelper.RemoveProvider(providers, providerId);

    public void SetFinalOutput(IDictionary<Guid, IEffectProvider> providers, Guid? providerId, EffectStage stage, string? outputId = null)
        => EffectBindingHelper.SetFinalOutput(providers, providerId, stage, outputId);

    public void RemoveReferencesTo(IEnumerable<IEffectProvider> providers, string sourceId)
        => EffectBindingHelper.RemoveReferencesTo(providers, sourceId);

    public IEffectProvider? CreateMixturePlaceholder() => new ClassicOverlayMixtureProvider();
    public IEffectProvider? CreateAudioMixturePlaceholder() => new AudioMixtureProvider();

    public EffectGroupTemplate ParseMermaid(string text) => EffectGroupMermaid.Parse(text, validateTemplate: false);

    public void ValidateGroups(List<EffectGroup> groups, IReadOnlyDictionary<Guid, IEffectProvider> providers)
        => EffectGroupHelper.Validate(groups, providers);

    public Dictionary<Guid, IEffectProvider> InspectTemplate(EffectGroupTemplate template, out IReadOnlyList<EffectPanelDiagnostic> diagnostics)
    {
        var problems = new List<EffectBindingHelper.BindingDiagnostic>();
        try { EffectGroupHelper.ValidateTemplate(template); }
        catch (InvalidOperationException ex) { problems.Add(new(null, "InvalidGroupTemplate", ex.Message)); }
        var providers = EffectBindingHelper.MigrateToEffectProviders(EffectGroupHelper.Copy(template.Providers), null,
            out var restoration, normalizeBindings: false);
        problems.AddRange(restoration);
        foreach (var provider in providers.Values)
            if (!EffectGroupHelper.CanGroup(provider, providers))
                problems.Add(new(provider.Id, "ForbiddenGroupNode", "This provider cannot be included in an effect group."));
        try { EffectGroupMermaid.ValidatePorts(template, providers); }
        catch (EffectGroupMermaid.ValidationException ex) { problems.AddRange(ex.Diagnostics); }
        if (providers.Count == template.Providers.Length)
        {
            try { EffectGroupHelper.Validate(template.Groups, providers); }
            catch (InvalidOperationException ex) { problems.Add(new(null, "InvalidGroup", ex.Message)); }
        }
        problems.AddRange(EffectBindingHelper.ValidateBindings(providers, forward: true));
        diagnostics = problems.Distinct().Select(p => new EffectPanelDiagnostic
        {
            ProviderId = p.ProviderId, FieldId = p.FieldId, Code = p.Code, Message = p.Message
        }).ToArray();
        return providers;
    }
}
