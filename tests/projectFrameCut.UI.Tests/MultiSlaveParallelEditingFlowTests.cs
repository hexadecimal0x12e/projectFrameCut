using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Shared;

namespace projectFrameCut.UI.Tests;

[TestClass]
[TestCategory("UIAutomation")]
[DoNotParallelize]
public sealed class MultiSlaveParallelEditingFlowTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SwRestore = 9;

    public TestContext TestContext { get; set; } = null!;

    private sealed record RpcConnectionInfo(string EditingPipeName, string RenderingPipeName, string Token);

    private sealed record SeedClipSpec(
        Guid Id,
        string InitialName,
        uint TrackId,
        uint InitialStartFrame,
        uint InitialDuration,
        string ExpectedName,
        uint ExpectedStartFrame,
        uint ExpectedDuration);

    private sealed class SlaveWorkerResult
    {
        public string WorkerName { get; init; } = "";
        public List<string> Diagnostics { get; } = [];
        public Exception? Error { get; set; }
        public bool SawModifiedOnServerPrompt { get; set; }
    }

    [TestMethod]
    public async Task ParallelSlaves_GuiAndNonGui_EditDistinctClipsWithoutConflict_AndVerifyViaGuiRpc()
    {
        const string projectName = "UIAuto_MultiSlaveParallel";

        using var owner = AppSession.Launch(
            preLaunchSetup: (basicDir, _) =>
            {
                File.WriteAllText(
                    Path.Combine(basicDir, "ExternalRpcPipePermissions.json"),
                    """{"Security_ExternalRpcPipe_AllowExternalRPC":true,"SingleConnection":false}""");
            });

        DraftUiTestHelpers.CreateAndOpenProject(owner, projectName);
        owner.SnapToGridSlot(slotIndex: 0, columns: 2, rows: 1);

        var projectDir = Path.Combine(owner.UserDataDirectory, "My Drafts", $"{projectName}.pjfc");
        Assert.IsTrue(Directory.Exists(projectDir), $"Expected created project directory '{projectDir}'.");

        var requestDir = Path.Combine(owner.BasicDataDirectory, "RpcRequest");
        Directory.CreateDirectory(requestDir);

        // 4 distinct clips on 4 distinct tracks so every Slave GUI can see and click its clip directly
        // with zero horizontal scrolling and zero overlap.
        var specs = new[]
        {
            new SeedClipSpec(Guid.NewGuid(), "SeedClip_Gui1", 0, 0, 90, "GuiSlave1_Edited", 0, 120),
            new SeedClipSpec(Guid.NewGuid(), "SeedClip_Gui2", 1, 0, 90, "GuiSlave2_Edited", 0, 150),
            new SeedClipSpec(Guid.NewGuid(), "SeedClip_NonGui1", 2, 0, 90, "NonGuiSlave1_Edited", 30, 180),
            new SeedClipSpec(Guid.NewGuid(), "SeedClip_NonGui2", 3, 0, 90, "NonGuiSlave2_Edited", 60, 210),
        };

        // 1. Request an RPC connection from the Owner GUI and seed 4 distinct clips via RPC.
        await using (var setupClient = await RequestAuthorizedEditingClientAsync(
            owner, requestDir, "UITestSeedClient", "Seed clips for parallel slave E2E test"))
        {
            var initialState = await setupClient.GetProjectStateAsync();
            var project = JsonSerializer.Deserialize<ProjectJSONStructure>(initialState.ProjectJson, JsonOptions)!;
            var draft = JsonSerializer.Deserialize<DraftStructureJSON>(initialState.TimelineJson, JsonOptions)!;
            var fps = Math.Max(1u, project.TargetFrameRate);

            var seededClips = specs.Select((spec, index) => CreateSolidColorClip(spec, fps, index)).ToArray();
            draft.Clips = [.. draft.Clips, .. seededClips];
            draft.Duration = Math.Max(draft.Duration, 300u);

            var savedRev = await setupClient.SaveProjectAsync(new SaveEditingProjectRequest
            {
                State = new ApplyDraftStateRequest
                {
                    ProjectJson = initialState.ProjectJson,
                    TimelineJson = JsonSerializer.Serialize(draft, JsonOptions),
                    AssetsJson = initialState.AssetsJson,
                    NoSave = false,
                    Change = new EditingChange { ChangeReason = "Seed 4 clips for multi-slave E2E test" },
                },
                PendingOnly = false,
            });
            TestContext.WriteLine($"Seeded 4 clips at revision={savedRev.Revision}, snapshot={savedRev.SnapshotId}, fps={fps}.");
        }

        // Wait for Owner GUI to sync the 4 seeded clips so the UI and daemon are aligned.
        WaitForClipsVisible(owner, specs.Select(s => s.Id), TimeSpan.FromSeconds(30), "Owner GUI");

        // 2. Launch 2 Slave GUI clients sharing the Owner's basic/user data directories (same local daemon),
        //    snapped side-by-side inside the primary work area so both timelines/panels stay visible and clickable.
        using var guiSlave1 = LaunchGuiSlave(owner, projectDir, "GUI-Slave-1", slotIndex: 0);
        using var guiSlave2 = LaunchGuiSlave(owner, projectDir, "GUI-Slave-2", slotIndex: 1);

        WaitForClipsVisible(guiSlave1, specs.Select(s => s.Id), TimeSpan.FromSeconds(30), "GUI-Slave-1");
        WaitForClipsVisible(guiSlave2, specs.Select(s => s.Id), TimeSpan.FromSeconds(30), "GUI-Slave-2");

        // 3. Connect 2 non-GUI Slave clients directly to the local daemon using JoinAsSlave
        //    (the exact same NamedPipe + EditingClient wire protocol used by headless/PowerShell clients).
        await using var nonGuiSlave1 = await OpenDaemonSlaveClientAsync(owner.BasicDataDirectory, projectDir, "NonGui-Slave-1");
        await using var nonGuiSlave2 = await OpenDaemonSlaveClientAsync(owner.BasicDataDirectory, projectDir, "NonGui-Slave-2");

        var nonGuiInfo1 = await nonGuiSlave1.Client.GetSessionInfoAsync();
        var nonGuiInfo2 = await nonGuiSlave2.Client.GetSessionInfoAsync();
        Assert.AreEqual(EditingSessionRole.Slave, nonGuiInfo1.Role, "NonGui-Slave-1 must have Slave role.");
        Assert.AreEqual(EditingSessionRole.Slave, nonGuiInfo2.Role, "NonGui-Slave-2 must have Slave role.");
        TestContext.WriteLine($"Connected non-GUI slaves: {nonGuiInfo1.SessionId}, {nonGuiInfo2.SessionId}.");

        // 4. Launch all 4 Slave edits simultaneously using a Barrier so lock/edit requests truly overlap.
        using var startBarrier = new Barrier(4);
        using var uiPointerGate = new SemaphoreSlim(1, 1);
        var results = new ConcurrentBag<SlaveWorkerResult>();

        var tGui1 = Task.Run(() => RunGuiSlaveEdit(guiSlave1, specs[0], "GUI-Slave-1", startBarrier, uiPointerGate, results));
        var tGui2 = Task.Run(() => RunGuiSlaveEdit(guiSlave2, specs[1], "GUI-Slave-2", startBarrier, uiPointerGate, results));
        var tNonGui1 = Task.Run(() => RunNonGuiSlaveEditAsync(nonGuiSlave1.Client, specs[2], "NonGui-Slave-1", startBarrier, results));
        var tNonGui2 = Task.Run(() => RunNonGuiSlaveEditAsync(nonGuiSlave2.Client, specs[3], "NonGui-Slave-2", startBarrier, results));

        await Task.WhenAll(tGui1, tGui2, tNonGui1, tNonGui2);

        foreach (var result in results.OrderBy(r => r.WorkerName, StringComparer.Ordinal))
        {
            TestContext.WriteLine($"[{result.WorkerName}] modifiedOnServerPrompt={result.SawModifiedOnServerPrompt}");
            foreach (var diag in result.Diagnostics)
            {
                TestContext.WriteLine($"  {diag}");
            }
            if (result.Error is not null)
            {
                TestContext.WriteLine($"  ERROR: {result.Error}");
            }
        }

        var failures = results.Where(r => r.Error is not null).ToList();
        if (failures.Count > 0)
        {
            Assert.Fail(
                "One or more parallel Slave clients failed or hit a conflict:\n" +
                string.Join("\n", failures.Select(f => $"[{f.WorkerName}] {f.Error!.GetType().Name}: {f.Error.Message}")));
        }

        // 5. Ask the Owner GUI for a fresh RPC connection through the authorization dialog,
        //    then verify every single edit and confirm zero leftover clip locks over RPC.
        BringToForeground(owner);
        await using var verifyClient = await RequestAuthorizedEditingClientAsync(
            owner, requestDir, "UITestVerifyClient", "Verify parallel slave edits via RPC");

        var activeLocks = await verifyClient.GetClipLocksAsync();
        Assert.IsEmpty(
            activeLocks.Locks,
            "Expected all clip locks to be released after all Slaves finished editing, but found: " +
            string.Join(", ", activeLocks.Locks.Select(l => $"{l.ClipId} (owner={l.OwnerDisplayName}, dirty={l.Dirty})")));

        var verifiedState = await verifyClient.GetProjectStateAsync();
        var verifiedDraft = JsonSerializer.Deserialize<DraftStructureJSON>(verifiedState.TimelineJson, JsonOptions)!;
        Assert.HasCount(specs.Length, verifiedDraft.Clips, $"Expected exactly {specs.Length} clips after parallel editing.");

        foreach (var spec in specs)
        {
            var actual = verifiedDraft.Clips.SingleOrDefault(c => c.Id == spec.Id);
            Assert.IsNotNull(actual, $"Clip {spec.Id} ({spec.ExpectedName}) is missing from the project state.");
            Assert.AreEqual(spec.ExpectedName, actual.Name, $"Clip {spec.Id} Name mismatch.");
            Assert.AreEqual(spec.TrackId, actual.LayerIndex, $"Clip {spec.Id} Track/LayerIndex mismatch.");
            Assert.AreEqual(spec.ExpectedStartFrame, actual.StartFrame, $"Clip {spec.Id} StartFrame mismatch.");
            Assert.AreEqual(spec.ExpectedDuration, actual.Duration, $"Clip {spec.Id} Duration mismatch.");
        }

        // External one-time RPC connections are derived as Master sessions, so they can inspect
        // project state and clip locks but cannot call Owner-only ListEditingSessions.
        var verifyInfo = await verifyClient.GetSessionInfoAsync();
        Assert.AreEqual(EditingSessionRole.Master, verifyInfo.Role, "Expected GUI-authorized RPC verifier session to have Master role.");
        var listEx = await Assert.ThrowsAsync<RenderRpcException>(async () => await verifyClient.ListEditingSessionsAsync());
        Assert.AreEqual(RenderErrorCode.Unauthorized, listEx.Error.Code, "Non-Owner Master session must not be allowed to list editing sessions.");
        TestContext.WriteLine($"Verified all {specs.Length} clips and 0 leftover locks via GUI-authorized RPC session {verifyInfo.SessionId} (role={verifyInfo.Role}).");

        // Also confirm the Owner GUI itself didn't crash during parallel editing.
        Assert.IsFalse(owner.HasExited, "Owner GUI exited unexpectedly.");
        Assert.IsFalse(guiSlave1.HasExited, "GUI-Slave-1 exited unexpectedly.");
        Assert.IsFalse(guiSlave2.HasExited, "GUI-Slave-2 exited unexpectedly.");
    }

    private AppSession LaunchGuiSlave(AppSession owner, string projectDir, string label, int slotIndex)
    {
        var slave = AppSession.LaunchShared(
            owner.BasicDataDirectory,
            owner.UserDataDirectory,
            startupTimeout: TimeSpan.FromSeconds(45),
            extraArgs: ["--consoleLog", $"\"{projectDir}\""],
            readyAutomationId: null);

        try
        {
            slave.SnapToGridSlot(slotIndex, columns: 2, rows: 1);
            // Owner already holds the project in the local daemon, so the second GUI must show
            // the owner-occupied ActionSheet. Choose "作为从属客户端连接".
            var joinSlaveButton = slave.FindElementByNameInApp("作为从属客户端连接", TimeSpan.FromSeconds(45));
            if (joinSlaveButton is null)
            {
                slave.CaptureScreenshot($"{label}_missing_join_slave.png");
                Assert.Fail($"[{label}] Expected owner-occupied dialog with '作为从属客户端连接' button.");
            }
            slave.ActivateElement(joinSlaveButton);
            Wait.UntilInputIsProcessed();

            Assert.IsNotNull(
                slave.FindByAutomationId("Draft_PlayPauseButton", TimeSpan.FromSeconds(45)),
                $"[{label}] Timed out waiting for DraftPage to open as Slave.");

            var title = Retry.WhileFalse(
                () =>
                {
                    var name = slave.MainWindow.Properties.Name.ValueOrDefault ?? string.Empty;
                    return name.Contains("Slave", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("从属客户端", StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(10),
                TimeSpan.FromMilliseconds(250));
            TestContext.WriteLine($"[{label}] Window title: '{slave.MainWindow.Properties.Name.ValueOrDefault}'");
            Assert.IsTrue(title.Success, $"[{label}] Expected window title to indicate Slave mode, got '{slave.MainWindow.Properties.Name.ValueOrDefault}'.");
            return slave;
        }
        catch
        {
            slave.Dispose();
            throw;
        }
    }

    private static void BringToForeground(AppSession session)
    {
        var hwnd = session.MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, SwRestore);
            SetForegroundWindow(hwnd);
        }
        session.MainWindow.Focus();
        Wait.UntilInputIsProcessed();
        Thread.Sleep(150);
    }

    private void RunGuiSlaveEdit(
        AppSession slave,
        SeedClipSpec spec,
        string workerName,
        Barrier startBarrier,
        SemaphoreSlim uiPointerGate,
        ConcurrentBag<SlaveWorkerResult> results)
    {
        var result = new SlaveWorkerResult { WorkerName = workerName };
        try
        {
            if (!startBarrier.SignalAndWait(TimeSpan.FromSeconds(60)))
            {
                throw new TimeoutException($"[{workerName}] Timed out waiting at parallel start barrier.");
            }

            // 1. Select the assigned clip on the timeline (serialize only the physical OS mouse click
            //    so overlapping Slave windows do not intercept each other's pointer input).
            uiPointerGate.Wait();
            try
            {
                BringToForeground(slave);
                var clipElement = slave.FindByAutomationId($"Draft_Clip_{spec.Id:N}", TimeSpan.FromSeconds(20));
                slave.ClickElementCenter(clipElement);
            }
            finally
            {
                uiPointerGate.Release();
            }
            result.Diagnostics.Add($"Clicked clip {spec.Id:N}");

            // 2. Acquire the clip lock via the Slave placeholder button.
            DismissUnexpectedSyncPromptIfPresent(slave, result);
            var acquireButton = slave.FindElementByNameInApp("锁定此片段", TimeSpan.FromSeconds(15));
            if (acquireButton is null)
            {
                slave.CaptureScreenshot($"{workerName}_missing_acquire_lock.png");
                var dialogText = slave.TryGetContentDialogText(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException(
                    $"[{workerName}] Could not find '锁定此片段' button for clip {spec.Id:N}. Dialog={dialogText ?? "<none>"}");
            }
            slave.ActivateElement(acquireButton);
            Wait.UntilInputIsProcessed();
            result.Diagnostics.Add("Clicked '锁定此片段'");

            // Wait for ClipInfo_TabView to appear (confirms lock acquired and editable).
            slave.FindByAutomationId("ClipInfo_TabView", TimeSpan.FromSeconds(20));
            result.Diagnostics.Add("ClipInfo_TabView ready (lock acquired)");

            // 3. Edit display name in General tab.
            slave.SetTextByAutomationId("displayName-value", spec.ExpectedName, TimeSpan.FromSeconds(10));
            // Switch to Timing tab to commit OnUnfocusedAndValueChanged on displayName-value.
            slave.ClickByAutomationId("ClipInfo_TabView_Tab_timing_Label", TimeSpan.FromSeconds(10));
            Thread.Sleep(500); // Allow PropertyPanelBuilder debounce timer (350ms) to fire.
            result.Diagnostics.Add($"Updated displayName to '{spec.ExpectedName}'");

            DismissUnexpectedSyncPromptIfPresent(slave, result);

            // 4. Edit clip duration in Timing tab.
            slave.FindByAutomationId("ClipInfo_Timing_StartEntry", TimeSpan.FromSeconds(10));
            slave.SetTextByAutomationId("ClipInfo_Timing_LengthEntry", spec.ExpectedDuration.ToString(), TimeSpan.FromSeconds(10));
            slave.ClickByAutomationId("ClipInfo_Timing_ApplyButton", TimeSpan.FromSeconds(10));
            Thread.Sleep(600);
            result.Diagnostics.Add($"Applied duration={spec.ExpectedDuration}");

            DismissUnexpectedSyncPromptIfPresent(slave, result);

            // 5. Unlock the clip (commits the locked edits in one snapshot).
            slave.ClickByAutomationId("ClipInfo_UnlockButton", TimeSpan.FromSeconds(10));
            result.Diagnostics.Add("Clicked ClipInfo_UnlockButton");

            var commitButton = slave.FindElementByNameInApp("提交修改并解锁", TimeSpan.FromSeconds(5));
            if (commitButton is not null)
            {
                slave.ActivateElement(commitButton);
                Wait.UntilInputIsProcessed();
                result.Diagnostics.Add("Confirmed '提交修改并解锁'");
            }

            // Wait until the unlock finishes and the acquire placeholder returns.
            var unlocked = Retry.WhileNull(
                () => slave.FindElementByNameInApp("锁定此片段", TimeSpan.FromMilliseconds(400)),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(300));
            if (!unlocked.Success)
            {
                var dialogText = slave.TryGetContentDialogText(TimeSpan.FromSeconds(2));
                if (!string.IsNullOrWhiteSpace(dialogText))
                {
                    slave.CaptureScreenshot($"{workerName}_unlock_dialog.png");
                    throw new InvalidOperationException($"[{workerName}] Unexpected dialog after unlock: {dialogText}");
                }
            }
            result.Diagnostics.Add("Unlock completed");
        }
        catch (Exception ex)
        {
            result.Error = ex;
            try { slave.CaptureScreenshot($"{workerName}_error.png"); } catch { }
        }
        finally
        {
            results.Add(result);
        }
    }

    private static void DismissUnexpectedSyncPromptIfPresent(AppSession slave, SlaveWorkerResult result)
    {
        var dialogText = slave.TryGetContentDialogText(TimeSpan.FromMilliseconds(350));
        if (dialogText is null)
        {
            return;
        }

        if (dialogText.Contains("已被其他客户端修改", StringComparison.Ordinal))
        {
            result.SawModifiedOnServerPrompt = true;
            result.Diagnostics.Add($"OBSERVED sync conflict prompt: {dialogText.Replace('\n', ' ')}");
            var cancel = slave.FindElementByNameInApp("取消", TimeSpan.FromSeconds(2));
            if (cancel is not null)
            {
                slave.ActivateElement(cancel);
                Wait.UntilInputIsProcessed();
            }
        }
    }

    private static async Task RunNonGuiSlaveEditAsync(
        EditingClient client,
        SeedClipSpec spec,
        string workerName,
        Barrier startBarrier,
        ConcurrentBag<SlaveWorkerResult> results)
    {
        var result = new SlaveWorkerResult { WorkerName = workerName };
        try
        {
            if (!startBarrier.SignalAndWait(TimeSpan.FromSeconds(60)))
            {
                throw new TimeoutException($"[{workerName}] Timed out waiting at parallel start barrier.");
            }

            await client.AcquireClipLocksAsync(new AcquireClipLocksRequest
            {
                ClipIds = [spec.Id],
                Reason = $"{workerName} parallel edit",
            });
            result.Diagnostics.Add($"Acquired lock for clip {spec.Id:N}");

            // Perform multiple rapid edits while the GUI Slaves are locking/editing their own clips
            // to stress lock isolation and concurrent live-state projection.
            for (int step = 1; step <= 2; step++)
            {
                await client.ExecuteProjectEditAsync(new ProjectEditRequest
                {
                    Kind = ProjectEditKind.PatchClip,
                    ParametersJson = JsonSerializer.Serialize(new
                    {
                        ClipId = spec.Id,
                        Name = $"{workerName}_Step{step}",
                        StartFrame = spec.ExpectedStartFrame,
                        DurationFrames = spec.ExpectedDuration,
                    }),
                    Change = new EditingChange { ChangeReason = $"{workerName} step {step}" },
                });
                await Task.Delay(250);
            }

            await client.ExecuteProjectEditAsync(new ProjectEditRequest
            {
                Kind = ProjectEditKind.PatchClip,
                ParametersJson = JsonSerializer.Serialize(new
                {
                    ClipId = spec.Id,
                    Name = spec.ExpectedName,
                    StartFrame = spec.ExpectedStartFrame,
                    DurationFrames = spec.ExpectedDuration,
                }),
                Change = new EditingChange { ChangeReason = $"{workerName} final edit" },
            });
            result.Diagnostics.Add($"Patched clip to name='{spec.ExpectedName}', start={spec.ExpectedStartFrame}, duration={spec.ExpectedDuration}");

            var release = await client.ReleaseClipLocksAsync(new ReleaseClipLocksRequest
            {
                ClipIds = [spec.Id],
                Rollback = false,
                Change = new EditingChange { ChangeReason = $"{workerName} commit" },
            });
            Assert.IsTrue(release.SnapshotCommitted, $"[{workerName}] Expected unlock to commit a snapshot.");
            result.Diagnostics.Add($"Released lock and committed snapshot {release.Version?.SnapshotId}");
        }
        catch (Exception ex)
        {
            result.Error = ex;
        }
        finally
        {
            results.Add(result);
        }
    }

    private static void WaitForClipsVisible(AppSession session, IEnumerable<Guid> clipIds, TimeSpan timeout, string label)
    {
        var ids = clipIds.ToArray();
        var result = Retry.WhileFalse(
            () => ids.All(id => session.TryFindByAutomationId($"Draft_Clip_{id:N}", TimeSpan.FromMilliseconds(200)) is not null),
            timeout,
            TimeSpan.FromMilliseconds(400));

        if (!result.Success)
        {
            session.CaptureScreenshot($"{label}_missing_seeded_clips.png");
            var missing = ids.Where(id => session.TryFindByAutomationId($"Draft_Clip_{id:N}", TimeSpan.FromMilliseconds(100)) is null);
            Assert.Fail($"[{label}] Timed out waiting for seeded clips: {string.Join(", ", missing.Select(g => g.ToString("N")))}");
        }
    }

    private static ClipDraftDTO CreateSolidColorClip(SeedClipSpec spec, uint fps, int colorIndex)
    {
        var (r, g, b) = colorIndex switch
        {
            0 => ((ushort)60000, (ushort)18000, (ushort)18000),
            1 => ((ushort)18000, (ushort)55000, (ushort)22000),
            2 => ((ushort)18000, (ushort)28000, (ushort)60000),
            _ => ((ushort)58000, (ushort)46000, (ushort)12000),
        };
        return new ClipDraftDTO
        {
            Id = spec.Id,
            Name = spec.InitialName,
            FromPlugin = "projectFrameCut.Render.Plugins.InternalPluginBase",
            TypeName = nameof(ClipMode.SolidColorClip),
            ClipType = ClipMode.SolidColorClip,
            LayerIndex = spec.TrackId,
            SubLayerIndex = 0,
            StartFrame = spec.InitialStartFrame,
            Duration = spec.InitialDuration,
            IsInfiniteLength = true,
            ShouldDisplayInUI = true,
            FrameTime = 1f / fps,
            SecondPerFrameRatio = 1,
            TargetWidth = 1920,
            TargetHeight = 1080,
            MetaData = new Dictionary<string, object>
            {
                ["R"] = r,
                ["G"] = g,
                ["B"] = b,
                ["A"] = 1f,
                ["SolidColorOutputWidth"] = 1920,
                ["SolidColorOutputHeight"] = 1080,
                ["SolidColorUseFixedOutputSize"] = true,
            },
        };
    }

    private static async Task<EditingClient> RequestAuthorizedEditingClientAsync(
        AppSession owner,
        string requestDir,
        string appName,
        string purpose)
    {
        using var proc = owner.StartCliProcess(
            $"rpc_request --name={appName} --author=UITester --purpose=\"{purpose}\" --wait --requestDir=\"{requestDir}\" --forceRouteToCLI");

        var stdOutTask = proc.StandardOutput.ReadToEndAsync();
        var stdErrTask = proc.StandardError.ReadToEndAsync();

        var dialogText = owner.TryGetContentDialogText(TimeSpan.FromSeconds(25));
        if (dialogText is null)
        {
            owner.CaptureScreenshot($"rpc_{appName}_dialog_missing.png");
            Assert.Fail(
                $"Expected RPC authorization dialog for '{appName}'. hasExited={proc.HasExited}, " +
                $"exitCode={(proc.HasExited ? proc.ExitCode.ToString() : "running")}, " +
                $"stdout={(stdOutTask.IsCompleted ? stdOutTask.Result : "<pending>")}, " +
                $"stderr={(stdErrTask.IsCompleted ? stdErrTask.Result : "<pending>")}");
        }
        StringAssert.Contains(dialogText, appName);

        owner.WaitForContentDialogButtonAndClick("PrimaryButton", TimeSpan.FromSeconds(10));
        Assert.IsTrue(proc.WaitForExit(15_000), $"Approved rpc_request for '{appName}' should exit promptly.");

        var stdOut = await stdOutTask;
        var stdErr = await stdErrTask;
        Assert.AreEqual(0, proc.ExitCode, $"rpc_request for '{appName}' failed. stdout={stdOut} stderr={stdErr}");

        var conn = ParseRpcConnection(stdErr, stdOut);
        var transport = new NamedPipeRenderClientTransport(conn.EditingPipeName, conn.Token, appName);
        var client = new EditingClient(transport, appName);
        try
        {
            _ = await client.GetCapabilitiesAsync();
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private static RpcConnectionInfo ParseRpcConnection(string stdErr, string stdOut)
    {
        foreach (var payload in new[] { stdErr, stdOut })
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                continue;
            }

            foreach (var line in payload.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith('{') || !trimmed.Contains("\"connection\"", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("connection", out var conn))
                {
                    var token = conn.TryGetProperty("Token", out var tk) ? tk.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        var editingPipe = conn.TryGetProperty("EditingPipeName", out var ep) && !string.IsNullOrWhiteSpace(ep.GetString())
                            ? ep.GetString()!
                            : conn.TryGetProperty("PipeName", out var pp) && !string.IsNullOrWhiteSpace(pp.GetString())
                                ? pp.GetString()!
                                : RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.EditingPipeSuffix;
                        var renderingPipe = conn.TryGetProperty("RenderingPipeName", out var rp) && !string.IsNullOrWhiteSpace(rp.GetString())
                            ? rp.GetString()!
                            : RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.RenderingPipeSuffix;
                        return new RpcConnectionInfo(editingPipe, renderingPipe, token);
                    }
                }
            }
        }

        throw new InvalidOperationException($"Could not parse RPC connection JSON from rpc_request output. stderr={stdErr}, stdout={stdOut}");
    }

    private sealed class DaemonSlaveLease(ProjectManagementClient lease, EditingClient client) : IAsyncDisposable
    {
        public EditingClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await lease.SendAsync<EmptyResponse>(ProjectManagementOperation.CloseProjectSession, cancellationToken: cts.Token);
            }
            catch { }
            await Client.DisposeAsync();
            await lease.DisposeAsync();
        }
    }

    private static async Task<DaemonSlaveLease> OpenDaemonSlaveClientAsync(
        string basicDataDirectory,
        string projectDir,
        string displayName)
    {
        var descriptor = await DaemonDescriptor.ReadAsync(basicDataDirectory)
            ?? throw new InvalidOperationException($"Local daemon descriptor not found under '{basicDataDirectory}'.");

        await using var manager = new ProjectManagementClient(new DaemonRouteTransport(descriptor, "projects"));
        var session = await manager.SendAsync<ManagedProjectSessionInfo>(
            ProjectManagementOperation.OpenEditingSession,
            new ProjectManagementRequest
            {
                LocalPath = projectDir,
                OpenMode = ProjectOpenMode.JoinAsSlave,
                ClientDisplayName = displayName,
            });

        var route = $"sessions/{session.SessionId:D}/";
        var lease = new ProjectManagementClient(new DaemonRouteTransport(descriptor, route, session.Token));
        var client = new EditingClient(new DaemonRouteTransport(descriptor, route + "editing", session.Token), displayName);
        return new DaemonSlaveLease(lease, client);
    }
}
