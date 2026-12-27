namespace projectFrameCut.PowerShell.Tests;

[TestClass]
public sealed class ConnectedProjectCmdletTests
{
    private static async Task<(TempProjectDirectory Root, TempProjectDirectory UserData, OfflineProjectInfo Project, InProcessRpcProjectServer Server)> StartProjectServerAsync(
        PowerShellTestSession ps,
        string name = "ConnectedDemo")
    {
        var root = new TempProjectDirectory("pjfc-ps-rpc-root");
        var userData = new TempProjectDirectory("pjfc-ps-rpc-userdata");
        var created = ps.Invoke(
            "New-Project -ProjectRoot $root -Name $name -Width 1920 -Height 1080 -FrameRate 60 -PassThru",
            new Dictionary<string, object?> { ["root"] = root.Path, ["name"] = name });
        var project = (OfflineProjectInfo)created[0].BaseObject;
        var server = await InProcessRpcProjectServer.StartAsync(project.Path, userData.Path);
        return (root, userData, project, server);
    }

    [TestMethod]
    public void CommandsFailWhenNotConnected()
    {
        using var ps = new PowerShellTestSession();

        var errors = ps.InvokeExpectingErrors("Get-ProjectInfo");
        Assert.IsTrue(errors.Count > 0, "Expected Get-ProjectInfo to fail when no session is connected.");
        StringAssert.Contains(errors[0].ToString(), "Connect-ProjectFrameCut");
    }

    [TestMethod]
    public async Task ConnectGetInfoAndDisconnectWorkOverNamedPipes()
    {
        using var ps = new PowerShellTestSession();
        var (root, userData, project, server) = await StartProjectServerAsync(ps);
        using var _root = root;
        using var _userData = userData;
        await using var _server = server;

        var connected = ps.Invoke(
            "Connect-ProjectFrameCut -PipeId $token",
            new Dictionary<string, object?> { ["token"] = server.Token });
        Assert.AreEqual(1, connected.Count);
        Assert.AreEqual(true, connected[0].Properties["Connected"].Value);

        var info = ps.Invoke("Get-ProjectInfo");
        Assert.AreEqual(1, info.Count);
        Assert.AreEqual(project.Name, info[0].Properties["Name"].Value?.ToString());
        Assert.AreEqual(1920, Convert.ToInt32(info[0].Properties["WidthPixels"].Value));
        Assert.AreEqual(1080, Convert.ToInt32(info[0].Properties["HeightPixels"].Value));
        Assert.AreEqual(60u, Convert.ToUInt32(info[0].Properties["FrameRate"].Value));

        ps.Invoke("Disconnect-ProjectFrameCut");

        var errorsAfterDisconnect = ps.InvokeExpectingErrors("Get-ProjectInfo");
        Assert.IsTrue(errorsAfterDisconnect.Count > 0, "Expected Get-ProjectInfo to fail after Disconnect-ProjectFrameCut.");
    }

    [TestMethod]
    public async Task TrackClipAnnotationAndSaveLifecycleWorksOverRpc()
    {
        using var ps = new PowerShellTestSession();
        var (root, userData, _, server) = await StartProjectServerAsync(ps, "EditLifecycle");
        using var _root = root;
        using var _userData = userData;
        await using var _server = server;

        ps.Invoke("Connect-ProjectFrameCut -PipeId $token", new Dictionary<string, object?> { ["token"] = server.Token });
        try
        {
            var script = """
                $track = Add-ProjectTrack -PassThru
                $clip = Add-ProjectSolidColorClip -TrackId $track.TrackId -Name 'Intro' -StartFrame 0 -DurationFrames 60 -Red 65535 -Green 0 -Blue 0 -Alpha 1 -PassThru
                $updated = Set-ProjectClip -ClipId $clip.ClipId -Name 'IntroRenamed' -StartFrame 15 -ChangeReason 'Rename intro' -PassThru
                $annotation = Add-ProjectAnnotation -Text 'Check cut' -TrackId $track.TrackId -Frame 15 -PassThru
                Save-Project -ChangeReason 'Save lifecycle test' | Out-Null
                [pscustomobject]@{
                    TrackId = $track.TrackId
                    ClipId = $clip.ClipId
                    UpdatedName = $updated.Name
                    UpdatedStartFrame = $updated.StartFrame
                    ClipCount = @(Get-ProjectClip -TrackId $track.TrackId).Count
                    AnnotationCount = @(Get-ProjectAnnotation -TrackId $track.TrackId).Count
                    HistoryCount = @(Get-ProjectHistory).Count
                }
                """;
            var summary = ps.Invoke(script)[0];

            Assert.AreEqual("IntroRenamed", summary.Properties["UpdatedName"].Value?.ToString());
            Assert.AreEqual(15u, Convert.ToUInt32(summary.Properties["UpdatedStartFrame"].Value));
            Assert.AreEqual(1, Convert.ToInt32(summary.Properties["ClipCount"].Value));
            Assert.AreEqual(1, Convert.ToInt32(summary.Properties["AnnotationCount"].Value));
            Assert.IsTrue(Convert.ToInt32(summary.Properties["HistoryCount"].Value) >= 1);

            var clipId = (Guid)summary.Properties["ClipId"].Value;
            ps.Invoke(
                "Remove-ProjectClip -ClipId $clipId -ChangeReason 'Remove intro'",
                new Dictionary<string, object?> { ["clipId"] = clipId });
            var remaining = ps.Invoke("Get-ProjectClip");
            Assert.AreEqual(0, remaining.Count);
        }
        finally
        {
            ps.InvokeExpectingErrors("Disconnect-ProjectFrameCut");
        }
    }

    [TestMethod]
    public async Task BatchCommitsMultipleEditsAndStopDiscardsUncommittedEdits()
    {
        using var ps = new PowerShellTestSession();
        var (root, userData, _, server) = await StartProjectServerAsync(ps, "BatchDemo");
        using var _root = root;
        using var _userData = userData;
        await using var _server = server;

        ps.Invoke("Connect-ProjectFrameCut -PipeId $token", new Dictionary<string, object?> { ["token"] = server.Token });
        try
        {
            var commitScript = """
                Start-ProjectBatch | Out-Null
                $track = Add-ProjectTrack -PassThru
                Add-ProjectSolidColorClip -TrackId $track.TrackId -Name 'First' -StartFrame 0 -DurationFrames 30 -PassThru | Out-Null
                Add-ProjectSolidColorClip -TrackId $track.TrackId -Name 'Second' -StartFrame 30 -DurationFrames 30 -PassThru | Out-Null
                $stagedCount = @(Get-ProjectClip -TrackId $track.TrackId).Count
                Complete-ProjectBatch -ChangeReason 'Commit batch' | Out-Null
                [pscustomobject]@{
                    StagedCount = $stagedCount
                    CommittedCount = @(Get-ProjectClip -TrackId $track.TrackId).Count
                    TrackId = $track.TrackId
                }
                """;
            var committed = ps.Invoke(commitScript)[0];
            Assert.AreEqual(2, Convert.ToInt32(committed.Properties["StagedCount"].Value));
            Assert.AreEqual(2, Convert.ToInt32(committed.Properties["CommittedCount"].Value));

            var trackId = Convert.ToInt32(committed.Properties["TrackId"].Value);
            var discardScript = """
                Start-ProjectBatch | Out-Null
                Add-ProjectSolidColorClip -TrackId $trackId -Name 'ShouldDiscard' -StartFrame 60 -DurationFrames 30 -PassThru | Out-Null
                $staged = @(Get-ProjectClip -TrackId $trackId).Count
                Stop-ProjectBatch | Out-Null
                [pscustomobject]@{
                    Staged = $staged
                    AfterStop = @(Get-ProjectClip -TrackId $trackId).Count
                }
                """;
            var discarded = ps.Invoke(discardScript, new Dictionary<string, object?> { ["trackId"] = trackId })[0];
            Assert.AreEqual(3, Convert.ToInt32(discarded.Properties["Staged"].Value));
            Assert.AreEqual(2, Convert.ToInt32(discarded.Properties["AfterStop"].Value));
        }
        finally
        {
            ps.InvokeExpectingErrors("Disconnect-ProjectFrameCut");
        }
    }
}
