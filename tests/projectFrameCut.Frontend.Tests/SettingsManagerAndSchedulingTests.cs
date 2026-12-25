using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;

namespace projectFrameCut.Frontend.Tests;

[TestClass]
[DoNotParallelize]
public sealed class SettingsManagerAndSchedulingTests
{
    private static string? _tempDir;

    internal static void EnsureSettingsInitialized()
    {
        if (SettingsManager.Settings is not null) return;
        Environment.SetEnvironmentVariable("PJFC_DISABLE_SETTING_SAVE", "1");
        _tempDir = Path.Combine(Path.GetTempPath(), "pjfc-fe-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        MauiProgram.SetCliRuntimePaths(_tempDir, _tempDir, _tempDir);
        SettingsManager.InitializeReadOnly(_tempDir);
    }

    [TestInitialize]
    public void Init() => EnsureSettingsInitialized();

    [TestMethod]
    public void GetSettingAndGetSettingAsHandleDefaultsParsingAndFallbacks()
    {
        var key = "unit_test_" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.AreEqual("fallback", SettingsManager.GetSetting(key, "fallback"));
            Assert.AreEqual("fallback", SettingsManager.GetSetting(key, "ignored"));

            SettingsManager.WriteSetting(key, "42");
            Assert.AreEqual(42, SettingsManager.GetSettingAs(key, 10));

            SettingsManager.WriteSetting(key, "not-a-number");
            Assert.AreEqual(99, SettingsManager.GetSettingAs(key, 10, onFail: 99));
            Assert.AreEqual(0, SettingsManager.GetSettingAs<int>(key, 10));

            var missingKey = "unit_test_missing_" + Guid.NewGuid().ToString("N");
            try
            {
                Assert.AreEqual(7, SettingsManager.GetSettingAs(missingKey, 7));
                Assert.AreEqual("7", SettingsManager.GetSetting(missingKey));
            }
            finally
            {
                SettingsManager.Settings.TryRemove(missingKey, out _);
            }
        }
        finally
        {
            SettingsManager.Settings.TryRemove(key, out _);
        }
    }

    [TestMethod]
    public void WriteSettingRejectsProtectedUserIdKey()
    {
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => SettingsManager.WriteSetting("UserID", "tampered"));
    }

    [TestMethod]
    public void RenderSchedulingSettingsClampsValuesAndParsesCoreAffinityCsv()
    {
        string[] keys =
        [
            "render_defaultMaxParallelWorkers",
            "render_renderAheadFrames",
            "render_gpuBufferPoolMiB",
            "render_maxBufferedMiB",
            "render_coreAffinityOverride",
        ];
        var backup = keys.ToDictionary(k => k, k => SettingsManager.Settings.TryGetValue(k, out var v) ? v : null);
        try
        {
            SettingsManager.WriteSetting("render_defaultMaxParallelWorkers", "0");
            Assert.AreEqual(1, RenderSchedulingSettings.MaxParallelWorkers);

            SettingsManager.WriteSetting("render_defaultMaxParallelWorkers", "12");
            Assert.AreEqual(12, RenderSchedulingSettings.MaxParallelWorkers);

            SettingsManager.WriteSetting("render_renderAheadFrames", "-3");
            Assert.AreEqual(0, RenderSchedulingSettings.RenderAheadFrames);

            SettingsManager.WriteSetting("render_gpuBufferPoolMiB", "0");
            Assert.AreEqual(1024L * 1024L, RenderSchedulingSettings.GpuBufferPoolMaxBytes);

            SettingsManager.WriteSetting("render_gpuBufferPoolMiB", "64");
            Assert.AreEqual(64L * 1024L * 1024L, RenderSchedulingSettings.GpuBufferPoolMaxBytes);

            SettingsManager.WriteSetting("render_maxBufferedMiB", "-10");
            Assert.AreEqual(0L, RenderSchedulingSettings.MaxBufferedBytes);

            SettingsManager.WriteSetting("render_maxBufferedMiB", "256");
            Assert.AreEqual(256L * 1024L * 1024L, RenderSchedulingSettings.MaxBufferedBytes);

            SettingsManager.WriteSetting("render_coreAffinityOverride", " 0, 2, -1, abc, 2, 4 ");
            CollectionAssert.AreEqual(new[] { 0, 2, 4 }, RenderSchedulingSettings.WorkerCPUCoreIndexs);
        }
        finally
        {
            foreach (var (k, v) in backup)
            {
                if (v is null) SettingsManager.Settings.TryRemove(k, out _);
                else SettingsManager.Settings[k] = v;
            }
        }
    }
}
