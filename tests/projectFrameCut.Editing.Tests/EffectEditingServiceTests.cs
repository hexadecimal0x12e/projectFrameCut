using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class EffectEditingServiceTests
{
    [TestMethod]
    public void ValidateGraphReportsUnavailableRuntime()
    {
        var service = new EffectEditingService(new UnavailableEffectEditingRuntime("no plugin host"));
        Assert.ThrowsExactly<InvalidOperationException>(() => service.ValidateGraph(new EffectGraphRequest
        {
            ProvidersJson = "[]",
        }));
    }

    [TestMethod]
    public void ValidateGraphParsesMermaidAndReturnsDiagnostics()
    {
        var runtime = new FakeEffectGraphRuntime
        {
            InspectDiagnostics = [new EffectPanelDiagnostic { Code = "Warn", Message = "Sample diagnostic" }],
        };
        var service = new EffectEditingService(runtime);

        var response = service.ValidateGraph(new EffectGraphRequest
        {
            MermaidText = "graph LR; A-->B;",
        });

        Assert.AreEqual("graph LR; A-->B;", runtime.LastMermaid);
        Assert.Contains("Sample diagnostic", response.DiagnosticsJson);
    }

    [TestMethod]
    public void SetGraphRespectsAllowUnresolvedAndClearsEmptyGroups()
    {
        var runtime = new FakeEffectGraphRuntime
        {
            InspectDiagnostics = [new EffectPanelDiagnostic { Code = "Broken", Message = "Unresolved node" }],
        };
        var service = new EffectEditingService(runtime);
        var clip = new ClipDraftDTO
        {
            Id = Guid.NewGuid(),
            MetaData = new() { ["__EffectGroups_v1__"] = "[{}]" },
        };

        using var strictArgs = JsonDocument.Parse("""{"Providers": [], "DynamicEffects": false, "AllowUnresolved": false}""");
        Assert.ThrowsExactly<ArgumentException>(() => service.SetGraph(clip, strictArgs.RootElement));

        using var lenientArgs = JsonDocument.Parse("""{"Providers": [], "DynamicEffects": false, "AllowUnresolved": true, "Groups": []}""");
        var diagnostics = service.SetGraph(clip, lenientArgs.RootElement);

        Assert.HasCount(1, diagnostics);
        Assert.AreEqual("Broken", diagnostics[0].Code);
        Assert.IsFalse(clip.MetaData.ContainsKey("__EffectGroups_v1__"));
        Assert.HasCount(0, clip.EffectProviders!);
    }

    private sealed class FakeEffectGraphRuntime : IEffectEditingRuntime, IEffectGraphEditingRuntime
    {
        public string? LastMermaid { get; private set; }
        public IReadOnlyList<EffectPanelDiagnostic> InspectDiagnostics { get; init; } = [];
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public IReadOnlyDictionary<string, Func<IEffectProvider>> Factories => new Dictionary<string, Func<IEffectProvider>>();

        public EffectGroupTemplate ParseMermaid(string text)
        {
            LastMermaid = text;
            return new EffectGroupTemplate();
        }

        public Dictionary<Guid, IEffectProvider> InspectTemplate(EffectGroupTemplate template, out IReadOnlyList<EffectPanelDiagnostic> diagnostics)
        {
            diagnostics = InspectDiagnostics;
            return [];
        }

        public void ValidateGroups(List<EffectGroup> groups, IReadOnlyDictionary<Guid, IEffectProvider> providers) { }

        public Dictionary<Guid, IEffectProvider> RestoreProviders(EffectProviderJSONStructure[]? providers, out IReadOnlyList<EffectPanelDiagnostic> diagnostics)
        {
            diagnostics = InspectDiagnostics;
            return [];
        }

        public EffectProviderJSONStructure SerializeProvider(IEffectProvider provider) => throw new NotSupportedException();
        public IReadOnlyList<EffectPanelDiagnostic> ValidateBindings(IReadOnlyDictionary<Guid, IEffectProvider> providers, EffectFieldTypeResolution types, bool dynamicEffects) => [];
        public bool HasTypeErrors(EffectFieldTypeResolution types, bool dynamicEffects) => false;
        public void NormalizeDraftProviders(DraftStructureJSON draft) { }
        public void NormalizeClipProviders(ClipDraftDTO clip) { }
        public void AutoConnectProviderToOutput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider, EffectTarget target) { }
        public void AutoConnectProviderToInput(IDictionary<Guid, IEffectProvider> providers, IEffectProvider provider) { }
        public void MaterializeFields(IEnumerable<IEffectProvider> providers) { }
        public bool RemoveProvider(IDictionary<Guid, IEffectProvider> providers, Guid providerId) => false;
        public void SetFinalOutput(IDictionary<Guid, IEffectProvider> providers, Guid? providerId, EffectStage stage, string? outputId = null) { }
        public void RemoveReferencesTo(IEnumerable<IEffectProvider> providers, string sourceId) { }
        public IEffectProvider? CreateMixturePlaceholder() => null;
        public IEffectProvider? CreateAudioMixturePlaceholder() => null;
    }
}
