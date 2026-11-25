using projectFrameCut.Editing;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

/// <summary>
/// Bridges the plugin/render runtime into the editing backend. All effect parameter
/// decisions live in <see cref="EffectEditingService"/>; this adapter only exposes the
/// provider factories and graph operations that require loaded plugins.
/// </summary>
public sealed class EditingEffectRuntime : IEffectEditingRuntime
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
            ProviderId = p.ProviderId, Code = p.Code, Message = p.Message,
        }).ToArray();
        return restored;
    }

    public EffectProviderJSONStructure SerializeProvider(IEffectProvider provider)
        => EffectBindingHelper.SerializeProvider(provider);

    public IReadOnlyList<EffectPanelDiagnostic> ValidateBindings(IReadOnlyDictionary<Guid, IEffectProvider> providers,
        EffectFieldTypeResolution types, bool dynamicEffects)
        => EffectBindingHelper.ValidateBindings(providers, types, dynamicEffects)
            .Select(d => new EffectPanelDiagnostic { ProviderId = d.ProviderId, Code = d.Code, Message = d.Message })
            .ToArray();

    public bool HasTypeErrors(EffectFieldTypeResolution types, bool dynamicEffects)
        => types.Diagnostics.Any(d => d.Code != "BindingCycle" || !dynamicEffects);

    public void AutoConnectProviderToOutput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider, EffectTarget target)
        => EffectBindingHelper.AutoConnectProviderToOutput(providers, provider, target);

    public bool RemoveProvider(IDictionary<Guid, IEffectProvider> providers, Guid providerId)
        => EffectBindingHelper.RemoveProvider(providers, providerId);

    public void SetFinalOutput(IDictionary<Guid, IEffectProvider> providers, Guid? providerId, EffectStage stage, string? outputId = null)
        => EffectBindingHelper.SetFinalOutput(providers, providerId, stage, outputId);

    public void RemoveReferencesTo(IEnumerable<IEffectProvider> providers, string sourceId)
        => EffectBindingHelper.RemoveReferencesTo(providers, sourceId);

    public IEffectProvider? CreateMixturePlaceholder() => new ClassicOverlayMixtureProvider();
}
