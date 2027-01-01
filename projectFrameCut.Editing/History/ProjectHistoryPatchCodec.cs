using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing;

internal static class ProjectHistoryPatchCodec
{
    internal static string BuildRelativePath(DateTime savedAtLocal, string kind, Guid id)
        => $"{savedAtLocal:yyyy}/{savedAtLocal:MM}/{savedAtLocal:dd}/{savedAtLocal:HH}/{kind}_{id:D}.json";

    internal static string ResolveAbsolutePath(string historyRoot, string relativePath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(historyRoot)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"History path escapes history root: {relativePath}");
        return full;
    }

    internal static string ComputeSha256(ReadOnlySpan<byte> bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static async Task<(string Sha256, long Length)> WriteJsonAtomicAsync<T>(string path, T value, JsonSerializerOptions options)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, options);
        var sha = ComputeSha256(bytes);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
            return (sha, bytes.LongLength);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    internal static (string Sha256, long Length) WriteJsonAtomic<T>(string path, T value, JsonSerializerOptions options)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, options);
        var sha = ComputeSha256(bytes);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
            return (sha, bytes.LongLength);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    internal static T ReadJsonVerified<T>(string path, string? expectedSha256, JsonSerializerOptions options)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"History file is missing: {path}", path);
        var bytes = File.ReadAllBytes(path);
        if (!string.IsNullOrEmpty(expectedSha256))
        {
            var actual = ComputeSha256(bytes);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"History file integrity check failed for '{path}' (expected {expectedSha256}, got {actual}).");
        }
        return JsonSerializer.Deserialize<T>(bytes, options)
            ?? throw new InvalidDataException($"History file is empty or invalid: {path}");
    }

    internal static bool HasStateChanges(HistoryMaterializedState before, HistoryMaterializedState after)
    {
        var opts = ProjectPersistenceService.Options;
        if (!ProjectMetadataEquals(before.Project, after.Project, opts))
            return true;

        var beforeClips = (before.Timeline.Clips ?? []).ToDictionary(c => c.Id);
        var afterClips = (after.Timeline.Clips ?? []).ToDictionary(c => c.Id);
        if (beforeClips.Count != afterClips.Count) return true;
        foreach (var (id, clip) in afterClips)
            if (!beforeClips.TryGetValue(id, out var prev) || !ClipJsonEquals(prev, clip, opts))
                return true;

        var beforeTracks = (before.Timeline.SoundTracks ?? []).ToDictionary(t => t.Id ?? "", StringComparer.Ordinal);
        var afterTracks = (after.Timeline.SoundTracks ?? []).ToDictionary(t => t.Id ?? "", StringComparer.Ordinal);
        if (beforeTracks.Count != afterTracks.Count) return true;
        foreach (var (id, track) in afterTracks)
            if (!beforeTracks.TryGetValue(id, out var prev) || !JsonEquals(prev, track, opts))
                return true;

        var beforeMuted = (before.Timeline.MutedTracks ?? []).Order().ToArray();
        var afterMuted = (after.Timeline.MutedTracks ?? []).Order().ToArray();
        if (!beforeMuted.SequenceEqual(afterMuted)) return true;

        if (before.Timeline.Duration != after.Timeline.Duration || before.Timeline.AudioDuration != after.Timeline.AudioDuration)
            return true;

        var beforeAssets = (before.Assets ?? []).Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        var afterAssets = (after.Assets ?? []).Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        if (beforeAssets.Count != afterAssets.Count) return true;
        foreach (var (id, asset) in afterAssets)
            if (!beforeAssets.TryGetValue(id, out var prev) || !JsonEquals(prev, asset, opts))
                return true;

        var beforeRes = (before.Resources ?? []).ToDictionary(r => r.Id);
        var afterRes = (after.Resources ?? []).ToDictionary(r => r.Id);
        if (beforeRes.Count != afterRes.Count) return true;
        foreach (var (id, entry) in afterRes)
            if (!beforeRes.TryGetValue(id, out var prev) || !JsonEquals(prev, entry, opts))
                return true;

        if (before.ResourceRevision != after.ResourceRevision && (beforeRes.Count > 0 || afterRes.Count > 0))
            return true;

        return false;
    }

    internal static HistoryPatchBuildResult BuildPatch(
        HistoryMaterializedState before,
        HistoryMaterializedState after)
    {
        if (!HasStateChanges(before, after))
            return new HistoryPatchBuildResult(false, false, [], null);

        var opts = ProjectPersistenceService.Options;
        var forward = new List<HistoryPatchOp>();
        var beforeValues = new List<HistoryPatchOp>();
        bool canRollback = true;

        // 1. Project metadata/settings
        if (!ProjectMetadataEquals(before.Project, after.Project, opts))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetProjectSettings, Project = Clone(after.Project, opts) });
            beforeValues.Add(new() { Op = HistoryPatchOpKinds.SetProjectSettings, Project = Clone(before.Project, opts) });
        }

        // 2. Clips (new clips use add_clip; non-patchable clip edits promote to full snapshot)
        var beforeClips = (before.Timeline.Clips ?? []).ToDictionary(c => c.Id);
        var afterClips = (after.Timeline.Clips ?? []).ToDictionary(c => c.Id);
        foreach (var (id, clip) in afterClips)
        {
            if (!beforeClips.TryGetValue(id, out var prev))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.AddClip, ClipId = id, Clip = Clone(clip, opts) });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.RemoveClip, ClipId = id });
                continue;
            }

            if (!ClipJsonEquals(prev, clip, opts))
            {
                if (!TryAddClipOps(forward, beforeValues, prev, clip, opts, out bool clipRollback))
                    return new HistoryPatchBuildResult(true, false, [], null);
                if (!clipRollback)
                    canRollback = false;
            }
        }
        foreach (var (id, prev) in beforeClips)
        {
            if (!afterClips.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveClip, ClipId = id });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.AddClip, ClipId = id, Clip = Clone(prev, opts) });
            }
        }

        // 3. Soundtracks
        var beforeTracks = (before.Timeline.SoundTracks ?? []).ToDictionary(t => t.Id ?? "", StringComparer.Ordinal);
        var afterTracks = (after.Timeline.SoundTracks ?? []).ToDictionary(t => t.Id ?? "", StringComparer.Ordinal);
        foreach (var (id, track) in afterTracks)
        {
            if (!beforeTracks.TryGetValue(id, out var prev))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertSoundtrack, Soundtrack = Clone(track, opts) });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.RemoveSoundtrack, SoundtrackId = id });
            }
            else if (!JsonEquals(prev, track, opts))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertSoundtrack, Soundtrack = Clone(track, opts) });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.UpsertSoundtrack, Soundtrack = Clone(prev, opts) });
            }
        }
        foreach (var (id, prev) in beforeTracks)
        {
            if (!afterTracks.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveSoundtrack, SoundtrackId = id });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.UpsertSoundtrack, Soundtrack = Clone(prev, opts) });
            }
        }

        // 4. Muted tracks & durations
        var beforeMuted = (before.Timeline.MutedTracks ?? []).Order().ToArray();
        var afterMuted = (after.Timeline.MutedTracks ?? []).Order().ToArray();
        if (!beforeMuted.SequenceEqual(afterMuted))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetMutedTracks, MutedTracks = afterMuted });
            beforeValues.Add(new() { Op = HistoryPatchOpKinds.SetMutedTracks, MutedTracks = beforeMuted });
        }

        if (before.Timeline.Duration != after.Timeline.Duration || before.Timeline.AudioDuration != after.Timeline.AudioDuration)
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetDurations, Duration = after.Timeline.Duration, AudioDuration = after.Timeline.AudioDuration });
            beforeValues.Add(new() { Op = HistoryPatchOpKinds.SetDurations, Duration = before.Timeline.Duration, AudioDuration = before.Timeline.AudioDuration });
        }

        // 5. Assets
        var beforeAssets = (before.Assets ?? []).Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        var afterAssets = (after.Assets ?? []).Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        foreach (var (id, asset) in afterAssets)
        {
            if (!beforeAssets.TryGetValue(id, out var prev))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(asset, opts) });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.RemoveAsset, AssetId = id });
            }
            else if (!JsonEquals(prev, asset, opts))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(asset, opts) });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(prev, opts) });
            }
        }
        foreach (var (id, prev) in beforeAssets)
        {
            if (!afterAssets.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveAsset, AssetId = id });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(prev, opts) });
            }
        }

        // 6. Project-scoped resources
        var beforeRes = (before.Resources ?? []).ToDictionary(r => r.Id);
        var afterRes = (after.Resources ?? []).ToDictionary(r => r.Id);
        foreach (var (id, entry) in afterRes)
        {
            if (!beforeRes.TryGetValue(id, out var prev))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertResource, Resource = entry.Clone() });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.RemoveResource, ResourceId = id });
            }
            else if (!JsonEquals(prev, entry, opts))
            {
                bool onlyPreviewChanged = prev.VersionId == entry.VersionId
                    && prev.Name == entry.Name && prev.Description == entry.Description
                    && prev.ContentHash == entry.ContentHash && prev.Directory == entry.Directory
                    && prev.External == entry.External && prev.Size == entry.Size
                    && (prev.HasPreview != entry.HasPreview || prev.PreviewVersionId != entry.PreviewVersionId);
                if (onlyPreviewChanged)
                {
                    forward.Add(new() { Op = HistoryPatchOpKinds.SetResourcePreview, ResourceId = id, HasPreview = entry.HasPreview, PreviewVersionId = entry.PreviewVersionId });
                    beforeValues.Add(new() { Op = HistoryPatchOpKinds.SetResourcePreview, ResourceId = id, HasPreview = prev.HasPreview, PreviewVersionId = prev.PreviewVersionId });
                }
                else
                {
                    forward.Add(new() { Op = HistoryPatchOpKinds.UpsertResource, Resource = entry.Clone() });
                    beforeValues.Add(new() { Op = HistoryPatchOpKinds.UpsertResource, Resource = prev.Clone() });
                }
            }
        }
        foreach (var (id, prev) in beforeRes)
        {
            if (!afterRes.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveResource, ResourceId = id });
                beforeValues.Add(new() { Op = HistoryPatchOpKinds.UpsertResource, Resource = prev.Clone() });
            }
        }

        if (before.ResourceRevision != after.ResourceRevision && (beforeRes.Count > 0 || afterRes.Count > 0))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetResourceRevision, ResourceRevision = after.ResourceRevision });
            beforeValues.Add(new() { Op = HistoryPatchOpKinds.SetResourceRevision, ResourceRevision = before.ResourceRevision });
        }

        if (forward.Count == 0)
            return new HistoryPatchBuildResult(true, false, [], null);

        // Reverse order must undo forward operations symmetrically.
        beforeValues.Reverse();

        // Verify forward replay reproduces afterState exactly; otherwise promote to full snapshot.
        try
        {
            var forwardCheck = before.DeepClone();
            ApplyOps(forwardCheck, forward);
            if (HasStateChanges(forwardCheck, after))
                return new HistoryPatchBuildResult(true, false, [], null);
        }
        catch
        {
            return new HistoryPatchBuildResult(true, false, [], null);
        }

        // Verify rollback replay when available; if rollback cannot reproduce beforeState, omit BeforeValues (L3 handles undo).
        List<HistoryPatchOp>? verifiedBeforeValues = null;
        if (canRollback && beforeValues.Count > 0)
        {
            try
            {
                var reverseCheck = after.DeepClone();
                ApplyOps(reverseCheck, beforeValues);
                if (!HasStateChanges(reverseCheck, before))
                    verifiedBeforeValues = beforeValues;
            }
            catch
            {
                verifiedBeforeValues = null;
            }
        }

        return new HistoryPatchBuildResult(true, true, forward, verifiedBeforeValues);
    }

    internal static void ApplyOps(HistoryMaterializedState state, IReadOnlyList<HistoryPatchOp> ops)
    {
        var opts = ProjectPersistenceService.Options;
        List<ClipDraftDTO>? clips = null;
        List<SoundtrackDTO>? tracks = null;
        Dictionary<string, AssetItem>? assets = null;
        Dictionary<Guid, ResourceHistoryEntry>? resources = null;

        void EnsureClips() => clips ??= (state.Timeline.Clips ?? []).ToList();
        void EnsureTracks() => tracks ??= (state.Timeline.SoundTracks ?? []).ToList();
        void EnsureAssets() => assets ??= (state.Assets ?? []).Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        void EnsureResources() => resources ??= (state.Resources ?? []).ToDictionary(r => r.Id);

        foreach (var op in ops)
        {
            switch (op.Op)
            {
                case HistoryPatchOpKinds.SetProjectSettings when op.Project is not null:
                    state.Project = Clone(op.Project, opts);
                    state.Project.Settings = HistoryProjectMetadata.CloneSettings(state.Project.Settings ?? new());
                    state.Timeline.ProjectSettings = HistoryProjectMetadata.CloneSettings(state.Project.Settings);
                    break;
                case HistoryPatchOpKinds.ClipTiming:
                case HistoryPatchOpKinds.MoveClip:
                case HistoryPatchOpKinds.ResizeClip:
                case HistoryPatchOpKinds.ClipGeometry:
                case HistoryPatchOpKinds.SetClipPosition:
                case HistoryPatchOpKinds.SetClipSize:
                case HistoryPatchOpKinds.SetClipRotation:
                case HistoryPatchOpKinds.SetClipOpacity:
                case HistoryPatchOpKinds.RenameClip:
                case HistoryPatchOpKinds.SetClipFilePath:
                case HistoryPatchOpKinds.SetClipBindedSoundTrack:
                case HistoryPatchOpKinds.SetClipMetadata:
                case HistoryPatchOpKinds.AddClipEffectProvider:
                case HistoryPatchOpKinds.RemoveClipEffectProvider:
                case HistoryPatchOpKinds.UpsertClipEffectProvider:
                case HistoryPatchOpKinds.ReorderClipEffectProviders:
                case HistoryPatchOpKinds.SetClipEffectProviderEnabled:
                case HistoryPatchOpKinds.SetClipEffectProviderName:
                case HistoryPatchOpKinds.SetClipEffectFieldValue:
                case HistoryPatchOpKinds.SetClipEffectInputAnchor:
                case HistoryPatchOpKinds.SetClipEffectAnchor:
                {
                    EnsureClips();
                    var clip = op.ClipId is { } opClipId ? clips!.FirstOrDefault(c => c.Id == opClipId) : null;
                    if (clip is null || !TryApplyClipOp(clip, op, opts))
                        throw new InvalidDataException($"History op '{op.Op}' could not be applied.");
                    break;
                }
                case HistoryPatchOpKinds.AddClip when op.Clip is not null:
                {
                    EnsureClips();
                    if (clips!.Any(c => c.Id == op.Clip.Id))
                        throw new InvalidDataException($"History op '{op.Op}' cannot overwrite existing clip '{op.Clip.Id}'.");
                    clips.Add(Clone(op.Clip, opts));
                    break;
                }
                case HistoryPatchOpKinds.RemoveClip when op.ClipId is { } cid:
                    EnsureClips();
                    clips!.RemoveAll(c => c.Id == cid);
                    break;
                case HistoryPatchOpKinds.UpsertSoundtrack when op.Soundtrack is not null:
                {
                    EnsureTracks();
                    var idx = tracks!.FindIndex(t => string.Equals(t.Id, op.Soundtrack.Id, StringComparison.Ordinal));
                    var clone = Clone(op.Soundtrack, opts);
                    if (idx >= 0) tracks[idx] = clone;
                    else tracks.Add(clone);
                    break;
                }
                case HistoryPatchOpKinds.RemoveSoundtrack when op.SoundtrackId is not null:
                    EnsureTracks();
                    tracks!.RemoveAll(t => string.Equals(t.Id, op.SoundtrackId, StringComparison.Ordinal));
                    break;
                case HistoryPatchOpKinds.SetMutedTracks:
                    state.Timeline.MutedTracks = op.MutedTracks is null ? [] : new HashSet<uint>(op.MutedTracks);
                    break;
                case HistoryPatchOpKinds.SetDurations:
                    if (op.Duration is { } d) state.Timeline.Duration = d;
                    if (op.AudioDuration is { } ad) state.Timeline.AudioDuration = ad;
                    break;
                case HistoryPatchOpKinds.UpsertAsset when op.Asset is { AssetId: not null }:
                    EnsureAssets();
                    assets![op.Asset.AssetId!] = Clone(op.Asset, opts);
                    break;
                case HistoryPatchOpKinds.RemoveAsset when op.AssetId is not null:
                    EnsureAssets();
                    assets!.Remove(op.AssetId);
                    break;
                case HistoryPatchOpKinds.UpsertResource when op.Resource is not null:
                    EnsureResources();
                    resources![op.Resource.Id] = op.Resource.Clone();
                    break;
                case HistoryPatchOpKinds.RemoveResource when op.ResourceId is { } rid:
                    EnsureResources();
                    resources!.Remove(rid);
                    break;
                case HistoryPatchOpKinds.SetResourcePreview when op.ResourceId is { } rid:
                    EnsureResources();
                    if (resources!.TryGetValue(rid, out var target))
                    {
                        if (op.HasPreview is { } hp) target.HasPreview = hp;
                        if (op.PreviewVersionId is { } pvid) target.PreviewVersionId = pvid;
                    }
                    break;
                case HistoryPatchOpKinds.SetResourceRevision when op.ResourceRevision is { } rev:
                    state.ResourceRevision = rev;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported history patch operation '{op.Op}'.");
            }
        }

        if (clips is not null) state.Timeline.Clips = clips.ToArray();
        if (tracks is not null) state.Timeline.SoundTracks = tracks.ToArray();
        if (assets is not null) state.Assets = assets.Values.ToList();
        if (resources is not null) state.Resources = resources.Values.ToList();
    }

    internal static List<Guid> CollectResourceRefs(IEnumerable<HistoryPatchOp> forward, IEnumerable<HistoryPatchOp>? beforeValues)
        => forward.Concat(beforeValues ?? [])
            .SelectMany(op => new[] { op.Resource?.VersionId ?? Guid.Empty, op.Resource?.PreviewVersionId ?? Guid.Empty, op.PreviewVersionId ?? Guid.Empty })
            .Where(v => v != Guid.Empty)
            .Distinct()
            .ToList();

    private static bool TryAddClipOps(List<HistoryPatchOp> forward, List<HistoryPatchOp> beforeValues, ClipDraftDTO before,
        ClipDraftDTO after, JsonSerializerOptions options, out bool canRollback)
    {
        var forwardOps = new List<HistoryPatchOp>();
        var reverseOps = new List<HistoryPatchOp>();
        BuildClipOps(before, after, forwardOps, reverseOps, options);
        if (!VerifyForwardClipOps(before, after, forwardOps, options))
        {
            canRollback = false;
            return false;
        }
        canRollback = VerifyReverseClipOps(before, after, reverseOps, options);
        forward.AddRange(forwardOps);
        if (canRollback)
            beforeValues.AddRange(reverseOps);
        return true;
    }

    private static void BuildClipOps(ClipDraftDTO before, ClipDraftDTO after, List<HistoryPatchOp> forward,
        List<HistoryPatchOp> reverse, JsonSerializerOptions options)
    {
        var clipId = after.Id;
        if (!string.Equals(before.Name, after.Name, StringComparison.Ordinal))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.RenameClip, ClipId = clipId, Name = after.Name });
            reverse.Add(new() { Op = HistoryPatchOpKinds.RenameClip, ClipId = clipId, Name = before.Name });
        }

        if (before.StartFrame != after.StartFrame
            || before.Duration != after.Duration
            || before.RelativeStartFrame != after.RelativeStartFrame
            || before.LayerIndex != after.LayerIndex
            || before.SubLayerIndex != after.SubLayerIndex)
        {
            var f = new HistoryPatchOp { Op = HistoryPatchOpKinds.ClipTiming, ClipId = clipId };
            var r = new HistoryPatchOp { Op = HistoryPatchOpKinds.ClipTiming, ClipId = clipId };
            if (before.StartFrame != after.StartFrame) { f.StartFrame = after.StartFrame; r.StartFrame = before.StartFrame; }
            if (before.Duration != after.Duration) { f.DurationFrames = after.Duration; r.DurationFrames = before.Duration; }
            if (before.RelativeStartFrame != after.RelativeStartFrame) { f.SourceStartFrame = after.RelativeStartFrame; r.SourceStartFrame = before.RelativeStartFrame; }
            if (before.LayerIndex != after.LayerIndex) { f.TrackId = after.LayerIndex; r.TrackId = before.LayerIndex; }
            if (before.SubLayerIndex != after.SubLayerIndex) { f.SubLayerIndex = after.SubLayerIndex; r.SubLayerIndex = before.SubLayerIndex; }
            forward.Add(f);
            reverse.Add(r);
        }

        if (before.StartingX != after.StartingX
            || before.StartingY != after.StartingY
            || before.TargetX != after.TargetX
            || before.TargetY != after.TargetY
            || before.TargetWidth != after.TargetWidth
            || before.TargetHeight != after.TargetHeight
            || before.Rotation != after.Rotation
            || before.Opacity != after.Opacity)
        {
            var f = new HistoryPatchOp { Op = HistoryPatchOpKinds.ClipGeometry, ClipId = clipId };
            var r = new HistoryPatchOp { Op = HistoryPatchOpKinds.ClipGeometry, ClipId = clipId };
            if (before.StartingX != after.StartingX) { f.StartingX = after.StartingX; r.StartingX = before.StartingX; }
            if (before.StartingY != after.StartingY) { f.StartingY = after.StartingY; r.StartingY = before.StartingY; }
            if (before.TargetX != after.TargetX) { f.XPixels = after.TargetX; r.XPixels = before.TargetX; }
            if (before.TargetY != after.TargetY) { f.YPixels = after.TargetY; r.YPixels = before.TargetY; }
            if (before.TargetWidth != after.TargetWidth) { f.WidthPixels = after.TargetWidth; r.WidthPixels = before.TargetWidth; }
            if (before.TargetHeight != after.TargetHeight) { f.HeightPixels = after.TargetHeight; r.HeightPixels = before.TargetHeight; }
            if (before.Rotation != after.Rotation) { f.Rotation = after.Rotation; r.Rotation = before.Rotation; }
            if (before.Opacity != after.Opacity) { f.Opacity = after.Opacity; r.Opacity = before.Opacity; }
            forward.Add(f);
            reverse.Add(r);
        }
        if (!string.Equals(before.FilePath, after.FilePath, StringComparison.Ordinal))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetClipFilePath, ClipId = clipId, FilePath = after.FilePath });
            reverse.Add(new() { Op = HistoryPatchOpKinds.SetClipFilePath, ClipId = clipId, FilePath = before.FilePath });
        }
        if (!string.Equals(before.BindedSoundTrack, after.BindedSoundTrack, StringComparison.Ordinal))
        {
            forward.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipBindedSoundTrack,
                ClipId = clipId,
                BindedSoundTrack = after.BindedSoundTrack,
                Removed = after.BindedSoundTrack is null ? true : null
            });
            reverse.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipBindedSoundTrack,
                ClipId = clipId,
                BindedSoundTrack = before.BindedSoundTrack,
                Removed = before.BindedSoundTrack is null ? true : null
            });
        }

        BuildClipMetadataOps(clipId, before.MetaData, after.MetaData, forward, reverse, options);
        BuildEffectProviderOps(clipId, before.EffectProviders, after.EffectProviders, forward, reverse, options);
    }

    private static void BuildClipMetadataOps(Guid clipId, Dictionary<string, object>? before,
        Dictionary<string, object>? after, List<HistoryPatchOp> forward, List<HistoryPatchOp> reverse,
        JsonSerializerOptions options)
    {
        var beforeMap = ClipInitializationMetadata.ForPersistence(before) ?? new();
        var afterMap = ClipInitializationMetadata.ForPersistence(after) ?? new();
        if (beforeMap.Count == 0 && afterMap.Count == 0) return;

        var keys = new HashSet<string>(beforeMap.Keys, StringComparer.Ordinal);
        foreach (string key in afterMap.Keys) keys.Add(key);
        keys.Remove(ClipDraftDTO.ProjectFrameRateMetaKey);
        keys.Remove(ClipDraftDTO.FrameSemanticVersionMetaKey);

        foreach (string key in keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            bool hasBefore = beforeMap.TryGetValue(key, out var beforeValue);
            bool hasAfter = afterMap.TryGetValue(key, out var afterValue);
            if (hasBefore && hasAfter && ObjectJsonEquals(beforeValue, afterValue, options)) continue;
            forward.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipMetadata,
                ClipId = clipId,
                FieldId = key,
                Value = hasAfter ? ToElement(afterValue, options) : null,
                Removed = hasAfter ? null : true
            });
            reverse.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipMetadata,
                ClipId = clipId,
                FieldId = key,
                Value = hasBefore ? ToElement(beforeValue, options) : null,
                Removed = hasBefore ? null : true
            });
        }
    }

    private static void BuildEffectProviderOps(Guid clipId, EffectProviderJSONStructure[]? before,
        EffectProviderJSONStructure[]? after, List<HistoryPatchOp> forward, List<HistoryPatchOp> reverse,
        JsonSerializerOptions options)
    {
        var beforeList = before ?? [];
        var afterList = after ?? [];
        if (beforeList.Length == 0 && afterList.Length == 0) return;
        var beforeById = beforeList.ToDictionary(p => p.Id);
        var afterById = afterList.ToDictionary(p => p.Id);
        var workingOrder = beforeList.Select(p => p.Id).ToList();

        // Emit removals from highest index to lowest so reverse-order rollback re-inserts from lowest to highest.
        for (int i = beforeList.Length - 1; i >= 0; i--)
        {
            var provider = beforeList[i];
            if (afterById.ContainsKey(provider.Id)) continue;
            forward.Add(new() { Op = HistoryPatchOpKinds.RemoveClipEffectProvider, ClipId = clipId, ProviderId = provider.Id, ProviderIndex = i });
            reverse.Add(new() { Op = HistoryPatchOpKinds.AddClipEffectProvider, ClipId = clipId, Provider = Clone(provider, options), ProviderIndex = i });
            workingOrder.Remove(provider.Id);
        }
        for (int i = 0; i < afterList.Length; i++)
        {
            var provider = afterList[i];
            if (!beforeById.TryGetValue(provider.Id, out var prev))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.AddClipEffectProvider, ClipId = clipId, Provider = Clone(provider, options), ProviderIndex = i });
                reverse.Add(new() { Op = HistoryPatchOpKinds.RemoveClipEffectProvider, ClipId = clipId, ProviderId = provider.Id, ProviderIndex = i });
                workingOrder.Insert(Math.Clamp(i, 0, workingOrder.Count), provider.Id);
                continue;
            }
            BuildEffectProviderUpdateOps(clipId, prev, provider, forward, reverse, options);
        }

        var afterOrder = afterList.Select(p => p.Id).ToArray();
        if (!workingOrder.SequenceEqual(afterOrder))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.ReorderClipEffectProviders, ClipId = clipId, ProviderOrder = afterOrder });
            reverse.Add(new() { Op = HistoryPatchOpKinds.ReorderClipEffectProviders, ClipId = clipId, ProviderOrder = workingOrder.ToArray() });
        }
    }

    private static void BuildEffectProviderUpdateOps(Guid clipId, EffectProviderJSONStructure before,
        EffectProviderJSONStructure after, List<HistoryPatchOp> forward, List<HistoryPatchOp> reverse,
        JsonSerializerOptions options)
    {
        bool unsupported = !string.Equals(before.TypeName, after.TypeName, StringComparison.Ordinal)
            || !string.Equals(before.FromPlugin, after.FromPlugin, StringComparison.Ordinal)
            || before.Stage != after.Stage
            || !JsonEquals(before.MetaData, after.MetaData, options);
        if (unsupported)
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.UpsertClipEffectProvider, ClipId = clipId, ProviderId = after.Id, Provider = Clone(after, options) });
            reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertClipEffectProvider, ClipId = clipId, ProviderId = before.Id, Provider = Clone(before, options) });
            return;
        }
        if (before.Enabled != after.Enabled)
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetClipEffectProviderEnabled, ClipId = clipId, ProviderId = after.Id, Enabled = after.Enabled });
            reverse.Add(new() { Op = HistoryPatchOpKinds.SetClipEffectProviderEnabled, ClipId = clipId, ProviderId = before.Id, Enabled = before.Enabled });
        }
        if (!string.Equals(before.Name, after.Name, StringComparison.Ordinal))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetClipEffectProviderName, ClipId = clipId, ProviderId = after.Id, Name = after.Name });
            reverse.Add(new() { Op = HistoryPatchOpKinds.SetClipEffectProviderName, ClipId = clipId, ProviderId = before.Id, Name = before.Name });
        }

        var beforeAnchors = before.AnchorsBindingState ?? new();
        var afterAnchors = after.AnchorsBindingState ?? new();
        var anchorKeys = new HashSet<string>(beforeAnchors.Keys, StringComparer.Ordinal);
        foreach (string key in afterAnchors.Keys) anchorKeys.Add(key);
        foreach (string key in anchorKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            bool hasBefore = beforeAnchors.TryGetValue(key, out var beforeValue);
            bool hasAfter = afterAnchors.TryGetValue(key, out var afterValue);
            if (hasBefore && hasAfter && string.Equals(beforeValue, afterValue, StringComparison.Ordinal)) continue;
            if (string.Equals(key, EffectProviderAnchorExtensions.InputKey, StringComparison.Ordinal) && hasBefore && hasAfter)
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.SetClipEffectInputAnchor, ClipId = clipId, ProviderId = after.Id, SourceId = afterValue });
                reverse.Add(new() { Op = HistoryPatchOpKinds.SetClipEffectInputAnchor, ClipId = clipId, ProviderId = before.Id, SourceId = beforeValue });
                continue;
            }
            forward.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipEffectAnchor, ClipId = clipId, ProviderId = after.Id, FieldId = key,
                SourceId = hasAfter ? afterValue : null, Removed = hasAfter ? null : true
            });
            reverse.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipEffectAnchor, ClipId = clipId, ProviderId = before.Id, FieldId = key,
                SourceId = hasBefore ? beforeValue : null, Removed = hasBefore ? null : true
            });
        }

        var beforeFields = before.StaticFields ?? new();
        var afterFields = after.StaticFields ?? new();
        var fieldKeys = new HashSet<string>(beforeFields.Keys, StringComparer.Ordinal);
        foreach (string key in afterFields.Keys) fieldKeys.Add(key);
        foreach (string key in fieldKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            bool hasBefore = beforeFields.TryGetValue(key, out var beforeValue);
            bool hasAfter = afterFields.TryGetValue(key, out var afterValue);
            if (hasBefore && hasAfter && ObjectJsonEquals(beforeValue, afterValue, options)) continue;
            forward.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipEffectFieldValue, ClipId = clipId, ProviderId = after.Id, FieldId = key,
                Value = hasAfter ? ToElement(afterValue, options) : null, Removed = hasAfter ? null : true
            });
            reverse.Add(new()
            {
                Op = HistoryPatchOpKinds.SetClipEffectFieldValue, ClipId = clipId, ProviderId = before.Id, FieldId = key,
                Value = hasBefore ? ToElement(beforeValue, options) : null, Removed = hasBefore ? null : true
            });
        }
    }

    private static bool VerifyForwardClipOps(ClipDraftDTO before, ClipDraftDTO after, List<HistoryPatchOp> forward,
        JsonSerializerOptions options)
    {
        var forwardState = Clone(before, options);
        foreach (var op in forward)
            if (!TryApplyClipOp(forwardState, op, options)) return false;
        return ClipJsonEquals(forwardState, after, options);
    }

    private static bool VerifyReverseClipOps(ClipDraftDTO before, ClipDraftDTO after, List<HistoryPatchOp> reverse,
        JsonSerializerOptions options)
    {
        var reverseState = Clone(after, options);
        for (int i = reverse.Count - 1; i >= 0; i--)
            if (!TryApplyClipOp(reverseState, reverse[i], options)) return false;
        return ClipJsonEquals(reverseState, before, options);
    }

    private static bool TryApplyClipOp(ClipDraftDTO clip, HistoryPatchOp op, JsonSerializerOptions options)
    {
        switch (op.Op)
        {
            case HistoryPatchOpKinds.ClipTiming:
                if (op.TrackId is { } timingTrackId) clip.LayerIndex = timingTrackId;
                if (op.SubLayerIndex is { } timingSubLayer) clip.SubLayerIndex = timingSubLayer;
                if (op.StartFrame is { } timingStart) clip.StartFrame = timingStart;
                if (op.DurationFrames is { } timingDuration) clip.Duration = timingDuration;
                if (op.SourceStartFrame is { } timingSourceStart) clip.RelativeStartFrame = timingSourceStart;
                return true;
            case HistoryPatchOpKinds.MoveClip:
                if (op.TrackId is { } trackId) clip.LayerIndex = trackId;
                if (op.SubLayerIndex is { } subLayer) clip.SubLayerIndex = subLayer;
                if (op.StartFrame is { } moveStart) clip.StartFrame = moveStart;
                return true;
            case HistoryPatchOpKinds.ResizeClip:
                if (op.StartFrame is { } resizeStart) clip.StartFrame = resizeStart;
                if (op.DurationFrames is { } duration) clip.Duration = duration;
                if (op.SourceStartFrame is { } sourceStart) clip.RelativeStartFrame = sourceStart;
                return true;
            case HistoryPatchOpKinds.ClipGeometry:
                if (op.StartingX is { } startX) clip.StartingX = startX;
                if (op.StartingY is { } startY) clip.StartingY = startY;
                if (op.XPixels is { } geoX) clip.TargetX = geoX;
                if (op.YPixels is { } geoY) clip.TargetY = geoY;
                if (op.WidthPixels is { } geoWidth) clip.TargetWidth = geoWidth;
                if (op.HeightPixels is { } geoHeight) clip.TargetHeight = geoHeight;
                if (op.Rotation is { } geoRotation) clip.Rotation = geoRotation;
                if (op.Opacity is { } geoOpacity) clip.Opacity = geoOpacity;
                return true;
            case HistoryPatchOpKinds.SetClipPosition:
                if (op.XPixels is { } x) clip.TargetX = x;
                if (op.YPixels is { } y) clip.TargetY = y;
                return true;
            case HistoryPatchOpKinds.SetClipSize:
                if (op.WidthPixels is { } width) clip.TargetWidth = width;
                if (op.HeightPixels is { } height) clip.TargetHeight = height;
                return true;
            case HistoryPatchOpKinds.SetClipRotation:
                if (op.Rotation is { } rotation) clip.Rotation = rotation;
                return true;
            case HistoryPatchOpKinds.SetClipOpacity:
                if (op.Opacity is { } opacity) clip.Opacity = opacity;
                return true;
            case HistoryPatchOpKinds.RenameClip:
                clip.Name = op.Name ?? string.Empty;
                return true;
            case HistoryPatchOpKinds.SetClipFilePath:
                clip.FilePath = op.FilePath;
                return true;
            case HistoryPatchOpKinds.SetClipBindedSoundTrack:
                clip.BindedSoundTrack = op.Removed == true ? null! : (op.BindedSoundTrack ?? string.Empty);
                return true;
            case HistoryPatchOpKinds.SetClipMetadata when op.FieldId is { } metaKey:
                clip.MetaData ??= new();
                if (op.Removed == true) clip.MetaData.Remove(metaKey);
                else clip.MetaData[metaKey] = op.Value is { } metaValue ? metaValue.Clone() : JsonNullElement.Clone();
                return true;
            case HistoryPatchOpKinds.AddClipEffectProvider when op.Provider is not null:
            {
                var list = (clip.EffectProviders ?? []).ToList();
                int index = op.ProviderIndex is { } requested ? Math.Clamp(requested, 0, list.Count) : list.Count;
                list.Insert(index, Clone(op.Provider, options));
                clip.EffectProviders = list.ToArray();
                return true;
            }
            case HistoryPatchOpKinds.RemoveClipEffectProvider when op.ProviderId is { } removeId:
            {
                var list = (clip.EffectProviders ?? []).ToList();
                if (list.RemoveAll(p => p.Id == removeId) != 1) return false;
                clip.EffectProviders = list.ToArray();
                return true;
            }
            case HistoryPatchOpKinds.UpsertClipEffectProvider when op.Provider is not null:
            {
                var list = (clip.EffectProviders ?? []).ToList();
                int index = list.FindIndex(p => p.Id == op.Provider.Id);
                var clone = Clone(op.Provider, options);
                if (index >= 0) list[index] = clone;
                else list.Add(clone);
                clip.EffectProviders = list.ToArray();
                return true;
            }
            case HistoryPatchOpKinds.ReorderClipEffectProviders when op.ProviderOrder is { } order:
            {
                var current = clip.EffectProviders ?? [];
                if (current.Length != order.Length) return false;
                var byId = current.ToDictionary(p => p.Id);
                var reordered = new EffectProviderJSONStructure[order.Length];
                var seen = new HashSet<Guid>();
                for (int i = 0; i < order.Length; i++)
                {
                    if (!seen.Add(order[i]) || !byId.TryGetValue(order[i], out var provider))
                        return false;
                    reordered[i] = provider;
                }
                clip.EffectProviders = reordered;
                return true;
            }
            case HistoryPatchOpKinds.SetClipEffectProviderEnabled when op.ProviderId is { } enabledId:
            {
                var provider = FindProvider(clip, enabledId);
                if (provider is null || op.Enabled is not { } enabled) return false;
                provider.Enabled = enabled;
                return true;
            }
            case HistoryPatchOpKinds.SetClipEffectProviderName when op.ProviderId is { } nameId:
            {
                var provider = FindProvider(clip, nameId);
                if (provider is null) return false;
                provider.Name = op.Name ?? string.Empty;
                return true;
            }
            case HistoryPatchOpKinds.SetClipEffectFieldValue when op.ProviderId is { } fieldProviderId && op.FieldId is { } fieldId:
            {
                var provider = FindProvider(clip, fieldProviderId);
                if (provider is null) return false;
                provider.StaticFields ??= new();
                if (op.Removed == true) provider.StaticFields.Remove(fieldId);
                else provider.StaticFields[fieldId] = op.Value is { } value ? value.Clone() : JsonNullElement.Clone();
                return true;
            }
            case HistoryPatchOpKinds.SetClipEffectInputAnchor when op.ProviderId is { } inputProviderId:
            {
                var provider = FindProvider(clip, inputProviderId);
                if (provider is null) return false;
                provider.AnchorsBindingState ??= new();
                provider.AnchorsBindingState[EffectProviderAnchorExtensions.InputKey] = op.SourceId ?? IEffectProvider.NoConnectionGUID.ToString();
                return true;
            }
            case HistoryPatchOpKinds.SetClipEffectAnchor when op.ProviderId is { } anchorProviderId && op.FieldId is { } anchorKey:
            {
                var provider = FindProvider(clip, anchorProviderId);
                if (provider is null) return false;
                provider.AnchorsBindingState ??= new();
                if (op.Removed == true) provider.AnchorsBindingState.Remove(anchorKey);
                else provider.AnchorsBindingState[anchorKey] = op.SourceId ?? string.Empty;
                return true;
            }
            default:
                return false;
        }
    }

    private static EffectProviderJSONStructure? FindProvider(ClipDraftDTO clip, Guid providerId)
        => clip.EffectProviders?.FirstOrDefault(p => p.Id == providerId);

    private static readonly JsonElement JsonNullElement = JsonDocument.Parse("null").RootElement.Clone();

    private static JsonElement ToElement(object? value, JsonSerializerOptions options)
        => JsonSerializer.SerializeToElement(value, options);

    private static bool ObjectJsonEquals(object? left, object? right, JsonSerializerOptions options)
        => JsonNode.DeepEquals(JsonSerializer.SerializeToNode(left, options), JsonSerializer.SerializeToNode(right, options));

    internal static bool ClipJsonEquals(ClipDraftDTO left, ClipDraftDTO right, JsonSerializerOptions options)
    {
        var leftNode = JsonSerializer.SerializeToNode(left, options);
        var rightNode = JsonSerializer.SerializeToNode(right, options);
        NormalizeClipJsonForComparison(leftNode);
        NormalizeClipJsonForComparison(rightNode);
        return JsonNode.DeepEquals(leftNode, rightNode);
    }

    private static void NormalizeClipJsonForComparison(JsonNode? clipNode)
    {
        if (clipNode is not JsonObject clipObj) return;
        clipObj.Remove(ClipDraftDTO.ProjectFrameRateMetaKey);
        clipObj.Remove(ClipDraftDTO.FrameSemanticVersionMetaKey);

        if (clipObj.TryGetPropertyValue(nameof(ClipDraftDTO.EffectProviders), out var providersNode))
        {
            if (providersNode is null || (providersNode is JsonArray arr && arr.Count == 0))
            {
                clipObj.Remove(nameof(ClipDraftDTO.EffectProviders));
            }
            else if (providersNode is JsonArray providersArr)
            {
                foreach (var item in providersArr)
                {
                    if (item is not JsonObject providerObj) continue;
                    RemoveIfNullOrEmptyObject(providerObj, nameof(EffectProviderJSONStructure.StaticFields));
                    RemoveIfNullOrEmptyObject(providerObj, nameof(EffectProviderJSONStructure.AnchorsBindingState));
                    RemoveIfNullOrEmptyObject(providerObj, nameof(EffectProviderJSONStructure.MetaData));
                }
            }
        }
    }

    private static void RemoveIfNullOrEmptyObject(JsonObject obj, string propertyName)
    {
        if (obj.TryGetPropertyValue(propertyName, out var node)
            && (node is null || (node is JsonObject inner && inner.Count == 0)))
        {
            obj.Remove(propertyName);
        }
    }

    internal static bool JsonEquals<T>(T left, T right, JsonSerializerOptions options)
        => JsonNode.DeepEquals(
            JsonSerializer.SerializeToNode(left, options),
            JsonSerializer.SerializeToNode(right, options));

    private static bool ProjectMetadataEquals(HistoryProjectMetadata left, HistoryProjectMetadata right, JsonSerializerOptions options)
    {
        var leftCopy = Clone(left, options);
        var rightCopy = Clone(right, options);
        leftCopy.Settings = HistoryProjectMetadata.CloneSettings(leftCopy.Settings ?? new());
        rightCopy.Settings = HistoryProjectMetadata.CloneSettings(rightCopy.Settings ?? new());
        return JsonEquals(leftCopy, rightCopy, options);
    }

    private static T Clone<T>(T value, JsonSerializerOptions options)
        => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, options), options)!;
}
