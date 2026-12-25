using projectFrameCut.DraftStuff;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;

namespace projectFrameCut.UI.Tests.UnitTests;

[TestClass]
[TestCategory("UnitTest")]
[DoNotParallelize]
public sealed class DraftComponentsUnitTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => MauiUnitTestEnvironment.EnsureInitialized();

    [TestMethod]
    public void ClipInfoBuilder_TabOrderAndLegacyMigration_Work()
    {
        var defaults = ClipInfoBuilder.GetTabOrderOptions();
        Assert.IsTrue(defaults.Length >= 10);
        CollectionAssert.Contains(defaults.Select(d => d.Tag).ToArray(), "general");
        CollectionAssert.Contains(defaults.Select(d => d.Tag).ToArray(), "sourceProperties");
        CollectionAssert.Contains(defaults.Select(d => d.Tag).ToArray(), "timing");
        CollectionAssert.Contains(defaults.Select(d => d.Tag).ToArray(), "sizeAndPosition");

        var original = SettingsManager.GetSetting(ClipInfoBuilder.TabOrderSettingKey);
        try
        {
            SettingsManager.Settings![ClipInfoBuilder.TabOrderSettingKey] = "timing, vector, mask, invalidTag, general";
            var order = ClipInfoBuilder.GetTabOrder();
            Assert.AreEqual("timing", order[0]);
            Assert.AreEqual("sourceProperties", order[1]);
            Assert.AreEqual("general", order[2]);
            CollectionAssert.AllItemsAreUnique(order);
            CollectionAssert.DoesNotContain(order, "vector");
            CollectionAssert.DoesNotContain(order, "mask");
            CollectionAssert.DoesNotContain(order, "invalidTag");
            Assert.AreEqual(defaults.Length, order.Length);
        }
        finally
        {
            SettingsManager.Settings![ClipInfoBuilder.TabOrderSettingKey] = original;
        }
    }

    [TestMethod]
    public void ClipInfoBuilder_CropGeometry_DirectAndInvalidValidation_Work()
    {
        var clip = ClipElementUI.CreateClip(0, 120, 0, labelText: "CropTest");
        clip.ClipType = ClipMode.PhotoClip;
        clip.TargetWidth = 1920;
        clip.TargetHeight = 1080;

        var initial = ClipInfoBuilder.GetCropGeometry(clip, 1920, 1080);
        Assert.IsFalse(initial.Enabled);
        Assert.AreEqual(0, initial.X);
        Assert.AreEqual(0, initial.Y);
        Assert.AreEqual(1920, initial.Width);
        Assert.AreEqual(1080, initial.Height);

        ClipInfoBuilder.SetCropGeometry(clip, new ClipInfoBuilder.CropGeometry(true, 100, 50, 800, 600, 0f));
        var updated = ClipInfoBuilder.GetCropGeometry(clip, 1920, 1080);
        Assert.IsTrue(updated.Enabled);
        Assert.AreEqual(100, updated.X);
        Assert.AreEqual(50, updated.Y);
        Assert.AreEqual(800, updated.Width);
        Assert.AreEqual(600, updated.Height);
        Assert.AreEqual(800, clip.TargetWidth);
        Assert.AreEqual(600, clip.TargetHeight);

        Assert.ThrowsExactly<ArgumentException>(() =>
            ClipInfoBuilder.SetCropGeometry(clip, new ClipInfoBuilder.CropGeometry(true, -1, 0, 100, 100, 0f)));
        Assert.ThrowsExactly<ArgumentException>(() =>
            ClipInfoBuilder.SetCropGeometry(clip, new ClipInfoBuilder.CropGeometry(true, 0, 0, 0, 100, 0f)));
        Assert.ThrowsExactly<ArgumentException>(() =>
            ClipInfoBuilder.SetCropGeometry(clip, new ClipInfoBuilder.CropGeometry(true, 0, 0, 100, 100, float.NaN)));
    }

    [TestMethod]
    public void ProjectAddClipView_GetTabOrder_DeduplicatesAndAppendsMissingTabs()
    {
        var defaults = ProjectAddClipView.GetTabOrderOptions().Select(t => t.Tag).ToArray();
        var original = SettingsManager.GetSetting(ProjectAddClipView.TabOrderSettingKey);
        try
        {
            SettingsManager.Settings![ProjectAddClipView.TabOrderSettingKey] = "Text, Scratch, Text, Unknown";
            var order = ProjectAddClipView.GetTabOrder();
            Assert.AreEqual("Text", order[0]);
            Assert.AreEqual("Scratch", order[1]);
            CollectionAssert.AllItemsAreUnique(order);
            Assert.AreEqual(defaults.Length, order.Length);
        }
        finally
        {
            SettingsManager.Settings![ProjectAddClipView.TabOrderSettingKey] = original;
        }
    }

    [TestMethod]
    public void ClipElementUI_AutomationIdsColorLockBadgeAndSpeedRatio_Work()
    {
        var id = Guid.NewGuid();
        var clip = ClipElementUI.CreateClip(20, 180, 1, id: id, labelText: "Hero Clip");
        Assert.AreEqual(id, clip.Id);
        Assert.AreEqual($"Draft_Clip_{id:N}", clip.Clip.AutomationId);
        var grid = (Grid)clip.Clip.Content!;
        var titleLabel = grid.Children.OfType<HorizontalStackLayout>().Single().Children.OfType<Label>().Single();
        Assert.AreEqual($"Draft_ClipLabel_{id:N}", titleLabel.AutomationId);
        Assert.AreEqual("Hero Clip", titleLabel.Text);

        clip.ClipType = ClipMode.VideoClip;
        clip.ClipColor = "#FF336699";
        clip.ApplyClipColor();
        var brush = clip.Clip.Background as SolidColorBrush;
        Assert.IsNotNull(brush);
        Assert.AreEqual(Color.FromArgb("#FF336699"), brush.Color);

        clip.ClipColor = null;
        clip.ApplyClipColor();
        Assert.IsNotNull(clip.ClipColor);
        Assert.StartsWith("#", clip.ClipColor);

        clip.ApplyClipLockIndicator(true, false, "RemotePeer");
        Assert.IsTrue(grid.Children.OfType<Border>().Any(b => b.ClassId == ClipElementUI.ClipLockBadgeClassId));
        clip.ApplyClipLockIndicator(false, false, null);
        Assert.IsFalse(grid.Children.OfType<Border>().Any(b => b.ClassId == ClipElementUI.ClipLockBadgeClassId));

        clip.lengthInFrame = 60;
        Assert.AreEqual(1f, clip.GetAverageSpeedRatio(), 0.001f);
        clip.lengthInFrame = 0;
        Assert.AreEqual(1f, clip.GetAverageSpeedRatio(), 0.001f);
    }

    [TestMethod]
    public void DraftSettingPage_StandaloneJsonMode_BuildsExpectedTabs()
    {
        var projectDir = Path.Combine(MauiUnitTestEnvironment.TempRoot, "standalone_proj_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(projectDir);
        var projectJson = """
            {
              "Name": "StandaloneUnit",
              "TargetWidth": 1280,
              "TargetHeight": 720,
              "TargetFrameRate": 30,
              "ClipInfos": []
            }
            """;
        File.WriteAllText(Path.Combine(projectDir, "project.pjfc"), projectJson);

        // Passing null client works for initial tab construction because standalone tabs only call RPC on demand.
        var page = new DraftSettingPage(projectDir, null!);
        Assert.AreEqual("DraftSettings_TabView", page.tabView.AutomationId);
        var tags = page.tabView.TabItems.Select(t => t.Tag).ToArray();
        CollectionAssert.Contains(tags, "advanced");
        CollectionAssert.Contains(tags, "clipMgnt");
        CollectionAssert.Contains(tags, "assetFiles");
        CollectionAssert.Contains(tags, "externalSources");
        CollectionAssert.Contains(tags, "multiOutput");
        CollectionAssert.Contains(tags, "history");
        CollectionAssert.Contains(tags, "statistics");
    }
}
