using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using static projectFrameCut.Editing.ProjectPersistenceService;

namespace projectFrameCut.Editing;

internal sealed class ClipLockManager
{
    private const string GeneratedAudioKey = "GeneratedFromVideo";
    private const string AudioSourceKey = "SourceClipId";

    internal sealed class LockEntry
    {
        public required Guid ClipId { get; init; }
        public required Guid OwnerSessionId { get; init; }
        public required string OwnerClientId { get; set; }
        public required string OwnerDisplayName { get; set; }
        public required EditingSessionRole OwnerRole { get; init; }
        public DateTime AcquiredAtUtc { get; init; } = DateTime.UtcNow;
        public string Reason { get; set; } = string.Empty;
        public string? BaselineClipJson { get; init; }
        public bool BaselineIsSoundtrack { get; init; }
        public Guid? BaselineBoundAudioId { get; init; }
        public string? BaselineBoundAudioJson { get; init; }
        public bool Dirty { get; set; }
        public bool CreatedWhileLocked { get; init; }
        public bool DeletedWhileLocked { get; set; }
        public EditingChange? PendingChange { get; set; }

        public ClipLockInfo ToInfo() => new()
        {
            ClipId = ClipId,
            OwnerSessionId = OwnerSessionId,
            OwnerClientId = OwnerClientId,
            OwnerDisplayName = OwnerDisplayName,
            OwnerRole = OwnerRole,
            AcquiredAtUtc = AcquiredAtUtc,
            Reason = Reason,
            Dirty = Dirty,
            CreatedWhileLocked = CreatedWhileLocked,
            DeletedWhileLocked = DeletedWhileLocked,
        };
    }

    internal sealed record DraftDiff(
        HashSet<Guid> Added,
        HashSet<Guid> Modified,
        HashSet<Guid> Removed,
        bool NonResourceGlobalChanged,
        bool ResourceChanged,
        Dictionary<Guid, Guid> GeneratedAudioToVideo)
    {
        public bool HasClipChanges => Added.Count > 0 || Modified.Count > 0 || Removed.Count > 0;
    }

    internal sealed record EditValidation(
        bool SuppressSnapshot,
        HashSet<Guid> LockedTouchedIds,
        HashSet<Guid> AutoLockIds,
        HashSet<Guid> ShadowTouchedIds);

    private readonly Dictionary<Guid, LockEntry> _locks = [];

    public bool HasAnyLock => _locks.Count > 0;
    public bool HasAnyDirtyLock => _locks.Values.Any(l => l.Dirty);

    public void Clear() => _locks.Clear();

    public List<ClipLockInfo> List() => _locks.Values
        .OrderBy(l => l.AcquiredAtUtc)
        .Select(l => l.ToInfo())
        .ToList();

    public List<Guid> HeldBy(Guid sessionId) => _locks.Values
        .Where(l => l.OwnerSessionId == sessionId)
        .OrderBy(l => l.AcquiredAtUtc)
        .Select(l => l.ClipId)
        .ToList();

    public bool HasDirtyHeldBy(Guid sessionId) => _locks.Values
        .Any(l => l.OwnerSessionId == sessionId && l.Dirty);

    public List<ClipLockInfo> Acquire(EditingSessionRegistry.SessionRecord caller, IEnumerable<Guid> clipIds,
        DraftStructureJSON draft, string reason)
    {
        var requested = clipIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (requested.Count == 0) throw new ArgumentException("At least one clip ID is required.");

        var clipsById = draft.Clips.ToDictionary(c => c.Id);
        var audioById = BuildAudioMap(draft);
        var audioToVideo = BuildGeneratedAudioMap(draft, audioById);

        // First pass: validate existence and absence of conflicts atomically.
        foreach (var id in requested)
        {
            if (_locks.TryGetValue(id, out var existing))
            {
                if (existing.OwnerSessionId != caller.SessionId)
                    throw CreateClipLockedException(existing);
                continue;
            }
            if (audioToVideo.TryGetValue(id, out var parentVideoId) && _locks.TryGetValue(parentVideoId, out var parentLock)
                && parentLock.OwnerSessionId != caller.SessionId)
                throw CreateClipLockedException(parentLock, id);

            if (!clipsById.ContainsKey(id) && !audioById.ContainsKey(id))
                throw new KeyNotFoundException($"Clip {id} was not found.");
        }

        var result = new List<ClipLockInfo>(requested.Count);
        foreach (var id in requested)
        {
            if (_locks.TryGetValue(id, out var existing))
            {
                existing.OwnerClientId = caller.ClientId;
                existing.OwnerDisplayName = caller.DisplayName;
                if (!string.IsNullOrWhiteSpace(reason)) existing.Reason = reason.Trim();
                result.Add(existing.ToInfo());
                continue;
            }

            if (clipsById.TryGetValue(id, out var clip))
            {
                var boundAudioId = GetGeneratedAudioId(clip, audioById);
                var entry = new LockEntry
                {
                    ClipId = id,
                    OwnerSessionId = caller.SessionId,
                    OwnerClientId = caller.ClientId,
                    OwnerDisplayName = caller.DisplayName,
                    OwnerRole = caller.Role,
                    Reason = reason.Trim(),
                    BaselineClipJson = Encode(clip),
                    BaselineIsSoundtrack = false,
                    BaselineBoundAudioId = boundAudioId,
                    BaselineBoundAudioJson = boundAudioId is { } aid && audioById.TryGetValue(aid, out var audio) ? Encode(audio) : null,
                };
                _locks[id] = entry;
                result.Add(entry.ToInfo());
            }
            else if (audioById.TryGetValue(id, out var audio))
            {
                var entry = new LockEntry
                {
                    ClipId = id,
                    OwnerSessionId = caller.SessionId,
                    OwnerClientId = caller.ClientId,
                    OwnerDisplayName = caller.DisplayName,
                    OwnerRole = caller.Role,
                    Reason = reason.Trim(),
                    BaselineClipJson = Encode(audio),
                    BaselineIsSoundtrack = true,
                };
                _locks[id] = entry;
                result.Add(entry.ToInfo());
            }
        }
        return result;
    }

    public void EnsureCanMutate(EditingSessionRegistry.SessionRecord caller, IEnumerable<Guid> clipIds, DraftStructureJSON draft, bool creating,
        bool allowShadowEdit = false)
    {
        if (creating) return;
        if (caller.Role == EditingSessionRole.Slave && allowShadowEdit) return;
        var audioById = BuildAudioMap(draft);
        var audioToVideo = BuildGeneratedAudioMap(draft, audioById);
        foreach (var id in clipIds.Where(id => id != Guid.Empty).Distinct())
        {
            var entry = FindOwningLock(id, audioToVideo);
            if (entry is not null)
            {
                if (entry.OwnerSessionId != caller.SessionId)
                    throw CreateClipLockedException(entry, id);
            }
            else if (caller.Role == EditingSessionRole.Slave)
            {
                throw CreateLockRequiredException(id);
            }
        }
    }

    public DraftDiff ComputeDiff(
        ProjectJSONStructure prevProject, DraftStructureJSON prevDraft, List<AssetItem> prevAssets,
        ProjectJSONStructure nextProject, DraftStructureJSON nextDraft, List<AssetItem> nextAssets)
    {
        var prevClips = prevDraft.Clips.ToDictionary(c => c.Id);
        var nextClips = nextDraft.Clips.ToDictionary(c => c.Id);
        var prevAudio = BuildAudioMap(prevDraft);
        var nextAudio = BuildAudioMap(nextDraft);

        var added = new HashSet<Guid>();
        var modified = new HashSet<Guid>();
        var removed = new HashSet<Guid>();

        foreach (var id in nextClips.Keys)
        {
            if (!prevClips.TryGetValue(id, out var before)) added.Add(id);
            else if (!ClipJsonEquals(before, nextClips[id])) modified.Add(id);
        }
        foreach (var id in prevClips.Keys)
        {
            if (!nextClips.ContainsKey(id)) removed.Add(id);
        }

        foreach (var id in nextAudio.Keys)
        {
            if (!prevAudio.TryGetValue(id, out var before)) added.Add(id);
            else if (!JsonEquals(before, nextAudio[id])) modified.Add(id);
        }
        foreach (var id in prevAudio.Keys)
        {
            if (!nextAudio.ContainsKey(id)) removed.Add(id);
        }

        // Also detect non-GUID soundtrack changes as global changes.
        var prevNonGuidAudio = prevDraft.SoundTracks.Where(t => !Guid.TryParse(t.Id, out _)).ToArray();
        var nextNonGuidAudio = nextDraft.SoundTracks.Where(t => !Guid.TryParse(t.Id, out _)).ToArray();
        bool nonGuidAudioChanged = !JsonEquals(prevNonGuidAudio, nextNonGuidAudio);

        var prevSettings = prevDraft.ProjectSettings ?? ProjectSettingsSnapshot.Capture(prevProject);
        var nextSettings = nextDraft.ProjectSettings ?? ProjectSettingsSnapshot.Capture(nextProject);
        bool settingsChanged = !JsonEquals(prevSettings, nextSettings);
        bool mutedChanged = !(prevDraft.MutedTracks ?? []).ToHashSet().SetEquals(nextDraft.MutedTracks ?? []);
        bool projectMetaChanged = !JsonEquals(ProjectMetaNode(prevProject), ProjectMetaNode(nextProject));
        bool assetsChanged = !JsonEquals(
            prevAssets.OrderBy(a => a.AssetId, StringComparer.Ordinal).ToArray(),
            nextAssets.OrderBy(a => a.AssetId, StringComparer.Ordinal).ToArray());

        var audioToVideo = BuildGeneratedAudioMap(prevDraft, prevAudio);
        foreach (var (aid, vid) in BuildGeneratedAudioMap(nextDraft, nextAudio))
            audioToVideo.TryAdd(aid, vid);

        return new DraftDiff(added, modified, removed,
            NonResourceGlobalChanged: settingsChanged || mutedChanged || projectMetaChanged || nonGuidAudioChanged,
            ResourceChanged: assetsChanged,
            GeneratedAudioToVideo: audioToVideo);
    }

    public EditValidation ValidateAndClassify(EditingSessionRegistry.SessionRecord caller, DraftDiff diff, DraftStructureJSON nextDraft,
        bool allowShadowEdit = false)
    {
        if (diff.NonResourceGlobalChanged && caller.Role == EditingSessionRole.Slave)
            throw new UnauthorizedAccessException("Slave sessions cannot modify project-wide settings or tracks.");

        var nextAudio = BuildAudioMap(nextDraft);
        var nextClips = nextDraft.Clips.ToDictionary(c => c.Id);
        var lockedTouched = new HashSet<Guid>();
        var shadowTouched = new HashSet<Guid>();
        bool allTouchedLockedByCaller = true;

        foreach (var id in diff.Modified.Union(diff.Removed))
        {
            var entry = FindOwningLock(id, diff.GeneratedAudioToVideo);
            if (entry is not null)
            {
                if (entry.OwnerSessionId == caller.SessionId)
                {
                    lockedTouched.Add(entry.ClipId);
                }
                else if (caller.Role == EditingSessionRole.Slave && allowShadowEdit)
                {
                    shadowTouched.Add(id);
                }
                else
                {
                    throw CreateClipLockedException(entry, id);
                }
            }
            else if (caller.Role == EditingSessionRole.Slave)
            {
                if (allowShadowEdit)
                    shadowTouched.Add(id);
                else
                    throw CreateLockRequiredException(id);
            }
            else
            {
                allTouchedLockedByCaller = false;
            }
        }

        var autoLockIds = new HashSet<Guid>();
        foreach (var id in diff.Added)
        {
            var entry = FindOwningLock(id, diff.GeneratedAudioToVideo);
            if (entry is not null)
            {
                if (entry.OwnerSessionId == caller.SessionId)
                {
                    lockedTouched.Add(entry.ClipId);
                    continue;
                }
                if (caller.Role == EditingSessionRole.Slave && allowShadowEdit)
                {
                    shadowTouched.Add(id);
                    continue;
                }
                throw CreateClipLockedException(entry, id);
            }

            // If this is a generated audio track whose parent video clip is being added/locked by the same caller, keep it grouped under the video clip.
            if (diff.GeneratedAudioToVideo.TryGetValue(id, out var parentVideoId) && diff.Added.Contains(parentVideoId))
                continue;

            if (caller.Role == EditingSessionRole.Slave)
            {
                // Make sure the newly created clip isn't colliding with an already-locked clip.
                if (_locks.TryGetValue(id, out var existing) && existing.OwnerSessionId != caller.SessionId)
                {
                    if (allowShadowEdit)
                    {
                        shadowTouched.Add(id);
                        continue;
                    }
                    throw CreateClipLockedException(existing, id);
                }
                if (nextClips.ContainsKey(id) || nextAudio.ContainsKey(id))
                    autoLockIds.Add(id);
            }
            else
            {
                allTouchedLockedByCaller = false;
            }
        }

        bool hasAutoLocks = autoLockIds.Count > 0;
        bool suppressSnapshot = diff.HasClipChanges
            && !diff.NonResourceGlobalChanged
            && !diff.ResourceChanged
            && (lockedTouched.Count > 0 || hasAutoLocks)
            && allTouchedLockedByCaller;

        return new EditValidation(suppressSnapshot, lockedTouched, autoLockIds, shadowTouched);
    }

    public bool ApplyPostEditTracking(EditingSessionRegistry.SessionRecord caller, EditValidation validation,
        DraftStructureJSON nextDraft, EditingChange? change)
    {
        var nextClips = nextDraft.Clips.ToDictionary(c => c.Id);
        var nextAudio = BuildAudioMap(nextDraft);
        bool changed = false;

        foreach (var id in validation.AutoLockIds)
        {
            if (_locks.ContainsKey(id)) continue;
            bool isAudio = !nextClips.ContainsKey(id) && nextAudio.ContainsKey(id);
            _locks[id] = new LockEntry
            {
                ClipId = id,
                OwnerSessionId = caller.SessionId,
                OwnerClientId = caller.ClientId,
                OwnerDisplayName = caller.DisplayName,
                OwnerRole = caller.Role,
                Reason = change?.ChangeReason is { Length: > 0 } reason ? reason : "Created by Slave",
                BaselineClipJson = null,
                BaselineIsSoundtrack = isAudio,
                CreatedWhileLocked = true,
                Dirty = true,
                PendingChange = change,
            };
            changed = true;
        }

        foreach (var id in validation.LockedTouchedIds)
        {
            if (!_locks.TryGetValue(id, out var entry)) continue;
            bool deleted = entry.BaselineIsSoundtrack
                ? !nextAudio.ContainsKey(id)
                : !nextClips.ContainsKey(id);
            if (!entry.Dirty || entry.DeletedWhileLocked != deleted)
                changed = true;
            entry.Dirty = true;
            entry.DeletedWhileLocked = deleted;
            if (change is not null) entry.PendingChange = change;
        }

        return changed;
    }

    public (List<LockEntry> Released, List<LockEntry> ToRollback) Release(
        EditingSessionRegistry.SessionRecord caller, IEnumerable<Guid>? clipIds, bool force, bool rollback)
    {
        var ids = clipIds is null
            ? HeldBy(caller.SessionId)
            : clipIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0 && clipIds is not null)
            throw new ArgumentException("At least one clip ID is required.");

        if (force && !caller.Role.IsMasterOrOwner())
            throw new UnauthorizedAccessException("Only an Owner or Master session can force-unlock clips.");

        // Validate ownership before mutating lock state.
        var targets = new List<LockEntry>();
        foreach (var id in ids)
        {
            if (!_locks.TryGetValue(id, out var entry)) continue;
            if (entry.OwnerSessionId != caller.SessionId && !force)
                throw CreateClipLockedException(entry);
            targets.Add(entry);
        }

        var toRollback = new List<LockEntry>();
        foreach (var entry in targets)
        {
            _locks.Remove(entry.ClipId);
            if (rollback && entry.Dirty) toRollback.Add(entry);
        }
        return (targets, toRollback);
    }

    public List<LockEntry> ReleaseAllForSession(Guid sessionId, bool rollback)
    {
        var targets = _locks.Values.Where(l => l.OwnerSessionId == sessionId).ToList();
        foreach (var entry in targets) _locks.Remove(entry.ClipId);
        return rollback ? targets.Where(t => t.Dirty).ToList() : targets;
    }

    public bool RecomputeSessionLockDirtyState(Guid sessionId, DraftStructureJSON slaveDraft, DraftStructureJSON mainDraft)
    {
        var slaveClips = slaveDraft.Clips.ToDictionary(c => c.Id);
        var mainClips = mainDraft.Clips.ToDictionary(c => c.Id);
        var slaveAudio = BuildAudioMap(slaveDraft);
        var mainAudio = BuildAudioMap(mainDraft);
        bool changed = false;

        foreach (var entry in _locks.Values.Where(l => l.OwnerSessionId == sessionId))
        {
            bool dirty;
            bool deleted;
            if (entry.BaselineIsSoundtrack)
            {
                bool inSlave = slaveAudio.TryGetValue(entry.ClipId, out var sAudio);
                bool inMain = mainAudio.TryGetValue(entry.ClipId, out var mAudio);
                deleted = !inSlave;
                dirty = inSlave != inMain || (inSlave && inMain && !JsonEquals(sAudio!, mAudio!));
            }
            else
            {
                bool inSlave = slaveClips.TryGetValue(entry.ClipId, out var sClip);
                bool inMain = mainClips.TryGetValue(entry.ClipId, out var mClip);
                deleted = !inSlave;
                dirty = inSlave != inMain || (inSlave && inMain && !ClipJsonEquals(sClip!, mClip!));
                if (!dirty && inSlave)
                {
                    var sAid = GetGeneratedAudioId(sClip!, slaveAudio);
                    var mAid = GetGeneratedAudioId(mClip!, mainAudio);
                    if (sAid != mAid)
                        dirty = true;
                    else if (sAid is { } aid && (!slaveAudio.TryGetValue(aid, out var sa) || !mainAudio.TryGetValue(aid, out var ma) || !JsonEquals(sa, ma)))
                        dirty = true;
                }
            }

            if (entry.Dirty != dirty || entry.DeletedWhileLocked != deleted)
            {
                entry.Dirty = dirty;
                entry.DeletedWhileLocked = deleted;
                changed = true;
            }
        }
        return changed;
    }

    public static DraftStructureJSON MergeClipSubset(DraftStructureJSON target, DraftStructureJSON source, IReadOnlySet<Guid> clipIds)
    {
        var merged = Decode<DraftStructureJSON>(Encode(target));
        if (clipIds.Count == 0) return merged;

        var sourceById = source.Clips.ToDictionary(c => c.Id);
        var scopedAudioIds = new HashSet<Guid>(clipIds);
        foreach (var clip in target.Clips.Concat(source.Clips))
        {
            if (clipIds.Contains(clip.Id) && Guid.TryParse(clip.BindedSoundTrack, out var boundId) && boundId != Guid.Empty)
                scopedAudioIds.Add(boundId);
        }

        bool IsScopedAudio(SoundtrackDTO track)
        {
            if (Guid.TryParse(track.Id, out var tid) && scopedAudioIds.Contains(tid)) return true;
            if (IsGeneratedAudioOfAny(track, clipIds)) return true;
            return false;
        }

        var nextClips = merged.Clips.Where(c => !clipIds.Contains(c.Id)).ToList();
        foreach (var id in clipIds)
        {
            if (sourceById.TryGetValue(id, out var updated))
                nextClips.Add(Decode<ClipDraftDTO>(Encode(updated)));
        }

        var nextAudio = merged.SoundTracks.Where(t => !IsScopedAudio(t)).ToList();
        foreach (var track in source.SoundTracks)
        {
            if (IsScopedAudio(track))
                nextAudio.Add(Decode<SoundtrackDTO>(Encode(track)));
        }

        merged.Clips = nextClips.ToArray();
        merged.SoundTracks = nextAudio.ToArray();
        merged.Duration = merged.Clips
            .Where(c => c.ClipType != ClipMode.AudioClip
                && !(c.ClipType == ClipMode.MarkingClip && string.Equals(c.TypeName, "RenderOutputClip", StringComparison.Ordinal)))
            .Select(c => AddFrames(c.StartFrame, c.Duration))
            .DefaultIfEmpty()
            .Max();
        merged.AudioDuration = merged.Clips
            .Where(c => c.ClipType == ClipMode.AudioClip)
            .Select(c => AddFrames(c.StartFrame, c.Duration))
            .Concat(merged.SoundTracks.Select(t => AddFrames(t.StartFrame, t.Duration)))
            .DefaultIfEmpty()
            .Max();
        return merged;
    }

    public static bool HasClipSubsetDiff(DraftStructureJSON left, DraftStructureJSON right, IReadOnlySet<Guid> clipIds)
    {
        if (clipIds.Count == 0) return false;
        var leftClips = left.Clips.ToDictionary(c => c.Id);
        var rightClips = right.Clips.ToDictionary(c => c.Id);
        var leftAudio = BuildAudioMap(left);
        var rightAudio = BuildAudioMap(right);

        var audioScope = new HashSet<Guid>(clipIds);
        foreach (var clip in left.Clips.Concat(right.Clips))
        {
            if (clipIds.Contains(clip.Id) && Guid.TryParse(clip.BindedSoundTrack, out var boundId) && boundId != Guid.Empty)
                audioScope.Add(boundId);
        }
        foreach (var track in left.SoundTracks.Concat(right.SoundTracks))
        {
            if (IsGeneratedAudioOfAny(track, clipIds) && Guid.TryParse(track.Id, out var tid) && tid != Guid.Empty)
                audioScope.Add(tid);
        }

        foreach (var id in clipIds)
        {
            bool inLeft = leftClips.TryGetValue(id, out var lc);
            bool inRight = rightClips.TryGetValue(id, out var rc);
            if (inLeft != inRight) return true;
            if (inLeft && inRight && !ClipJsonEquals(lc!, rc!)) return true;
        }

        foreach (var aid in audioScope)
        {
            bool inLeft = leftAudio.TryGetValue(aid, out var la);
            bool inRight = rightAudio.TryGetValue(aid, out var ra);
            if (inLeft != inRight) return true;
            if (inLeft && inRight && !JsonEquals(la!, ra!)) return true;
        }

        return false;
    }

    private static bool IsGeneratedAudioOfAny(SoundtrackDTO audio, IReadOnlySet<Guid> videoClipIds)
        => TryGetGeneratedAudioSourceClipId(audio) is { } vid && videoClipIds.Contains(vid);

    public DraftStructureJSON ProjectSnapshotDraft(DraftStructureJSON draft, IReadOnlySet<Guid>? committingClipIds)
    {
        var clone = Decode<DraftStructureJSON>(Encode(draft));
        var masked = _locks.Values
            .Where(l => l.Dirty && l.OwnerRole != EditingSessionRole.Slave && (committingClipIds is null || !committingClipIds.Contains(l.ClipId)))
            .ToList();
        if (masked.Count == 0) return clone;
        ApplyBaselines(clone, masked);
        return clone;
    }

    public bool ApplyBaselines(DraftStructureJSON draft, IReadOnlyCollection<LockEntry> entries)
    {
        if (entries.Count == 0) return false;
        var clips = draft.Clips.ToList();
        var audios = draft.SoundTracks.ToList();
        bool changed = false;

        foreach (var entry in entries)
        {
            if (entry.BaselineIsSoundtrack)
            {
                audios.RemoveAll(a => Guid.TryParse(a.Id, out var id) && id == entry.ClipId);
                if (!entry.CreatedWhileLocked && entry.BaselineClipJson is not null)
                    audios.Add(Decode<SoundtrackDTO>(entry.BaselineClipJson));
                changed = true;
            }
            else
            {
                clips.RemoveAll(c => c.Id == entry.ClipId);
                audios.RemoveAll(a => IsGeneratedAudioOf(a, entry.ClipId)
                    || entry.BaselineBoundAudioId is { } aid && Guid.TryParse(a.Id, out var id) && id == aid);
                if (!entry.CreatedWhileLocked && entry.BaselineClipJson is not null)
                {
                    clips.Add(Decode<ClipDraftDTO>(entry.BaselineClipJson));
                    if (entry.BaselineBoundAudioJson is not null)
                        audios.Add(Decode<SoundtrackDTO>(entry.BaselineBoundAudioJson));
                }
                changed = true;
            }
        }

        if (changed)
        {
            draft.Clips = clips.ToArray();
            draft.SoundTracks = audios.ToArray();
            draft.Duration = draft.Clips
                .Where(c => c.ClipType != ClipMode.AudioClip
                    && !(c.ClipType == ClipMode.MarkingClip && string.Equals(c.TypeName, "RenderOutputClip", StringComparison.Ordinal)))
                .Select(c => AddFrames(c.StartFrame, c.Duration))
                .DefaultIfEmpty()
                .Max();
            draft.AudioDuration = draft.Clips
                .Where(c => c.ClipType == ClipMode.AudioClip)
                .Select(c => AddFrames(c.StartFrame, c.Duration))
                .Concat(draft.SoundTracks.Select(t => AddFrames(t.StartFrame, t.Duration)))
                .DefaultIfEmpty()
                .Max();
        }
        return changed;
    }

    public RenderRpcException CreateAnyLockConflictException(string action)
    {
        var summary = string.Join(", ", _locks.Values.OrderBy(l => l.AcquiredAtUtc).Take(5)
            .Select(l => $"{l.ClipId} ({l.OwnerDisplayName}/{l.OwnerRole})"));
        var extra = _locks.Count > 5 ? $" (+{_locks.Count - 5} more)" : "";
        return new RenderRpcException(new RemoteError
        {
            Code = RenderErrorCode.ClipLocked,
            Message = $"Cannot {action} while clip locks are active: {summary}{extra}.",
            Details = Encode(List()),
        });
    }

    private LockEntry? FindOwningLock(Guid id, IReadOnlyDictionary<Guid, Guid> audioToVideo)
    {
        if (_locks.TryGetValue(id, out var direct)) return direct;
        if (audioToVideo.TryGetValue(id, out var parentId) && _locks.TryGetValue(parentId, out var parent))
            return parent;
        return null;
    }

    private static RenderRpcException CreateClipLockedException(LockEntry entry, Guid? requestedClipId = null)
    {
        var target = requestedClipId is { } rid && rid != entry.ClipId ? $"Clip {rid} (via locked clip {entry.ClipId})" : $"Clip {entry.ClipId}";
        return new RenderRpcException(new RemoteError
        {
            Code = RenderErrorCode.ClipLocked,
            Message = $"{target} is locked by {entry.OwnerDisplayName} ({entry.OwnerRole}, session {entry.OwnerSessionId}).",
            Details = Encode(entry.ToInfo()),
        });
    }

    private static RenderRpcException CreateLockRequiredException(Guid clipId) => new(new RemoteError
    {
        Code = RenderErrorCode.ClipLockRequired,
        Message = $"Slave session must lock clip {clipId} before modifying it.",
    });

    private static Dictionary<Guid, SoundtrackDTO> BuildAudioMap(DraftStructureJSON draft)
    {
        var map = new Dictionary<Guid, SoundtrackDTO>();
        foreach (var track in draft.SoundTracks)
            if (Guid.TryParse(track.Id, out var id) && id != Guid.Empty)
                map[id] = track;
        return map;
    }

    private static Dictionary<Guid, Guid> BuildGeneratedAudioMap(DraftStructureJSON draft, IReadOnlyDictionary<Guid, SoundtrackDTO> audioMap)
    {
        var map = new Dictionary<Guid, Guid>();
        foreach (var clip in draft.Clips)
        {
            if (GetGeneratedAudioId(clip, audioMap) is { } aid)
                map[aid] = clip.Id;
        }
        foreach (var (aid, audio) in audioMap)
        {
            if (map.ContainsKey(aid)) continue;
            if (TryGetGeneratedAudioSourceClipId(audio) is { } vid)
                map[aid] = vid;
        }
        return map;
    }

    private static bool IsGeneratedAudioOf(SoundtrackDTO audio, Guid videoClipId)
        => TryGetGeneratedAudioSourceClipId(audio) == videoClipId;

    private static Guid? TryGetGeneratedAudioSourceClipId(SoundtrackDTO audio)
    {
        if (bool.TryParse(audio.MetaData?.GetValueOrDefault(GeneratedAudioKey)?.ToString(), out var isGenerated) && isGenerated
            && Guid.TryParse(audio.MetaData?.GetValueOrDefault(AudioSourceKey)?.ToString(), out var sourceId) && sourceId != Guid.Empty)
            return sourceId;
        return null;
    }

    private static Guid? GetGeneratedAudioId(ClipDraftDTO clip, IReadOnlyDictionary<Guid, SoundtrackDTO> audioMap)
    {
        if (!Guid.TryParse(clip.BindedSoundTrack, out var aid) || aid == Guid.Empty) return null;
        if (!audioMap.TryGetValue(aid, out var audio)) return null;
        return bool.TryParse(audio.MetaData?.GetValueOrDefault(GeneratedAudioKey)?.ToString(), out var isGenerated) && isGenerated
            ? aid : null;
    }

    private static JsonNode? ProjectMetaNode(ProjectJSONStructure project) => JsonSerializer.SerializeToNode(new
    {
        project.ProjectName,
        project.RelativeWidth,
        project.RelativeHeight,
        project.TargetFrameRate,
        project.ThumbPath,
        Properties = project.Properties.OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
        UserDefinedProperties = project.UserDefinedProperties.OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
    }, Options);

    private static bool ClipJsonEquals(ClipDraftDTO left, ClipDraftDTO right)
    {
        var leftNode = JsonSerializer.SerializeToNode(left, Options);
        var rightNode = JsonSerializer.SerializeToNode(right, Options);
        StripAutoFrameSemanticsMetadata(leftNode);
        StripAutoFrameSemanticsMetadata(rightNode);
        return JsonNode.DeepEquals(leftNode, rightNode);
    }

    private static void StripAutoFrameSemanticsMetadata(JsonNode? clipNode)
    {
        if (clipNode is not JsonObject clipObj) return;
        clipObj.Remove(ClipDraftDTO.ProjectFrameRateMetaKey);
        clipObj.Remove(ClipDraftDTO.FrameSemanticVersionMetaKey);
    }

    private static bool JsonEquals<T>(T left, T right)
        => JsonNode.DeepEquals(
            JsonSerializer.SerializeToNode(left, Options),
            JsonSerializer.SerializeToNode(right, Options));

    private static uint AddFrames(uint start, uint length) => (uint)Math.Min((ulong)start + length, uint.MaxValue);
}
