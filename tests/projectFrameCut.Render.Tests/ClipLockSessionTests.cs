using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class ClipLockSessionTests
{
    private static readonly JsonSerializerOptions JsonOptions = new();

    [TestMethod]
    public async Task MasterDerivesSlaveAndSlaveCannotEscalate()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        var masterInfo = await master.GetSessionInfoAsync();
        Assert.AreEqual(EditingSessionRole.Owner, masterInfo.Role);

        var created = await master.CreateEditingSessionAsync(new()
        {
            Role = EditingSessionRole.Slave,
            DisplayName = "agent-a",
        });
        Assert.AreEqual(EditingSessionRole.Slave, created.Session.Role);
        Assert.AreEqual(masterInfo.SessionId, created.Session.ParentSessionId);

        await using var slave = host.ConnectSession(created.Session);
        var slaveInfo = await slave.GetSessionInfoAsync();
        Assert.AreEqual(EditingSessionRole.Slave, slaveInfo.Role);
        Assert.AreEqual(created.Session.SessionId, slaveInfo.SessionId);

        var ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.CreateEditingSessionAsync(new() { Role = EditingSessionRole.Master }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.ListEditingSessionsAsync());
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.RevokeEditingSessionAsync(new() { SessionId = created.Session.SessionId }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        // Spoofing OnBehalfOfSessionId from Slave is rejected.
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.AcquireClipLocksAsync(new()
            {
                ClipIds = [fixture.ClipA.Id],
                OnBehalfOfSessionId = masterInfo.SessionId,
            }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);
    }

    [TestMethod]
    public async Task SlaveMustLockBeforeEditAndAutoLocksCreatedClip()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        var opened = await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        await using var slave = host.ConnectSlave("agent-1");

        // Editing unlocked clip fails with ClipLockRequired.
        var required = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await PatchClipAsync(slave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "Forbidden" }));
        Assert.AreEqual(RenderErrorCode.ClipLockRequired, required.Error.Code);

        // Creating a new clip via ApplyDraftState succeeds and auto-locks it to the Slave.
        var newClip = MakeClip(Guid.NewGuid(), "SlaveCreated", startFrame: 120, duration: 40);
        var currentDraft = JsonSerializer.Deserialize<DraftStructureJSON>(opened.State.TimelineJson, JsonOptions)!;
        currentDraft.Clips = [.. currentDraft.Clips, newClip];
        await slave.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = JsonSerializer.Serialize(currentDraft, JsonOptions),
            AssetsJson = opened.State.AssetsJson,
            NoSave = false,
        });

        var locks = await master.GetClipLocksAsync();
        var newLock = locks.Locks.Single(l => l.ClipId == newClip.Id);
        Assert.AreEqual((await slave.GetSessionInfoAsync()).SessionId, newLock.OwnerSessionId);
        Assert.IsTrue(newLock.CreatedWhileLocked);
        Assert.IsTrue(newLock.Dirty);

        // Slave can immediately edit the clip it created.
        await PatchClipAsync(slave, newClip.Id, new { ClipId = newClip.Id, Name = "SlaveEdited" });
        // Master cannot modify the clip locked by Slave.
        var locked = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await PatchClipAsync(master, newClip.Id, new { ClipId = newClip.Id, Name = "MasterClobber" }));
        Assert.AreEqual(RenderErrorCode.ClipLocked, locked.Error.Code);
    }

    [TestMethod]
    public async Task SplitClipAutoLocksRightHalfForSlave()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        await using var slave = host.ConnectSlave("agent-split");
        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Reason = "split" });

        var split = await slave.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.SplitClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = fixture.ClipA.Id, FrameIndex = 30u }),
        });
        var ids = JsonSerializer.Deserialize<Guid[]>(split.ResultJson)!;
        Assert.HasCount(2, ids);

        var slaveId = (await slave.GetSessionInfoAsync()).SessionId;
        var locks = (await slave.GetClipLocksAsync()).Locks;
        Assert.IsTrue(locks.Any(l => l.ClipId == ids[0] && l.OwnerSessionId == slaveId));
        Assert.IsTrue(locks.Any(l => l.ClipId == ids[1] && l.OwnerSessionId == slaveId));
    }

    [TestMethod]
    public async Task MutualExclusionAndMasterForceUnlockAllLocks()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master1 = host.ConnectGui("master-1");
        await master1.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        var master2Session = await master1.CreateEditingSessionAsync(new() { Role = EditingSessionRole.Master, DisplayName = "master-2" });
        await using var master2 = host.ConnectSession(master2Session.Session);
        await using var slaveA = host.ConnectSlave("slave-a");
        await using var slaveB = host.ConnectSlave("slave-b");

        await slaveA.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });

        // Slave B cannot lock or edit Clip A.
        var ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slaveB.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] }));
        Assert.AreEqual(RenderErrorCode.ClipLocked, ex.Error.Code);

        // Slave B cannot force-unlock Clip A.
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slaveB.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Force = true }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        // Master 1 cannot edit Clip A while locked by Slave A.
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await PatchClipAsync(master1, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "MasterEdit" }));
        Assert.AreEqual(RenderErrorCode.ClipLocked, ex.Error.Code);

        // Master 1 can force-unlock Slave A's lock.
        await master1.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Force = true });
        await PatchClipAsync(master1, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "MasterEditAfterUnlock" });

        // Master 2 locks Clip B; Master 1 can force-unlock another Master's lock too.
        await master2.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id] });
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await PatchClipAsync(master1, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "BlockedByMaster2" }));
        Assert.AreEqual(RenderErrorCode.ClipLocked, ex.Error.Code);

        await master1.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id], Force = true });
        await PatchClipAsync(master1, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "UnlockedFromMaster2" });
    }

    [TestMethod]
    public async Task LockedEditsProduceNoSnapshotUntilUnlockThenCommitInOneSnapshot()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        await using var slave = host.ConnectSlave("agent-snap");

        var initialHistoryCount = (await master.GetProjectHistoryAsync()).Nodes.Count;

        // Unlocking an unmodified lock produces zero snapshots.
        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        var noopUnlock = await slave.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        Assert.IsFalse(noopUnlock.SnapshotCommitted);
        Assert.HasCount(initialHistoryCount, (await master.GetProjectHistoryAsync()).Nodes);

        // Now lock and perform 5 edits, waiting past the 600ms debounce timer.
        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Reason = "batch edits" });
        for (int i = 1; i <= 5; i++)
        {
            await PatchClipAsync(slave, fixture.ClipA.Id, new
            {
                ClipId = fixture.ClipA.Id,
                Name = $"Edit-{i}",
                StartFrame = (uint)(i * 2),
            });
        }

        await Task.Delay(900);

        // Still no new snapshot created while locked!
        Assert.HasCount(initialHistoryCount, (await master.GetProjectHistoryAsync()).Nodes);

        // Live state already reflects the latest edit.
        var liveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("Edit-5", liveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Unlock commits ALL 5 edits in exactly ONE snapshot.
        var unlock = await slave.ReleaseClipLocksAsync(new()
        {
            ClipIds = [fixture.ClipA.Id],
            Change = new() { ChangeReason = "Commit all 5" },
        });
        Assert.IsTrue(unlock.SnapshotCommitted);

        var historyAfter = await master.GetProjectHistoryAsync();
        Assert.HasCount(initialHistoryCount + 1, historyAfter.Nodes);
        Assert.AreEqual("Commit all 5", historyAfter.Nodes.First(n => n.IsCurrentSnapshot).ChangeReason);

        // A single Undo reverts all 5 edits back to the original clip name.
        await master.UndoAsync();
        var undoneDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", undoneDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
    }

    [TestMethod]
    public async Task ConcurrentUnlockProjectsOutOtherSessionsUncommittedEdits()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        await using var slaveA = host.ConnectSlave("slave-a");
        await using var slaveB = host.ConnectSlave("slave-b");

        await slaveA.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await slaveB.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id] });

        await PatchClipAsync(slaveA, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "A-wip" });
        await PatchClipAsync(slaveB, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-committed" });

        // Slave B unlocks Clip B while Slave A still holds uncommitted Clip A.
        var unlockB = await slaveB.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id] });
        Assert.IsTrue(unlockB.SnapshotCommitted);

        // Inspect the persisted snapshot file directly: it must have B-committed and ClipA (NOT A-wip).
        var snapBId = unlockB.Version!.SnapshotId;
        var snapBDraft = JsonSerializer.Deserialize<DraftStructureJSON>(
            File.ReadAllText(Path.Combine(fixture.Root, "saveSlots", $"slot_{snapBId}", "timeline.json")), JsonOptions)!;
        Assert.AreEqual("B-committed", snapBDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
        Assert.AreEqual("ClipA", snapBDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Live state must still retain both A-wip and B-committed.
        var liveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-wip", liveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-committed", liveDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        // Now Slave A unlocks Clip A: second snapshot contains both A-wip and B-committed.
        var unlockA = await slaveA.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        Assert.IsTrue(unlockA.SnapshotCommitted);
        var snapADraft = JsonSerializer.Deserialize<DraftStructureJSON>(
            File.ReadAllText(Path.Combine(fixture.Root, "saveSlots", $"slot_{unlockA.Version!.SnapshotId}", "timeline.json")), JsonOptions)!;
        Assert.AreEqual("A-wip", snapADraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-committed", snapADraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
    }

    [TestMethod]
    public async Task AtomicMultiClipLockAndMasterStaleFullDraftRejection()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        var opened = await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        await using var slaveA = host.ConnectSlave("slave-a");
        await using var slaveB = host.ConnectSlave("slave-b");

        await slaveA.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id] });

        // Locking [A, B] fails atomically; A must NOT remain locked.
        var ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slaveB.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id, fixture.ClipB.Id] }));
        Assert.AreEqual(RenderErrorCode.ClipLocked, ex.Error.Code);
        Assert.IsFalse((await master.GetClipLocksAsync()).Locks.Any(l => l.ClipId == fixture.ClipA.Id));

        // Slave A modifies Clip B; Master sends stale ApplyDraftState modifying A with old B -> strictly rejected with ClipLocked.
        await PatchClipAsync(slaveA, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-fresh" });
        var staleDraft = JsonSerializer.Deserialize<DraftStructureJSON>(opened.State.TimelineJson, JsonOptions)!;
        staleDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name = "A-master";
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await master.ApplyDraftStateAsync(new()
            {
                ProjectJson = opened.State.ProjectJson,
                TimelineJson = JsonSerializer.Serialize(staleDraft, JsonOptions),
                AssetsJson = opened.State.AssetsJson,
                NoSave = false,
            }));
        Assert.AreEqual(RenderErrorCode.ClipLocked, ex.Error.Code);
    }

    [TestMethod]
    public async Task SlaveRestrictionsAllowResourcesAndBlockNonClipMutations()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        var opened = await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        await using var slave = host.ConnectSlave("slave-res");

        // Non-clip mutations blocked for Slave.
        var ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.ExecuteProjectEditAsync(new()
            {
                Kind = ProjectEditKind.SetSettings,
                ParametersJson = JsonSerializer.Serialize(new { Name = "Hacked" }),
            }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.ExecuteProjectEditAsync(new()
            {
                Kind = ProjectEditKind.SetTrackMuted,
                ParametersJson = JsonSerializer.Serialize(new { TrackId = 0, Muted = true }),
            }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.ExecuteProjectEditAsync(new()
            {
                Kind = ProjectEditKind.RemoveTrack,
                ParametersJson = JsonSerializer.Serialize(new { TrackId = 0 }),
            }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slave.UndoAsync());
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        // Resource-related asset addition via ApplyDraftState IS allowed for Slave.
        var assets = JsonSerializer.Deserialize<List<AssetItem>>(opened.State.AssetsJson, JsonOptions)!;
        assets.Add(new AssetItem { AssetId = "slave-asset-1", Name = "slave-resource", Path = "asset/r.txt", AssetType = AssetType.Other });
        await slave.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = opened.State.TimelineJson,
            AssetsJson = JsonSerializer.Serialize(assets, JsonOptions),
            NoSave = false,
        });

        var updatedAssets = JsonSerializer.Deserialize<List<AssetItem>>((await master.GetProjectStateAsync()).AssetsJson, JsonOptions)!;
        Assert.IsTrue(updatedAssets.Any(a => a.AssetId == "slave-asset-1"));
    }

    [TestMethod]
    public async Task HistoryNavigationBlockedWhileLockedAndRevokeSupportsCommitOrRollback()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        // Rollback revoke test
        var s1 = await master.CreateEditingSessionAsync(new() { Role = EditingSessionRole.Slave, DisplayName = "s1" });
        await using var slave1 = host.ConnectSession(s1.Session);
        await slave1.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await PatchClipAsync(slave1, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "RolledBack" });

        // Undo blocked while lock active.
        var ex = await Assert.ThrowsAsync<RenderRpcException>(async () => await master.UndoAsync());
        Assert.AreEqual(RenderErrorCode.ClipLocked, ex.Error.Code);

        await master.RevokeEditingSessionAsync(new() { SessionId = s1.Session.SessionId, CommitDirty = false });
        var afterRollback = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", afterRollback.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.IsEmpty((await master.GetClipLocksAsync()).Locks);

        // Commit revoke test
        var s2 = await master.CreateEditingSessionAsync(new() { Role = EditingSessionRole.Slave, DisplayName = "s2" });
        await using var slave2 = host.ConnectSession(s2.Session);
        await slave2.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id] });
        await PatchClipAsync(slave2, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "CommittedOnRevoke" });
        await master.RevokeEditingSessionAsync(new() { SessionId = s2.Session.SessionId, CommitDirty = true });

        var afterCommit = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("CommittedOnRevoke", afterCommit.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
        Assert.IsEmpty((await master.GetClipLocksAsync()).Locks);
    }

    [TestMethod]
    public async Task DisconnectedSlaveKeepsLockDuringGraceThenRollsBackAfterTimeout()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot,
            disconnectLockGracePeriod: TimeSpan.FromMilliseconds(350));
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        var created = await master.CreateEditingSessionAsync(new()
        {
            Role = EditingSessionRole.Slave,
            DisplayName = "pipe-slave",
            CreatePipe = true,
        });
        var endpoint = new EditingPipeEndpoint(created.PipeName, created.Token);

        // First connection locks and edits Clip A, then disconnects.
        await using (var slave1 = EditingClient.Connect(endpoint, "pipe-slave-1"))
        {
            await slave1.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
            await PatchClipAsync(slave1, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "DuringGrace" });
        }

        // Wait briefly (still inside 350ms grace window): lock and edits remain.
        await Task.Delay(100);
        Assert.HasCount(1, (await master.GetClipLocksAsync()).Locks);
        var duringGrace = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("DuringGrace", duringGrace.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Wait past grace timeout: edits are rolled back and lock released.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && (await master.GetClipLocksAsync()).Locks.Count > 0)
            await Task.Delay(50);

        Assert.IsEmpty((await master.GetClipLocksAsync()).Locks);
        var afterTimeout = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", afterTimeout.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
    }

    [TestMethod]
    public async Task OwnerHasAllMasterCapabilitiesAndIsUnique()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var owner = host.ConnectGui("owner-client");
        await owner.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        var ownerInfo = await owner.GetSessionInfoAsync();
        Assert.AreEqual(EditingSessionRole.Owner, ownerInfo.Role);

        // Cannot derive a second Owner session via CreateEditingSession or CreateAdditionalPipe.
        var ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await owner.CreateEditingSessionAsync(new() { Role = EditingSessionRole.Owner, DisplayName = "fake-owner" }));
        Assert.AreEqual(RenderErrorCode.BackendFailure, ex.Error.Code);

        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await owner.CreateAdditionalPipeAsync(token, [], EditingSessionRole.Owner, "fake-owner-pipe"));
        Assert.AreEqual(RenderErrorCode.BackendFailure, ex.Error.Code);

        // Owner cannot revoke itself.
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await owner.RevokeEditingSessionAsync(new() { SessionId = ownerInfo.SessionId }));
        Assert.AreEqual(RenderErrorCode.BackendFailure, ex.Error.Code);

        // Derive a child Master session.
        var createdMaster = await owner.CreateEditingSessionAsync(new() { Role = EditingSessionRole.Master, DisplayName = "child-master" });
        await using var childMaster = host.ConnectSession(createdMaster.Session);
        var masterInfo = await childMaster.GetSessionInfoAsync();
        Assert.AreEqual(EditingSessionRole.Master, masterInfo.Role);

        // Master has editing and force-unlock capabilities, matching Owner.
        await using var slave = host.ConnectSlave("child-slave");
        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await childMaster.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Force = true });
        await PatchClipAsync(childMaster, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "MasterEdited" });

        // Master CANNOT list or revoke sessions or impersonate Owner.
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await childMaster.ListEditingSessionsAsync());
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        var slaveInfo = await slave.GetSessionInfoAsync();
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await childMaster.RevokeEditingSessionAsync(new() { SessionId = slaveInfo.SessionId }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);

        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await childMaster.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id], OnBehalfOfSessionId = ownerInfo.SessionId }));
        Assert.AreEqual(RenderErrorCode.Unauthorized, ex.Error.Code);
    }

    [TestMethod]
    public async Task OwnerCanListAndTerminateChildSessionsAndTheirPipeTransports()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var owner = host.ConnectGui("owner-pipe");
        await owner.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        var masterCreated = await owner.CreateEditingSessionAsync(new()
        {
            Role = EditingSessionRole.Master,
            DisplayName = "pipe-master",
            CreatePipe = true,
        });
        var slaveCreated = await owner.CreateEditingSessionAsync(new()
        {
            Role = EditingSessionRole.Slave,
            DisplayName = "pipe-slave",
            CreatePipe = true,
        });

        await using var pipeMaster = EditingClient.Connect(new EditingPipeEndpoint(masterCreated.PipeName, masterCreated.Token), "pipe-master-conn");
        await using var pipeSlave = EditingClient.Connect(new EditingPipeEndpoint(slaveCreated.PipeName, slaveCreated.Token), "pipe-slave-conn");

        // Perform a call on each so both connections are registered and active.
        _ = await pipeMaster.GetRevisionAsync();
        await pipeSlave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Reason = "pipe-lock" });
        await PatchClipAsync(pipeSlave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "SlaveDirty" });

        var list = (await owner.ListEditingSessionsAsync()).Sessions;
        Assert.HasCount(3, list);
        var ownerEntry = list.Single(s => s.Role == EditingSessionRole.Owner);
        var masterEntry = list.Single(s => s.SessionId == masterCreated.Session.SessionId);
        var slaveEntry = list.Single(s => s.SessionId == slaveCreated.Session.SessionId);
        Assert.IsTrue(ownerEntry.Connected);
        Assert.IsTrue(masterEntry.Connected);
        Assert.AreEqual("NamedPipe", masterEntry.TransportKind);
        Assert.IsTrue(slaveEntry.Connected);
        Assert.AreEqual("NamedPipe", slaveEntry.TransportKind);
        Assert.IsTrue(slaveEntry.HasDirtyLocks);
        Assert.HasCount(1, slaveEntry.HeldClipIds);

        // Revoking Master immediately tears down its pipe transport.
        await owner.RevokeEditingSessionAsync(new() { SessionId = masterCreated.Session.SessionId, CommitDirty = false });
        await AssertThrowsTerminatedAsync(async () => await pipeMaster.GetRevisionAsync());

        // Revoking Slave rolls back its dirty lock and terminates its pipe transport.
        await owner.RevokeEditingSessionAsync(new() { SessionId = slaveCreated.Session.SessionId, CommitDirty = false });
        await AssertThrowsTerminatedAsync(async () => await pipeSlave.GetRevisionAsync());

        var afterDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await owner.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", afterDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.IsEmpty((await owner.GetClipLocksAsync()).Locks);
    }

    [TestMethod]
    public async Task ManagedProjectSessionsSupportsMultiClientJoinRevokeReclaimAndTakeover()
    {
        using var fixture = new LockFixture();

        // 1) Remote server mode (exposeLocalAccess = false): takeover must be rejected.
        await using (var remoteSessions = new ManagedProjectSessions(fixture.BaseDir, 60,
            (root, _, _) => StartInProcessWorkersAsync(root, fixture.UserDataRoot),
            exposeLocalAccess: false))
        {
            var listResponse = await remoteSessions.DispatchAsync(
                ProjectManagementClient.CreateRequest(ProjectManagementOperation.ListProjects, new ProjectManagementRequest()));
            ProjectManagementClient.ThrowIfError(listResponse);
            var catalog = RenderRpcSerializer.Deserialize<ProjectCatalog>(listResponse.Payload);
            var remoteProjectId = catalog.Projects.Single().Id;

            var ownerLease = await OpenManagedAsync(remoteSessions, projectId: remoteProjectId, localPath: "", ProjectOpenMode.Default, "owner-remote");
            Assert.AreEqual(EditingSessionRole.Owner, ownerLease.Role);

            // Second client with Default fails with ProjectInUse + OwnerOccupied details (CanTakeover = false).
            var conflict = await Assert.ThrowsAsync<RenderRpcException>(async () =>
                await OpenManagedAsync(remoteSessions, projectId: remoteProjectId, localPath: "", ProjectOpenMode.Default, "second-remote"));
            Assert.AreEqual(RenderErrorCode.ProjectInUse, conflict.Error.Code);
            Assert.IsTrue(ProjectOwnerOccupiedDetails.TryParse(conflict.Error.Details, out var details));
            Assert.IsTrue(details!.OwnerOccupied);
            Assert.IsTrue(details.CanJoin);
            Assert.IsFalse(details.CanTakeover);

            // Takeover in remote mode is rejected.
            var takeoverDenied = await Assert.ThrowsAsync<RenderRpcException>(async () =>
                await OpenManagedAsync(remoteSessions, projectId: remoteProjectId, localPath: "", ProjectOpenMode.TakeoverOwner, "attacker"));
            Assert.AreEqual(RenderErrorCode.Unauthorized, takeoverDenied.Error.Code);

            // Close owner so remote host cleanly disposes.
            await CloseManagedAsync(remoteSessions, ownerLease);
        }

        // 2) Local Daemon mode (exposeLocalAccess = true): full multi-client lifecycle + takeover.
        var createdWorkers = new List<IManagedProjectWorkers>();
        await using (var daemonSessions = new ManagedProjectSessions(fixture.BaseDir, 60,
            async (root, _, _) =>
            {
                var w = await StartInProcessWorkersAsync(root, fixture.UserDataRoot);
                createdWorkers.Add(w);
                return w;
            },
            exposeLocalAccess: true))
        {
            var ownerLease = await OpenManagedAsync(daemonSessions, fixture.Root, ProjectOpenMode.Default, "owner-ui");
            Assert.AreEqual(EditingSessionRole.Owner, ownerLease.Role);

            var conflict = await Assert.ThrowsAsync<RenderRpcException>(async () =>
                await OpenManagedAsync(daemonSessions, fixture.Root, ProjectOpenMode.Default, "second-ui"));
            Assert.AreEqual(RenderErrorCode.ProjectInUse, conflict.Error.Code);
            Assert.IsTrue(ProjectOwnerOccupiedDetails.TryParse(conflict.Error.Details, out var details));
            Assert.IsTrue(details!.OwnerOccupied);
            Assert.IsTrue(details.CanJoin);
            Assert.IsTrue(details.CanTakeover);

            // Join as Master and as Slave.
            var masterLease = await OpenManagedAsync(daemonSessions, fixture.Root, ProjectOpenMode.JoinAsMaster, "sub-master");
            var slaveLease = await OpenManagedAsync(daemonSessions, fixture.Root, ProjectOpenMode.JoinAsSlave, "sub-slave");
            Assert.AreEqual(EditingSessionRole.Master, masterLease.Role);
            Assert.AreEqual(EditingSessionRole.Slave, slaveLease.Role);

            // Verify Master can edit unlocked clip, Slave must lock first.
            using (var useMaster = daemonSessions.Acquire(masterLease.SessionId, masterLease.Token, out var mCode))
            {
                Assert.AreEqual(RenderErrorCode.None, mCode);
                var mc = new EditingClient(new DirectRenderTransport(useMaster!.Editing), "sub-master");
                await PatchClipAsync(mc, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "JoinedMasterEdit" });
                await Assert.ThrowsAsync<RenderRpcException>(async () => await mc.ListEditingSessionsAsync());
            }

            using (var useSlave = daemonSessions.Acquire(slaveLease.SessionId, slaveLease.Token, out var sCode))
            {
                Assert.AreEqual(RenderErrorCode.None, sCode);
                var sc = new EditingClient(new DirectRenderTransport(useSlave!.Editing), "sub-slave");
                var reqEx = await Assert.ThrowsAsync<RenderRpcException>(async () =>
                    await PatchClipAsync(sc, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "BlockedSlave" }));
                Assert.AreEqual(RenderErrorCode.ClipLockRequired, reqEx.Error.Code);
            }

            // Owner lists all 3 sessions and revokes Slave -> Slave lease is immediately closed.
            using (var useOwner = daemonSessions.Acquire(ownerLease.SessionId, ownerLease.Token, out var oCode))
            {
                Assert.AreEqual(RenderErrorCode.None, oCode);
                var oc = new EditingClient(new DirectRenderTransport(useOwner!.Editing), "owner-ui");
                var sessionsList = (await oc.ListEditingSessionsAsync()).Sessions;
                Assert.HasCount(3, sessionsList);
                Assert.IsTrue(sessionsList.All(s => s.Connected && s.TransportKind == "Daemon"));

                await oc.RevokeEditingSessionAsync(new() { SessionId = slaveLease.EditingSessionId, CommitDirty = false });
            }

            Assert.IsNull(daemonSessions.Acquire(slaveLease.SessionId, slaveLease.Token, out var revokedCode));
            Assert.AreEqual(RenderErrorCode.SessionNotFound, revokedCode);

            // Owner leaves while Master remains -> Master keeps working, new Default client reclaims Owner.
            await CloseManagedAsync(daemonSessions, ownerLease);
            using (var masterStillActive = daemonSessions.Acquire(masterLease.SessionId, masterLease.Token, out var masterStillOk))
            {
                Assert.IsNotNull(masterStillActive);
                Assert.AreEqual(RenderErrorCode.None, masterStillOk);
            }

            var reclaimedOwner = await OpenManagedAsync(daemonSessions, fixture.Root, ProjectOpenMode.Default, "reclaimed-owner");
            Assert.AreEqual(EditingSessionRole.Owner, reclaimedOwner.Role);
            Assert.HasCount(1, createdWorkers);

            // Takeover disposes old workers, invalidates existing leases, starts fresh workers as new Owner.
            var newOwner = await OpenManagedAsync(daemonSessions, fixture.Root, ProjectOpenMode.TakeoverOwner, "takeover-owner");
            Assert.AreEqual(EditingSessionRole.Owner, newOwner.Role);
            Assert.HasCount(2, createdWorkers);
            Assert.IsTrue(createdWorkers[0].Exited.IsCompleted);
            Assert.IsNull(daemonSessions.Acquire(reclaimedOwner.SessionId, reclaimedOwner.Token, out var oldOwnerCode));
            Assert.AreEqual(RenderErrorCode.SessionNotFound, oldOwnerCode);
            Assert.IsNull(daemonSessions.Acquire(masterLease.SessionId, masterLease.Token, out var oldMasterCode));
            Assert.AreEqual(RenderErrorCode.SessionNotFound, oldMasterCode);

            await CloseManagedAsync(daemonSessions, newOwner);
            Assert.IsTrue(createdWorkers[1].Exited.IsCompleted);
        }
    }

    [TestMethod]
    public async Task LockRevisionTracksLockMutationsWithoutTriggeringContentChange()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        var opened = await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        await using var slave = host.ConnectSlave("agent-lockrev");

        var initial = await master.GetRevisionAsync();
        Assert.IsTrue(initial.LockRevision > 0);

        // Acquire increments LockRevision without looking like an external content change.
        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Reason = "test" });
        var afterAcquire = await master.GetRevisionAsync();
        Assert.IsTrue(afterAcquire.LockRevision > initial.LockRevision);
        Assert.IsFalse(EditingRevision.HasExternalContentChange(initial, afterAcquire));

        // Clean release increments LockRevision without looking like an external content change.
        await slave.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        var afterCleanRelease = await master.GetRevisionAsync();
        Assert.IsTrue(afterCleanRelease.LockRevision > afterAcquire.LockRevision);
        Assert.IsFalse(EditingRevision.HasExternalContentChange(afterAcquire, afterCleanRelease));

        // Re-acquire and dirty the clip: LockRevision increments.
        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        var afterReacquire = await master.GetRevisionAsync();
        await PatchClipAsync(slave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "DirtyA" });
        var afterDirty = await master.GetRevisionAsync();
        Assert.IsTrue(afterDirty.LockRevision > afterReacquire.LockRevision);

        // Dirty rollback release increments LockRevision.
        await slave.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Rollback = true });
        var afterRollback = await master.GetRevisionAsync();
        Assert.IsTrue(afterRollback.LockRevision > afterDirty.LockRevision);

        // Auto-locking a newly created clip increments LockRevision.
        var newClip = MakeClip(Guid.NewGuid(), "AutoLocked", startFrame: 120, duration: 30);
        var currentDraft = JsonSerializer.Deserialize<DraftStructureJSON>(opened.State.TimelineJson, JsonOptions)!;
        currentDraft.Clips = [.. currentDraft.Clips, newClip];
        await slave.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = JsonSerializer.Serialize(currentDraft, JsonOptions),
            AssetsJson = opened.State.AssetsJson,
            NoSave = false,
        });
        var afterAutoLock = await master.GetRevisionAsync();
        Assert.IsTrue(afterAutoLock.LockRevision > afterRollback.LockRevision);
    }

    [TestMethod]
    public async Task SlaveCanAdjustLockedClipDurationAndTrackAfterLocking()
    {
        using var fixture = new LockFixture();
        // Simulate a legacy timeline.json whose ProjectSettings is null.
        var timelinePath = Path.Combine(fixture.Root, "timeline.json");
        var legacyDraft = JsonSerializer.Deserialize<DraftStructureJSON>(File.ReadAllText(timelinePath), JsonOptions)!;
        legacyDraft.ProjectSettings = null;
        var legacyJson = JsonSerializer.Serialize(legacyDraft, JsonOptions);
        File.WriteAllText(timelinePath, legacyJson);
        var slotPath = Path.Combine(fixture.Root, "saveSlots", $"slot_{legacyDraft.SnapshotID}", "timeline.json");
        File.WriteAllText(slotPath, legacyJson);

        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        await using var slave = host.ConnectSlave("agent-timing");

        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id], Reason = "adjust timing & track" });

        // Owner concurrently edits ClipB.
        await PatchClipAsync(master, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "OwnerEditedB" });

        // Slave adjusts ClipA duration and track using Basis = null against tracks [0, 1].
        await slave.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.PatchClip,
            Tracks = [0, 1],
            ParametersJson = JsonSerializer.Serialize(new
            {
                ClipId = fixture.ClipA.Id,
                DurationFrames = 90u,
                TrackId = 1u,
                StartFrame = 15u,
            }, JsonOptions),
        });

        var liveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        var liveA = liveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id);
        var liveB = liveDraft.Clips.Single(c => c.Id == fixture.ClipB.Id);
        Assert.AreEqual(90u, liveA.Duration);
        Assert.AreEqual(1u, liveA.LayerIndex);
        Assert.AreEqual(15u, liveA.StartFrame);
        Assert.AreEqual("OwnerEditedB", liveB.Name);

        var unlock = await slave.ReleaseClipLocksAsync(new()
        {
            ClipIds = [fixture.ClipA.Id],
            Change = new() { ChangeReason = "Commit duration and track" },
        });
        Assert.IsTrue(unlock.SnapshotCommitted);

        var committedDraft = JsonSerializer.Deserialize<DraftStructureJSON>(
            File.ReadAllText(Path.Combine(fixture.Root, "saveSlots", $"slot_{unlock.Version!.SnapshotId}", "timeline.json")), JsonOptions)!;
        var committedA = committedDraft.Clips.Single(c => c.Id == fixture.ClipA.Id);
        var committedB = committedDraft.Clips.Single(c => c.Id == fixture.ClipB.Id);
        Assert.AreEqual(90u, committedA.Duration);
        Assert.AreEqual(1u, committedA.LayerIndex);
        Assert.AreEqual(15u, committedA.StartFrame);
        Assert.AreEqual("OwnerEditedB", committedB.Name);
    }

    [TestMethod]
    public async Task ScopedClipIdsMergesAtomicallyAndEnforcesClipLocks()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        var opened = await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        await using var slaveA = host.ConnectSlave("slave-a");
        await using var slaveB = host.ConnectSlave("slave-b");

        await slaveA.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await slaveB.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id] });

        // Slave B edits Clip B on the server first.
        await PatchClipAsync(slaveB, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-fresh" });

        // Slave A submits a stale full draft where Clip B is stale AND has normalized metadata drift,
        // but ScopedClipIds contains only [ClipA]. Server must merge Clip A atomically without touching Clip B.
        var staleDraft = JsonSerializer.Deserialize<DraftStructureJSON>(opened.State.TimelineJson, JsonOptions)!;
        var staleA = staleDraft.Clips.Single(c => c.Id == fixture.ClipA.Id);
        staleA.Name = "A-scoped";
        var staleB = staleDraft.Clips.Single(c => c.Id == fixture.ClipB.Id);
        staleB.Name = "B-stale-drift";
        staleB.Effects = [];

        await slaveA.ApplyDraftStateAsync(new()
        {
            ProjectJson = opened.State.ProjectJson,
            TimelineJson = JsonSerializer.Serialize(staleDraft, JsonOptions),
            AssetsJson = opened.State.AssetsJson,
            NoSave = false,
            ScopedClipIds = [fixture.ClipA.Id],
        });

        var liveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-scoped", liveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-fresh", liveDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        // Slave A trying to scope another Slave's locked clip must still fail with ClipLocked.
        var lockedEx = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slaveA.ApplyDraftStateAsync(new()
            {
                ProjectJson = opened.State.ProjectJson,
                TimelineJson = JsonSerializer.Serialize(staleDraft, JsonOptions),
                AssetsJson = opened.State.AssetsJson,
                NoSave = false,
                ScopedClipIds = [fixture.ClipB.Id],
            }));
        Assert.AreEqual(RenderErrorCode.ClipLocked, lockedEx.Error.Code);

        // Slave A unlocks Clip A and tries to scope Clip A again -> must fail with ClipLockRequired.
        await slaveA.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        var requiredEx = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await slaveA.ApplyDraftStateAsync(new()
            {
                ProjectJson = opened.State.ProjectJson,
                TimelineJson = JsonSerializer.Serialize(staleDraft, JsonOptions),
                AssetsJson = opened.State.AssetsJson,
                NoSave = false,
                ScopedClipIds = [fixture.ClipA.Id],
            }));
        Assert.AreEqual(RenderErrorCode.ClipLockRequired, requiredEx.Error.Code);
    }

    private static async Task AssertThrowsTerminatedAsync(Func<Task> action)
    {
        try
        {
            await action();
            Assert.Fail("Expected revoked session transport to fail.");
        }
        catch (RenderPipeException) { }
        catch (IOException) { }
        catch (RenderRpcException ex) when (ex.Error.Code is RenderErrorCode.Unauthorized or RenderErrorCode.SessionNotFound or RenderErrorCode.Canceled) { }
    }

    private static Task<ManagedProjectSessionInfo> OpenManagedAsync(ManagedProjectSessions sessions, string root, ProjectOpenMode mode, string name)
        => OpenManagedAsync(sessions, projectId: "", localPath: root, mode, name);

    private static async Task<ManagedProjectSessionInfo> OpenManagedAsync(ManagedProjectSessions sessions, string projectId, string localPath, ProjectOpenMode mode, string name)
    {
        var envelope = ProjectManagementClient.CreateRequest(ProjectManagementOperation.OpenEditingSession, new ProjectManagementRequest
        {
            ProjectId = projectId,
            LocalPath = localPath,
            OpenMode = mode,
            ClientDisplayName = name,
        });
        var response = await sessions.DispatchAsync(envelope);
        ProjectManagementClient.ThrowIfError(response);
        return RenderRpcSerializer.Deserialize<ManagedProjectSessionInfo>(response.Payload);
    }

    private static async Task CloseManagedAsync(ManagedProjectSessions sessions, ManagedProjectSessionInfo lease)
    {
        var envelope = ProjectManagementClient.CreateRequest(ProjectManagementOperation.CloseProjectSession, new ProjectManagementRequest());
        var response = await sessions.DispatchSessionAsync(lease.SessionId, lease.Token, envelope);
        ProjectManagementClient.ThrowIfError(response);
    }

    private static async Task<IManagedProjectWorkers> StartInProcessWorkersAsync(string root, string userDataRoot)
    {
        var host = new EditingServerHost(root, userDataRoot);
        var ownerClient = host.ConnectGui("managed-editing");
        await ownerClient.OpenProjectAsync(new() { ProjectRoot = root });
        return new InProcessWorkers(host, ownerClient);
    }

    private sealed class InProcessWorkers(EditingServerHost host, EditingClient ownerClient) : IManagedProjectWorkers
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IRpcDispatcher Editing => ownerClient;
        public IRpcDispatcher? Rendering => null;
        public Task Exited => _exited.Task;

        public Task<(IRpcDispatcher Dispatcher, IAsyncDisposable? Connection)> ConnectEditingSessionAsync(
            CreateEditingSessionResponse session, string clientId, CancellationToken ct = default)
        {
            var client = host.ConnectSession(session.Session, clientId);
            return Task.FromResult<(IRpcDispatcher, IAsyncDisposable?)>((client, client));
        }

        public async ValueTask DisposeAsync()
        {
            await ownerClient.DisposeAsync();
            await host.DisposeAsync();
            _exited.TrySetResult();
        }
    }

    private static ValueTask<ProjectEditResponse> PatchClipAsync(EditingClient client, Guid clipId, object parameters)
        => client.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.PatchClip,
            ParametersJson = JsonSerializer.Serialize(parameters, JsonOptions),
        });

    private static ClipDraftDTO MakeClip(Guid id, string name, uint startFrame, uint duration) => new()
    {
        Id = id,
        Name = name,
        FromPlugin = "projectFrameCut.Render.Plugins.InternalPluginBase",
        TypeName = nameof(ClipMode.SolidColorClip),
        ClipType = ClipMode.SolidColorClip,
        LayerIndex = 0,
        SubLayerIndex = 0,
        StartFrame = startFrame,
        Duration = duration,
        IsInfiniteLength = true,
        ShouldDisplayInUI = true,
        FrameTime = 1f / 30f,
        SecondPerFrameRatio = 1,
        TargetWidth = 1920,
        TargetHeight = 1080,
    };

    private sealed class LockFixture : IDisposable
    {
        public string BaseDir { get; } = Path.Combine(Path.GetTempPath(), $"pjfc-lock-test-{Guid.NewGuid():N}");
        public string Root { get; }
        public string UserDataRoot { get; }
        public ClipDraftDTO ClipA { get; } = MakeClip(Guid.NewGuid(), "ClipA", 0, 60);
        public ClipDraftDTO ClipB { get; } = MakeClip(Guid.NewGuid(), "ClipB", 60, 60);

        public LockFixture()
        {
            Root = Path.Combine(BaseDir, "project.pjfc");
            UserDataRoot = Path.Combine(BaseDir, "userdata");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(UserDataRoot);
            var snapshotId = Guid.NewGuid();
            File.WriteAllText(Path.Combine(Root, "project.pjfc"), JsonSerializer.Serialize(new ProjectJSONStructure
            {
                ProjectName = "LockTest",
                ProjectUniqueId = Guid.NewGuid(),
                RelativeWidth = 1920,
                RelativeHeight = 1080,
                TargetFrameRate = 30,
                NormallyExited = true,
                LastSnapshotID = snapshotId,
            }, JsonOptions));
            var slotDir = Path.Combine(Root, "saveSlots", $"slot_{snapshotId}");
            Directory.CreateDirectory(slotDir);
            var timeline = JsonSerializer.Serialize(new DraftStructureJSON
            {
                SnapshotID = snapshotId,
                Clips = [ClipA, ClipB],
                SoundTracks = [],
                Duration = 120,
                ProjectSettings = new ProjectSettingsSnapshot { Width = 1920, Height = 1080, FrameRate = 30 },
            }, JsonOptions);
            File.WriteAllText(Path.Combine(Root, "timeline.json"), timeline);
            File.WriteAllText(Path.Combine(Root, "assets.json"), "[]");
            File.WriteAllText(Path.Combine(slotDir, "timeline.json"), timeline);
            File.WriteAllText(Path.Combine(slotDir, "assets.json"), "[]");
        }

        public void Dispose()
        {
            try { if (Directory.Exists(BaseDir)) Directory.Delete(BaseDir, recursive: true); } catch { }
        }
    }
}
