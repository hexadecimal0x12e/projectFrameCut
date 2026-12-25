using System.Text;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Services;
using projectFrameCut.Shared;

namespace projectFrameCut.Frontend.Tests;

[TestClass]
public sealed class EffectGroupStoreTests
{
    [ClassInitialize]
    public static void Init(TestContext context)
    {
        EffectImplementationRegistry.Shared.Register(
            InternalPluginBase.InternalPluginBaseID,
            new InternalPluginBase().EffectImplementationProvider);
        if (!PluginManager.LoadedPlugins.ContainsKey(InternalPluginBase.InternalPluginBaseID))
        {
            PluginManager.LoadFrom(new InternalPluginBase());
        }
    }

    [TestMethod]
    public void HashMatchesContentHashAndIsSensitiveToWhitespace()
    {
        var a = Encoding.UTF8.GetBytes("flowchart LR\n");
        var b = Encoding.UTF8.GetBytes("flowchart LR \n");

        Assert.AreEqual(EffectGroupHelper.ContentHash(a), EffectGroupStore.Hash(a));
        Assert.AreNotEqual(EffectGroupStore.Hash(a), EffectGroupStore.Hash(b));
    }

    [TestMethod]
    public void ParseRejectsForbiddenClipArgumentNodeAndValidationExceptionFormatsDiagnostics()
    {
        var validEffect = EffectHelper.EffectsProviderEnum.Values
            .Select(factory => factory())
            .First(p => p is not (ClipArgumentProvider or RenderOutputProvider or IClipValueEndpointProvider)
                && p.TypeOfEffect == EffectType.NormalEffect
                && p.Target == EffectTarget.Video);
        try
        {
            validEffect.SetMainInputSource(IEffectProvider.InputAnchorGUID.ToString());
            var group = new EffectGroup { Name = "Forbidden", ProviderIds = [validEffect.Id] };
            Dictionary<Guid, IEffectProvider> providers = new() { [validEffect.Id] = validEffect };
            EffectGroupHelper.EnsureBoundaryPorts([group], providers);
            var template = EffectGroupHelper.Export(group, [group], providers);
            var mermaid = EffectGroupMermaid.Serialize(template)
                .Replace(validEffect.TypeName, "ClipArgumentProvider", StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(mermaid);

            Assert.ThrowsExactly<EffectGroupMermaid.ParseException>(() => EffectGroupStore.Parse(bytes));

            var argProvider = new ClipArgumentProvider();
            var diagnostic = new EffectBindingHelper.BindingDiagnostic(argProvider.Id, "ForbiddenGroupNode", $"Node {argProvider.Id} is forbidden.")
            {
                FieldId = "Input",
            };
            var badTemplate = new EffectGroupTemplate
            {
                RootGroupId = group.Id,
                Groups = [group],
                Providers = [EffectBindingHelper.SerializeProvider(argProvider)],
            };
            var ex = new EffectGroupValidationException(badTemplate, [diagnostic]);
            Assert.Contains("Input", ex.NodeName(diagnostic));
            Assert.IsFalse(ex.Describe(diagnostic).Contains(argProvider.Id.ToString(), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (validEffect is IDisposable d) d.Dispose();
        }
    }

    [TestMethod]
    public void RestoreSucceedsForValidBuiltInEffectGroupTemplate()
    {
        var effectFactory = EffectHelper.EffectsProviderEnum.FirstOrDefault(kv =>
        {
            try
            {
                var p = kv.Value();
                bool ok = p is not (ClipArgumentProvider or RenderOutputProvider or IClipValueEndpointProvider)
                    && p.TypeOfEffect == EffectType.NormalEffect
                    && p.Target == EffectTarget.Video;
                if (p is IDisposable d) d.Dispose();
                return ok;
            }
            catch { return false; }
        });

        Assert.IsNotNull(effectFactory.Value, "Expected at least one valid built-in picture effect provider.");
        var effect = effectFactory.Value();
        try
        {
            effect.SetMainInputSource(IEffectProvider.InputAnchorGUID.ToString());
            var group = new EffectGroup { Name = "Valid", ProviderIds = [effect.Id] };
            Dictionary<Guid, IEffectProvider> providers = new() { [effect.Id] = effect };
            EffectGroupHelper.EnsureBoundaryPorts([group], providers);
            var template = EffectGroupHelper.Export(group, [group], providers);
            var content = Encoding.UTF8.GetBytes(EffectGroupMermaid.Serialize(template));

            var parsed = EffectGroupStore.Parse(content);
            var restored = EffectGroupStore.Restore(parsed);
            Assert.HasCount(1, restored);
        }
        finally
        {
            if (effect is IDisposable d) d.Dispose();
        }
    }
}
