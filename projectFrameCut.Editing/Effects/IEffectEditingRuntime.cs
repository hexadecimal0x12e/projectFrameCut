using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Plugin/runtime services required by <see cref="EffectEditingService"/>. The host (the app or
/// render worker that owns the plugin manager) supplies the implementation so the editing backend
/// stays independent from the render engine while still owning all effect parameter handling.
/// </summary>
public interface IEffectEditingRuntime
{
    bool IsAvailable { get; }

    string? UnavailableReason { get; }

    IReadOnlyDictionary<string, Func<IEffectProvider>> Factories { get; }

    Dictionary<Guid, IEffectProvider> RestoreProviders(EffectProviderJSONStructure[]? providers,
        out IReadOnlyList<EffectPanelDiagnostic> diagnostics);

    EffectProviderJSONStructure SerializeProvider(IEffectProvider provider);

    IReadOnlyList<EffectPanelDiagnostic> ValidateBindings(IReadOnlyDictionary<Guid, IEffectProvider> providers,
        EffectFieldTypeResolution types, bool dynamicEffects);

    bool HasTypeErrors(EffectFieldTypeResolution types, bool dynamicEffects);

    void NormalizeDraftProviders(DraftStructureJSON draft);

    void NormalizeClipProviders(ClipDraftDTO clip);

    void AutoConnectProviderToOutput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider, EffectTarget target);

    void AutoConnectProviderToInput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider);

    void MaterializeFields(IEnumerable<IEffectProvider> providers);

    bool RemoveProvider(IDictionary<Guid, IEffectProvider> providers, Guid providerId);

    void SetFinalOutput(IDictionary<Guid, IEffectProvider> providers, Guid? providerId, EffectStage stage, string? outputId = null);

    void RemoveReferencesTo(IEnumerable<IEffectProvider> providers, string sourceId);

    IEffectProvider? CreateMixturePlaceholder();
    IEffectProvider? CreateAudioMixturePlaceholder();
}

/// <summary>Runtime used when no plugin host is attached; the panel degrades to read-only.</summary>
public sealed class UnavailableEffectEditingRuntime(string reason) : IEffectEditingRuntime
{
    public bool IsAvailable => false;
    public string? UnavailableReason => reason;
    public IReadOnlyDictionary<string, Func<IEffectProvider>> Factories => new Dictionary<string, Func<IEffectProvider>>();
    public Dictionary<Guid, IEffectProvider> RestoreProviders(EffectProviderJSONStructure[]? providers,
        out IReadOnlyList<EffectPanelDiagnostic> diagnostics)
    {
        diagnostics = [];
        return [];
    }
    public EffectProviderJSONStructure SerializeProvider(IEffectProvider provider) => throw new NotSupportedException(reason);
    public IReadOnlyList<EffectPanelDiagnostic> ValidateBindings(IReadOnlyDictionary<Guid, IEffectProvider> providers,
        EffectFieldTypeResolution types, bool dynamicEffects) => [];
    public bool HasTypeErrors(EffectFieldTypeResolution types, bool dynamicEffects) => false;
    public void NormalizeDraftProviders(DraftStructureJSON draft) { }
    public void NormalizeClipProviders(ClipDraftDTO clip) { }
    public void AutoConnectProviderToOutput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider, EffectTarget target) => throw new NotSupportedException(reason);
    public void AutoConnectProviderToInput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider) => throw new NotSupportedException(reason);
    public void MaterializeFields(IEnumerable<IEffectProvider> providers) { }
    public bool RemoveProvider(IDictionary<Guid, IEffectProvider> providers, Guid providerId) => false;
    public void SetFinalOutput(IDictionary<Guid, IEffectProvider> providers, Guid? providerId, EffectStage stage, string? outputId = null) => throw new NotSupportedException(reason);
    public void RemoveReferencesTo(IEnumerable<IEffectProvider> providers, string sourceId) { }
    public IEffectProvider? CreateMixturePlaceholder() => null;
    public IEffectProvider? CreateAudioMixturePlaceholder() => null;
}
