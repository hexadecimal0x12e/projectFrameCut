using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class ProjectSettingsEditingTests
{
    [TestMethod]
    public void DescribeReturnsExpectedDefaults()
    {
        var project = new ProjectJSONStructure
        {
            TargetFrameRate = 30,
            RelativeWidth = 1920,
            RelativeHeight = 1080,
        };

        var json = JsonSerializer.SerializeToElement(ProjectSettingsEditing.Describe(project));
        Assert.AreEqual(30u, json.GetProperty("FrameRate").GetUInt32());
        Assert.AreEqual(1920, json.GetProperty("WidthPixels").GetInt32());
        Assert.AreEqual(1080, json.GetProperty("HeightPixels").GetInt32());
        Assert.IsFalse(json.GetProperty("EnableHDR").GetBoolean());
        Assert.AreEqual(1000u, json.GetProperty("HdrMaximumBrightness").GetUInt32());
        Assert.AreEqual(203u, json.GetProperty("SdrClipBrightness").GetUInt32());
    }

    [TestMethod]
    public void ApplyUpdatesSettingsInvokesValidatorAndCopiesCover()
    {
        using var dir = new TempDir();
        var coverSource = Path.Combine(dir.Path, "source-cover.png");
        File.WriteAllBytes(coverSource, [1, 2, 3, 4]);

        var project = new ProjectJSONStructure
        {
            TargetFrameRate = 30,
            RelativeWidth = 1920,
            RelativeHeight = 1080,
            UserDefinedProperties = new() { ["RemoveMe"] = "old", ["Keep"] = "yes" },
        };

        uint? validatedFps = null;
        using var patch = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            FrameRate = 60,
            WidthPixels = 3840,
            HeightPixels = 2160,
            EnableHDR = true,
            HdrMaximumBrightness = 1500,
            SdrClipBrightness = 250,
            CoverFilePath = coverSource,
            WriteCoverAsFirstFrame = true,
            UserDefinedProperties = new Dictionary<string, string?> { ["RemoveMe"] = null, ["Added"] = "val" },
        }));

        ProjectSettingsEditing.Apply(project, dir.Path, patch.RootElement, fps => validatedFps = fps);

        Assert.AreEqual(60u, validatedFps);
        Assert.AreEqual(60u, project.TargetFrameRate);
        Assert.AreEqual(3840, project.RelativeWidth);
        Assert.AreEqual(2160, project.RelativeHeight);
        Assert.AreEqual("True", project.Properties["EnableHDR"]);
        Assert.AreEqual("1500", project.Properties["HdrMaximumBrightness"]);
        Assert.AreEqual("250", project.Properties["SdrClipBrightness"]);
        Assert.AreEqual("True", project.Properties["WriteCoverAsFirstFrame"]);
        Assert.IsTrue(File.Exists(project.ThumbPath));
        Assert.IsFalse(project.UserDefinedProperties.ContainsKey("RemoveMe"));
        Assert.AreEqual("yes", project.UserDefinedProperties["Keep"]);
        Assert.AreEqual("val", project.UserDefinedProperties["Added"]);
    }

    [TestMethod]
    public void ApplyRejectsInvalidValuesAndConflictingCoverOptions()
    {
        using var dir = new TempDir();
        var project = new ProjectJSONStructure { TargetFrameRate = 30, RelativeWidth = 1920, RelativeHeight = 1080 };

        using var badFps = JsonDocument.Parse("""{"FrameRate": 0}""");
        Assert.ThrowsExactly<ArgumentException>(() => ProjectSettingsEditing.Apply(project, dir.Path, badFps.RootElement));

        using var badRes = JsonDocument.Parse("""{"WidthPixels": 0}""");
        Assert.ThrowsExactly<ArgumentException>(() => ProjectSettingsEditing.Apply(project, dir.Path, badRes.RootElement));

        using var bothCover = JsonDocument.Parse("""{"ClearCover": true, "CoverFilePath": "a.png"}""");
        Assert.ThrowsExactly<ArgumentException>(() => ProjectSettingsEditing.Apply(project, dir.Path, bothCover.RootElement));

        using var missingCover = JsonDocument.Parse("""{"CoverFilePath": "Z:/does-not-exist-cover.png"}""");
        Assert.ThrowsExactly<FileNotFoundException>(() => ProjectSettingsEditing.Apply(project, dir.Path, missingCover.RootElement));

        using var firstFrameNoCover = JsonDocument.Parse("""{"WriteCoverAsFirstFrame": true}""");
        Assert.ThrowsExactly<ArgumentException>(() => ProjectSettingsEditing.Apply(project, dir.Path, firstFrameNoCover.RootElement));

        using var badHdr = JsonDocument.Parse("""{"HdrMaximumBrightness": 0}""");
        Assert.ThrowsExactly<ArgumentException>(() => ProjectSettingsEditing.Apply(project, dir.Path, badHdr.RootElement));
    }

    [TestMethod]
    public void ApplyClearCoverClearsThumbPathAndFirstFrameFlag()
    {
        using var dir = new TempDir();
        var project = new ProjectJSONStructure
        {
            TargetFrameRate = 30,
            RelativeWidth = 1920,
            RelativeHeight = 1080,
            ThumbPath = Path.Combine(dir.Path, "cover.png"),
            Properties = new() { ["WriteCoverAsFirstFrame"] = "True" },
        };

        using var clear = JsonDocument.Parse("""{"ClearCover": true}""");
        ProjectSettingsEditing.Apply(project, dir.Path, clear.RootElement);

        Assert.IsTrue(string.IsNullOrEmpty(project.ThumbPath));
        Assert.AreEqual(bool.FalseString, project.Properties["WriteCoverAsFirstFrame"]);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-settings-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
