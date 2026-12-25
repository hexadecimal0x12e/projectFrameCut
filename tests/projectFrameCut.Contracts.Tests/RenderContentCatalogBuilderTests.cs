using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class RenderContentCatalogBuilderTests
{
    [ClassInitialize]
    public static void Init(TestContext context)
    {
        if (!PluginManager.LoadedPlugins.ContainsKey(InternalPluginBase.InternalPluginBaseID))
        {
            PluginManager.LoadFrom(new InternalPluginBase());
        }
    }
    [TestMethod]
    public void BuildPopulatesEffectsWithRequiredMetadata()
    {
        var catalog = RenderContentCatalogBuilder.Build();

        Assert.IsNotNull(catalog);
        Assert.IsNotEmpty(catalog.Effects);
        foreach (var effect in catalog.Effects)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(effect.TypeName));
            Assert.IsFalse(string.IsNullOrWhiteSpace(effect.PluginId));
            Assert.IsFalse(string.IsNullOrWhiteSpace(effect.DisplayNameKey));
            Assert.IsTrue(effect.DisplayNameKey.StartsWith("DisplayName_Effect_", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task RenderBackendServiceGetContentCatalogMatchesBuilder()
    {
        var expected = RenderContentCatalogBuilder.Build();
        await using var service = new RenderBackendService();

        var response = await service.DispatchAsync(new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            Operation = RenderOperation.GetContentCatalog,
            Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
        });

        Assert.IsNull(response.Error);
        var actual = RenderRpcSerializer.Deserialize<ContentCatalog>(response.Payload);
        CollectionAssert.AreEquivalent(
            expected.Effects.Select(e => e.TypeName).ToArray(),
            actual.Effects.Select(e => e.TypeName).ToArray());
    }
}
