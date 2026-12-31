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
        // Master cannot acquire a lock on the clip auto-locked by Slave, and cannot see it in Main until unlock.
        var locked = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await master.AcquireClipLocksAsync(new() { ClipIds = [newClip.Id] }));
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

        // Slave's private state reflects the latest edit, while Master's main state stays isolated until unlock.
        var slaveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slave.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("Edit-5", slaveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        var masterLiveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", masterLiveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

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
        var snapBDraft = ProjectHistoryStore.ReadForRender(fixture.Root, new(), JsonOptions, $"snapshot:{snapBId}").Timeline;
        Assert.AreEqual("B-committed", snapBDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
        Assert.AreEqual("ClipA", snapBDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Master live state reflects B-committed and original ClipA (A-wip stays isolated in Slave A's profile).
        var liveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", liveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-committed", liveDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        // Slave A's own profile still retains A-wip.
        var slaveADraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slaveA.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-wip", slaveADraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Now Slave A unlocks Clip A: second snapshot contains both A-wip and B-committed, and Slave A refreshes from Main.
        var unlockA = await slaveA.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        Assert.IsTrue(unlockA.SnapshotCommitted);
        var snapADraft = ProjectHistoryStore.ReadForRender(fixture.Root, new(), JsonOptions, $"snapshot:{unlockA.Version!.SnapshotId}").Timeline;
        Assert.AreEqual("A-wip", snapADraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-committed", snapADraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        var slaveARefreshed = JsonSerializer.Deserialize<DraftStructureJSON>((await slaveA.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-wip", slaveARefreshed.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-committed", slaveARefreshed.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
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

        // Slave A modifies Clip B in its isolated profile; Master trying to modify locked Clip B is rejected with ClipLocked.
        await PatchClipAsync(slaveA, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-fresh" });
        var masterConflictingDraft = JsonSerializer.Deserialize<DraftStructureJSON>(opened.State.TimelineJson, JsonOptions)!;
        masterConflictingDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name = "A-master";
        masterConflictingDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name = "B-master-conflict";
        ex = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await master.ApplyDraftStateAsync(new()
            {
                ProjectJson = opened.State.ProjectJson,
                TimelineJson = JsonSerializer.Serialize(masterConflictingDraft, JsonOptions),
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

        // Slave Undo is allowed on its own local profile history (no-op at branch root).
        var undoRev = await slave.UndoAsync();
        Assert.IsFalse(undoRev.Changed);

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

        // Wait briefly (still inside 350ms grace window): lock remains, Main stays clean until commit.
        await Task.Delay(100);
        Assert.HasCount(1, (await master.GetClipLocksAsync()).Locks);
        var duringGrace = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", duringGrace.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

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

        var slaveLiveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slave.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        var slaveLiveA = slaveLiveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id);
        Assert.AreEqual(90u, slaveLiveA.Duration);
        Assert.AreEqual(1u, slaveLiveA.LayerIndex);
        Assert.AreEqual(15u, slaveLiveA.StartFrame);

        var masterBeforeUnlock = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("OwnerEditedB", masterBeforeUnlock.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
        Assert.AreEqual(60u, masterBeforeUnlock.Clips.Single(c => c.Id == fixture.ClipA.Id).Duration);

        var unlock = await slave.ReleaseClipLocksAsync(new()
        {
            ClipIds = [fixture.ClipA.Id],
            Change = new() { ChangeReason = "Commit duration and track" },
        });
        Assert.IsTrue(unlock.SnapshotCommitted);

        var committedDraft = ProjectHistoryStore.ReadForRender(fixture.Root, new(), JsonOptions, $"snapshot:{unlock.Version!.SnapshotId}").Timeline;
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

        var slaveADraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slaveA.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-scoped", slaveADraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipB", slaveADraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        var slaveBDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slaveB.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("B-fresh", slaveBDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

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

        // Slave A unlocks Clip A and Slave B unlocks Clip B -> Master merges both cleanly.
        await slaveA.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await slaveB.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipB.Id] });
        var masterMerged = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-scoped", masterMerged.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-fresh", masterMerged.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        // Slave A tries to modify Clip A again after unlock -> must fail with ClipLockRequired.
        staleA.Name = "A-after-unlock";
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

    [TestMethod]
    public async Task SlaveHasIndependentUserIdAndIsolatedProfileState()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        var customUserIdA = Guid.NewGuid();
        var createdA = await master.CreateEditingSessionAsync(new()
        {
            Role = EditingSessionRole.Slave,
            DisplayName = "slave-profile-a",
            UserId = customUserIdA,
        });
        var createdB = await master.CreateEditingSessionAsync(new()
        {
            Role = EditingSessionRole.Slave,
            DisplayName = "slave-profile-b",
        });

        Assert.AreEqual(customUserIdA, createdA.Session.UserId);
        Assert.AreNotEqual(Guid.Empty, createdB.Session.UserId);
        Assert.AreNotEqual(createdA.Session.UserId, createdB.Session.UserId);

        await using var slaveA = host.ConnectSession(createdA.Session);
        await using var slaveB = host.ConnectSession(createdB.Session);

        var infoA = await slaveA.GetSessionInfoAsync();
        Assert.AreEqual(customUserIdA, infoA.UserId);

        await slaveA.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await PatchClipAsync(slaveA, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "SlaveA-Isolated" });

        // Neither Master nor Slave B sees Slave A's uncommitted edit.
        var masterDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        var slaveBDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slaveB.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", masterDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipA", slaveBDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Unlocking and committing attributes the Main history node to Slave A's UserId.
        var unlock = await slaveA.ReleaseClipLocksAsync(new()
        {
            ClipIds = [fixture.ClipA.Id],
            Change = new() { ChangeReason = "Slave A commit" },
        });
        Assert.IsTrue(unlock.SnapshotCommitted);

        var mainHistory = await master.GetProjectHistoryAsync();
        var head = mainHistory.Nodes.Single(n => n.IsCurrentSnapshot);
        Assert.AreEqual("Slave A commit", head.ChangeReason);
        Assert.AreEqual(customUserIdA, head.ChangedByUserId);
        Assert.AreEqual("slave-profile-a", head.ChangedBy);
    }

    [TestMethod]
    public async Task SlaveCanUndoRedoRestoreAndTrialRenderInOwnProfile()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        await using var slave = host.ConnectSlave("slave-history");

        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });

        await PatchClipAsync(slave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "Edit-1" });
        var rev1 = await slave.GetRevisionAsync();
        await PatchClipAsync(slave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "Edit-2" });
        var rev2 = await slave.GetRevisionAsync();
        await PatchClipAsync(slave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "Edit-3" });

        // Trial render via GetRenderProjectState sees Slave's Edit-3 while Master's render state still has ClipA.
        var slaveRender = await slave.GetRenderProjectStateAsync(new());
        var masterRender = await master.GetRenderProjectStateAsync(new());
        var slaveRenderDraft = JsonSerializer.Deserialize<DraftStructureJSON>(slaveRender.TimelineJson, JsonOptions)!;
        var masterRenderDraft = JsonSerializer.Deserialize<DraftStructureJSON>(masterRender.TimelineJson, JsonOptions)!;
        Assert.AreEqual("Edit-3", slaveRenderDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipA", masterRenderDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Slave Undo twice -> Edit-1.
        await slave.UndoAsync();
        await slave.UndoAsync();
        var afterUndoDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slave.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("Edit-1", afterUndoDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Slave Redo once -> Edit-2.
        await slave.RedoAsync();
        var afterRedoRender = await slave.GetRenderProjectStateAsync(new());
        var afterRedoDraft = JsonSerializer.Deserialize<DraftStructureJSON>(afterRedoRender.TimelineJson, JsonOptions)!;
        Assert.AreEqual("Edit-2", afterRedoDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);

        // Slave RestoreSnapshot to rev1 -> Edit-1, then back to rev2 -> Edit-2.
        var slaveHistory = await slave.GetProjectHistoryAsync();
        Assert.IsTrue(slaveHistory.State.CanUndo);
        Assert.IsTrue(slaveHistory.State.CanRedo);
        await slave.RestoreSnapshotAsync(rev1.SnapshotId);
        Assert.AreEqual("Edit-1", JsonSerializer.Deserialize<DraftStructureJSON>((await slave.GetProjectStateAsync()).TimelineJson, JsonOptions)!
            .Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        await slave.RestoreSnapshotAsync(rev2.SnapshotId);

        // Commit on unlock merges Edit-2 (NOT Edit-3) into Main.
        var unlock = await slave.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        Assert.IsTrue(unlock.SnapshotCommitted);
        var mainAfter = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("Edit-2", mainAfter.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
    }

    [TestMethod]
    public async Task SlaveShadowEditAllowsUnlockedEditsForTrialRenderAndDiscardsOnSyncOrCommit()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });
        await using var slave = host.ConnectSlave("slave-shadow");

        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });

        // Without ShadowEdit, modifying unlocked Clip B fails with ClipLockRequired.
        var blocked = await Assert.ThrowsAsync<RenderRpcException>(async () =>
            await PatchClipAsync(slave, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-Shadow" }));
        Assert.AreEqual(RenderErrorCode.ClipLockRequired, blocked.Error.Code);

        // Enable ShadowEdit via AcquireShadowEdit RPC.
        var shadowState = await slave.AcquireShadowEditAsync(new() { Enable = true, Reason = "trial composite" });
        Assert.IsTrue(shadowState.ShadowEditEnabled);
        Assert.IsTrue((await slave.GetSessionInfoAsync()).ShadowEditEnabled);

        // Edit both locked Clip A and unlocked Clip B (shadow edit).
        await PatchClipAsync(slave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "A-LockedEdit" });
        await PatchClipAsync(slave, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-ShadowEdit" });

        // Clip B is NOT locked on Main.
        var locks = (await master.GetClipLocksAsync()).Locks;
        Assert.HasCount(1, locks);
        Assert.AreEqual(fixture.ClipA.Id, locks[0].ClipId);

        // Slave's trial render sees BOTH A-LockedEdit and B-ShadowEdit; Main sees neither.
        var slaveRenderDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slave.GetRenderProjectStateAsync(new())).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-LockedEdit", slaveRenderDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-ShadowEdit", slaveRenderDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        var masterDraftBefore = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("ClipA", masterDraftBefore.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipB", masterDraftBefore.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        // Explicit SyncSlaveProfile discards shadow edits on unlocked Clip B while preserving locked Clip A.
        var synced = await slave.SyncSlaveProfileAsync(new() { PreserveLockedClips = true });
        var syncedDraft = JsonSerializer.Deserialize<DraftStructureJSON>(synced.TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-LockedEdit", syncedDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipB", syncedDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        // Shadow-edit Clip B again, then unlock & commit Clip A -> Main gets ONLY Clip A, and Slave refreshes discarding Clip B shadow edit.
        await PatchClipAsync(slave, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-ShadowEdit-2" });
        var unlock = await slave.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        Assert.IsTrue(unlock.SnapshotCommitted);

        var masterAfter = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-LockedEdit", masterAfter.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipB", masterAfter.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);

        var slaveAfter = JsonSerializer.Deserialize<DraftStructureJSON>((await slave.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-LockedEdit", slaveAfter.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipB", slaveAfter.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
    }

    [TestMethod]
    public async Task SlaveUnlockSupportsReplayHistoryMode()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        var slaveUserId = Guid.NewGuid();
        await using var slave = host.ConnectSlave("slave-replay", slaveUserId);
        var initialMainNodes = (await master.GetProjectHistoryAsync()).Nodes.Count;

        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await slave.AcquireShadowEditAsync(new() { Enable = true });

        await slave.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.PatchClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = fixture.ClipA.Id, Name = "Step-1" }, JsonOptions),
            Change = new() { ChangeReason = "Step 1 on A" },
        });
        await slave.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.PatchClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = fixture.ClipB.Id, Name = "Shadow-Only" }, JsonOptions),
            Change = new() { ChangeReason = "Shadow step on B" },
        });
        await slave.ExecuteProjectEditAsync(new()
        {
            Kind = ProjectEditKind.PatchClip,
            ParametersJson = JsonSerializer.Serialize(new { ClipId = fixture.ClipA.Id, Name = "Step-2" }, JsonOptions),
            Change = new() { ChangeReason = "Step 2 on A" },
        });

        // Unlock with ReplayHistory = true -> replays the 2 locked-clip commits and skips the shadow-only commit.
        var unlock = await slave.ReleaseClipLocksAsync(new()
        {
            ClipIds = [fixture.ClipA.Id],
            ReplayHistory = true,
        });
        Assert.IsTrue(unlock.SnapshotCommitted);

        var mainHistory = await master.GetProjectHistoryAsync();
        Assert.HasCount(initialMainNodes + 2, mainHistory.Nodes);

        var replayed = mainHistory.Nodes.Where(n => n.ChangedByUserId == slaveUserId).ToList();
        Assert.HasCount(2, replayed);
        Assert.IsTrue(replayed.Any(n => n.ChangeReason == "Step 1 on A"));
        Assert.IsTrue(replayed.Any(n => n.ChangeReason == "Step 2 on A"));
        Assert.IsFalse(replayed.Any(n => n.ChangeReason == "Shadow step on B"));

        var mainDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("Step-2", mainDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipB", mainDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
    }

    [TestMethod]
    public async Task PartialUnlockPreservesRemainingLockedClipsAndRefreshesUnlockedClips()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var master = host.ConnectGui("master");
        var opened = await master.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        // Add Clip C and Clip D on Main before Slave connects.
        var clipC = MakeClip(Guid.NewGuid(), "ClipC", 120, 60);
        var clipD = MakeClip(Guid.NewGuid(), "ClipD", 180, 60);
        var seedDraft = JsonSerializer.Deserialize<DraftStructureJSON>(opened.State.TimelineJson, JsonOptions)!;
        seedDraft.Clips = [.. seedDraft.Clips, clipC, clipD];
        await master.SaveProjectAsync(new()
        {
            State = new()
            {
                ProjectJson = opened.State.ProjectJson,
                TimelineJson = JsonSerializer.Serialize(seedDraft, JsonOptions),
                AssetsJson = opened.State.AssetsJson,
                NoSave = false,
            }
        });

        await using var slave = host.ConnectSlave("slave-partial");
        await slave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id, fixture.ClipB.Id] });
        await slave.AcquireShadowEditAsync(new() { Enable = true });

        await PatchClipAsync(slave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "A-Committed" });
        await PatchClipAsync(slave, fixture.ClipB.Id, new { ClipId = fixture.ClipB.Id, Name = "B-StillLocked" });
        await PatchClipAsync(slave, clipC.Id, new { ClipId = clipC.Id, Name = "C-Shadow" });

        // Master edits Clip D concurrently.
        await PatchClipAsync(master, clipD.Id, new { ClipId = clipD.Id, Name = "D-FromMaster" });

        // Slave unlocks ONLY Clip A.
        var unlockA = await slave.ReleaseClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        Assert.IsTrue(unlockA.SnapshotCommitted);

        // Main receives A-Committed, retains original Clip B and Clip C, and keeps D-FromMaster.
        var mainDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await master.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-Committed", mainDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("ClipB", mainDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
        Assert.AreEqual("ClipC", mainDraft.Clips.Single(c => c.Id == clipC.Id).Name);
        Assert.AreEqual("D-FromMaster", mainDraft.Clips.Single(c => c.Id == clipD.Id).Name);

        // Slave refreshes from Main: sees D-FromMaster, discards C-Shadow, and preserves still-locked B-StillLocked!
        var slaveDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await slave.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("A-Committed", slaveDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
        Assert.AreEqual("B-StillLocked", slaveDraft.Clips.Single(c => c.Id == fixture.ClipB.Id).Name);
        Assert.AreEqual("ClipC", slaveDraft.Clips.Single(c => c.Id == clipC.Id).Name);
        Assert.AreEqual("D-FromMaster", slaveDraft.Clips.Single(c => c.Id == clipD.Id).Name);
    }

    [TestMethod]
    public async Task OwnerCanBindAdditionalRpcPipeToExistingSlaveProfile()
    {
        using var fixture = new LockFixture();
        await using var host = new EditingServerHost(fixture.Root, fixture.UserDataRoot);
        await using var owner = host.ConnectGui("owner");
        await owner.OpenProjectAsync(new() { ProjectRoot = fixture.Root });

        // Create a Slave Profile without a pipe first.
        var customUserId = Guid.NewGuid();
        var created = await owner.CreateEditingSessionAsync(new()
        {
            Role = EditingSessionRole.Slave,
            DisplayName = "slave-bind-pipe",
            UserId = customUserId,
            CreatePipe = false,
        });
        Assert.AreEqual(string.Empty, created.PipeName);

        // Lock & edit Clip A via direct session connection.
        await using var directSlave = host.ConnectSession(created.Session);
        await directSlave.AcquireClipLocksAsync(new() { ClipIds = [fixture.ClipA.Id] });
        await PatchClipAsync(directSlave, fixture.ClipA.Id, new { ClipId = fixture.ClipA.Id, Name = "FromDirect" });

        // Owner binds an RPC Pipe to that existing Slave Profile.
        var pipeToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await owner.CreateSessionPipeAsync(created.Session.SessionId, pipeToken);
        var pipeName = RenderProtocol.AdditionalPipePrefix + pipeToken + RenderProtocol.EditingPipeSuffix;

        // Connecting through the newly created pipe attaches to the exact same Slave Profile & isolated state.
        await using var pipeSlave = EditingClient.Connect(new EditingPipeEndpoint(pipeName, pipeToken), "pipe-client");
        var pipeInfo = await pipeSlave.GetSessionInfoAsync();
        Assert.AreEqual(created.Session.SessionId, pipeInfo.SessionId);
        Assert.AreEqual(customUserId, pipeInfo.UserId);
        var pipeDraft = JsonSerializer.Deserialize<DraftStructureJSON>((await pipeSlave.GetProjectStateAsync()).TimelineJson, JsonOptions)!;
        Assert.AreEqual("FromDirect", pipeDraft.Clips.Single(c => c.Id == fixture.ClipA.Id).Name);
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
