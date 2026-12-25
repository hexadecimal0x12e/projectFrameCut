using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class ProjectResourceKindRegistryTests
{
    [TestMethod]
    public void RegisterAndUnregister_TracksOwnerAndRaisesChanged()
    {
        var registry = new ProjectResourceKindRegistry();
        int changes = 0;
        registry.Changed += () => changes++;

        var descriptor = new ProjectResourceKindDescriptor(
            Kind: "testPlugin.lutPreset",
            DisplayName: "LUT 预设",
            Icon: "L",
            Description: "颜色查找表",
            CategoryDirectory: "My LUTs",
            CanonicalPayloadPath: "preset.cube",
            ImportExtensions: [".cube"]);

        registry.Register("test.plugin", [descriptor]);
        Assert.AreEqual(1, changes);
        Assert.IsTrue(registry.TryGet("testPlugin.lutPreset", out var found));
        Assert.IsNotNull(found);
        Assert.AreEqual("LUT 预设", found.DisplayName);
        Assert.AreEqual("My LUTs", found.ResolveCategoryDirectory());
        Assert.AreEqual("test.plugin", registry.GetOwnerPluginId("TESTPLUGIN.LUTPRESET"));
        Assert.IsFalse(found.SupportsOpen);

        registry.Unregister("test.plugin");
        Assert.AreEqual(2, changes);
        Assert.IsFalse(registry.TryGet("testPlugin.lutPreset", out _));
        Assert.IsNull(registry.GetOwnerPluginId("testPlugin.lutPreset"));
    }

    [TestMethod]
    public void Register_RejectsBuiltInCollision()
    {
        var registry = new ProjectResourceKindRegistry();
        Assert.ThrowsExactly<ArgumentException>(() =>
            registry.Register("test.plugin", [new(ProjectResourceKinds.Template, "Fake Template")]));
    }

    [TestMethod]
    public void Register_RejectsInvalidCategoryDirectory()
    {
        var registry = new ProjectResourceKindRegistry();
        Assert.ThrowsExactly<ArgumentException>(() =>
            registry.Register("test.plugin", [new("test.bad", "Bad", CategoryDirectory: "../escape")]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            registry.Register("test.plugin", [new("test.bad2", "Bad", CategoryDirectory: "a/b")]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            registry.Register("test.plugin", [new("test.bad3", "Bad", CategoryDirectory: "..")]));
    }

    [TestMethod]
    public void Register_RejectsCrossPluginDuplicateKind()
    {
        var registry = new ProjectResourceKindRegistry();
        registry.Register("plugin.a", [new("shared.customKind", "Kind A")]);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            registry.Register("plugin.b", [new("SHARED.CUSTOMKIND", "Kind B")]));
    }

    [TestMethod]
    public void CategoryFor_HonorsRegisteredCustomDirectoryAndFallsBack()
    {
        const string pluginId = "test.category.plugin";
        const string customKind = "test.category.customPreset";
        try
        {
            Assert.AreEqual("customPreset", ProjectResourceKinds.CategoryFor(customKind));
            ProjectResourceKindRegistry.Shared.Register(pluginId, [
                new(customKind, "Custom Preset", CategoryDirectory: "My CustomPresets")
            ]);
            Assert.AreEqual("My CustomPresets", ProjectResourceKinds.CategoryFor(customKind));
        }
        finally
        {
            ProjectResourceKindRegistry.Shared.Unregister(pluginId);
        }
        Assert.AreEqual("customPreset", ProjectResourceKinds.CategoryFor(customKind));
    }

    [TestMethod]
    public void Descriptor_SupportsOpenReflectsOpenHandler()
    {
        var withoutHandler = new ProjectResourceKindDescriptor("test.noopen", "No Open");
        Assert.IsFalse(withoutHandler.SupportsOpen);

        var withHandler = new ProjectResourceKindDescriptor(
            "test.withopen",
            "With Open",
            OpenHandler: ctx => new ProjectResourceOpenAction("tools/viewer.exe", ["--open", ctx.Record.Name]));
        Assert.IsTrue(withHandler.SupportsOpen);
    }

    [TestMethod]
    public void PackageIO_RoundTripsCustomResourceKind()
    {
        var payload = Encoding.UTF8.GetBytes("TITLE \"Demo LUT\"\n");
        var packageBytes = ProjectResourcePackageIO.BuildPackage(
            kind: "testPlugin.lutPreset",
            payloadSchema: 2,
            name: "Warm Look",
            description: "Sample LUT",
            files: new Dictionary<string, byte[]> { ["preset.cube"] = payload });

        var content = ProjectResourcePackageIO.ReadPackage(packageBytes);
        Assert.AreEqual("testPlugin.lutPreset", content.Manifest.Kind);
        Assert.AreEqual(2, content.Manifest.PayloadSchema);
        Assert.AreEqual("Warm Look", content.Manifest.Name);
        Assert.IsTrue(content.Files.TryGetValue("preset.cube", out var readBytes));
        CollectionAssert.AreEqual(payload, readBytes);
    }
}
