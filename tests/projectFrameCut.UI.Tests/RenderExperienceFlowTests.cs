namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class RenderExperienceFlowTests
{
    [TestMethod]
    public void RenderPage_OptionsMultiOutputTabsAndAdvancedScheduling_AreAccessible()
    {
        using var session = AppSession.Launch();
        DraftUiTestHelpers.CreateAndOpenProject(session, "UIAuto_RenderUI");

        // Add a multi-output marker so RenderPage displays OutputTabs
        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:0/0/6:", "0/0/6");
        session.ClickByAutomationId("DraftSettings_TabView_Tab_multiOutput_Label", TimeSpan.FromSeconds(10));
        session.ClickByAutomationId("DraftSettings_MultiOutput_AddButton", TimeSpan.FromSeconds(10));
        // Close DraftSettings popup if still open by pressing Escape
        FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
        FlaUI.Core.Input.Keyboard.Release(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE);
        Thread.Sleep(300);

        // Open RenderPage via Command Panel (Project -> GoRender)
        DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:0/0/0:", "0/0/0");

        Assert.IsNotNull(session.FindByAutomationId("Render_StartButton", TimeSpan.FromSeconds(15)));
        Assert.IsNotNull(session.FindByAutomationId("Render_ResolutionPicker", TimeSpan.FromSeconds(5)));
        Assert.IsNotNull(session.FindByAutomationId("Render_FrameratePicker", TimeSpan.FromSeconds(5)));
        Assert.IsNotNull(session.FindByAutomationId("Render_BitRatePicker", TimeSpan.FromSeconds(5)));

        // Expand advanced options and toggle scheduling override & chunk render
        session.ClickElementCenter(session.FindByAutomationId("Render_AdvancedExpanderHeader", TimeSpan.FromSeconds(5)));
        Assert.IsNotNull(session.FindByAutomationId("Render_OverrideSchedulingCheckBox", TimeSpan.FromSeconds(5)));
        session.ToggleByAutomationId("Render_OverrideSchedulingCheckBox", desiredState: true);
        Assert.IsNotNull(session.FindByAutomationId("Render_MaxParallelThreadsSlider", TimeSpan.FromSeconds(5)));
        Assert.IsNotNull(session.FindByAutomationId("Render_EnableChunkRenderCheckBox", TimeSpan.FromSeconds(5)));
        session.ToggleByAutomationId("Render_EnableChunkRenderCheckBox", desiredState: true);

        Assert.IsFalse(session.HasExited);
    }

    [TestMethod]
    public void GuiAutoRender_ExportsValidMp4File()
    {
        var (launchTarget, ffmpegRoot, _) = AppSession.ResolveLaunchTarget();
        if (string.IsNullOrWhiteSpace(ffmpegRoot) || !Directory.Exists(ffmpegRoot))
        {
            Assert.Inconclusive("FFmpeg root is not configured on this machine; skipping live MP4 render E2E test.");
        }

        string projectDir;
        string basicDir;
        string userDir;
        string outputMp4;

        // First create a real project with one solid color clip via GUI session
        using (var session = AppSession.Launch(ffmpegRoot: ffmpegRoot))
        {
            const string projectName = "UIAuto_AutoRender";
            DraftUiTestHelpers.CreateAndOpenProject(session, projectName);

            Assert.IsNotNull(DraftUiTestHelpers.AddEmptyVideoClipOnTrack0(session));

            var sourceProjectDir = Path.Combine(session.UserDataDirectory, "My Drafts", $"{projectName}.pjfc");
            var timelineJsonPath = Path.Combine(sourceProjectDir, "timeline.json");

            DraftUiTestHelpers.InvokeCommandByKeyPrefix(session, "menu:0/0/2:", "0/0/2"); // Save
            var timelineSaved = FlaUI.Core.Tools.Retry.WhileFalse(
                () => TimelineHasClips(timelineJsonPath),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(250)).Success;
            if (!timelineSaved)
            {
                var content = File.Exists(timelineJsonPath) ? File.ReadAllText(timelineJsonPath) : "<missing>";
                var files = Directory.Exists(sourceProjectDir) ? string.Join(", ", Directory.GetFiles(sourceProjectDir).Select(Path.GetFileName)) : "<no dir>";
                Assert.Fail($"Saved timeline.json does not contain any clips after Save. files=[{files}] timeline={content}");
            }

            var tempCopyRoot = Path.Combine(Path.GetTempPath(), "pjfc-render-e2e-" + Guid.NewGuid().ToString("N"));
            projectDir = Path.Combine(tempCopyRoot, "project");
            basicDir = Path.Combine(tempCopyRoot, "basic");
            userDir = Path.Combine(tempCopyRoot, "user");
            outputMp4 = Path.Combine(tempCopyRoot, "rendered.mp4");
            CopyDirectory(sourceProjectDir, projectDir);
            Directory.CreateDirectory(basicDir);
            Directory.CreateDirectory(userDir);
            var settings = new Dictionary<string, string>
            {
                ["General_AllowOnlyOneInstance"] = "false",
                ["ui_ShowWelcomePage"] = "false",
                ["AIGeneratedTranslatePromptReaded"] = "true",
                ["PluginProvidedFFmpeg_Enable"] = "true",
                ["PluginProvidedFFmpeg_PluginID"] = "external",
                ["PluginProvidedFFmpeg_LibPath"] = ffmpegRoot,
            };
            File.WriteAllText(
                Path.Combine(basicDir, "settings.json"),
                System.Text.Json.JsonSerializer.Serialize(settings));
        }

        try
        {
            var args = string.Join(" ",
                "--noSplash",
                "--noCrashHandler",
                "--noWelcome",
                "--disablePlugins",
                "--overrideCulture=zh-CN",
                $"--basicUserData=\"{basicDir}\"",
                $"--userData=\"{userDir}\"",
                $"--ffmpegRoot=\"{ffmpegRoot}\"",
                "--render",
                $"\"{projectDir}\"",
                "--width=320",
                "--height=180",
                "--fps=15",
                "--encoder=libx264",
                "--bitDepth=8",
                $"--output=\"{outputMp4}\"",
                "--overwrite=true");

            var outputLines = new Queue<string>();
            var gate = new object();
            void Record(string stream, string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (gate)
                {
                    if (outputLines.Count >= 60) outputLines.Dequeue();
                    outputLines.Enqueue($"[{stream}] {line}");
                }
            }

            string FormatOutput()
            {
                lock (gate)
                {
                    return outputLines.Count == 0 ? "<empty>" : string.Join(Environment.NewLine, outputLines);
                }
            }

            using var proc = AppSession.StartGuiProcess(launchTarget, args);
            proc.OutputDataReceived += (_, e) => Record("stdout", e.Data);
            proc.ErrorDataReceived += (_, e) => Record("stderr", e.Data);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(120);
                var failedReported = false;
                while (!proc.WaitForExit(500))
                {
                    lock (gate)
                    {
                        if (outputLines.Any(l => l.Contains("[RenderStatus] state=Failed", StringComparison.Ordinal)))
                        {
                            failedReported = true;
                            break;
                        }
                    }

                    if (DateTime.UtcNow >= deadline)
                    {
                        Assert.Fail($"Auto-render GUI process timed out after 120s.{Environment.NewLine}{FormatOutput()}");
                    }
                }

                if (failedReported)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    Assert.Fail($"Auto-render reported failure.{Environment.NewLine}{FormatOutput()}");
                }

                // RenderPage.ExecutePostRenderPowerActionAsync currently calls Environment.Exit(32767) before the Windows Exit(0) branch.
                Assert.IsTrue(
                    proc.ExitCode is 0 or 32767,
                    $"Auto-render failed with code {proc.ExitCode}.{Environment.NewLine}{FormatOutput()}");
                Assert.IsTrue(File.Exists(outputMp4), $"Expected rendered output file '{outputMp4}'.{Environment.NewLine}{FormatOutput()}");
                Assert.IsGreaterThan(1024, new FileInfo(outputMp4).Length, "Rendered MP4 file should be non-empty.");
            }
            finally
            {
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        finally
        {
            try
            {
                var root = Path.GetDirectoryName(outputMp4)!;
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static bool TimelineHasClips(string timelineJsonPath)
    {
        if (!File.Exists(timelineJsonPath)) return false;
        try
        {
            using var stream = new FileStream(timelineJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            return doc.RootElement.TryGetProperty("Clips", out var clips)
                && clips.ValueKind == System.Text.Json.JsonValueKind.Array
                && clips.GetArrayLength() > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            if (string.Equals(fileName, "project.lock", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(file, Path.Combine(destinationDir, fileName), overwrite: true);
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }
}
