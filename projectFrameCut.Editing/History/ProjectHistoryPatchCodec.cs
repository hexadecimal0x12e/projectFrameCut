using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing;

internal static class ProjectHistoryPatchCodec
{
    private const double FullSnapshotSizeRatioThreshold = 0.80;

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

    internal static (List<HistoryPatchOp> Forward, List<HistoryPatchOp> Reverse, bool HasChanges, bool PreferFullSnapshot)
        ComputeDiff(HistoryMaterializedState before, HistoryMaterializedState after)
    {
        var opts = ProjectPersistenceService.Options;
        var forward = new List<HistoryPatchOp>();
        var reverse = new List<HistoryPatchOp>();

        // 1. Project metadata/settings
        if (!JsonEquals(before.Project, after.Project, opts))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetProjectSettings, Project = Clone(after.Project, opts) });
            reverse.Add(new() { Op = HistoryPatchOpKinds.SetProjectSettings, Project = Clone(before.Project, opts) });
        }

        // 2. Clips
        var beforeClips = (before.Timeline.Clips ?? []).ToDictionary(c => c.Id);
        var afterClips = (after.Timeline.Clips ?? []).ToDictionary(c => c.Id);
        foreach (var (id, clip) in afterClips)
        {
            if (!beforeClips.TryGetValue(id, out var prev))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertClip, Clip = Clone(clip, opts) });
                reverse.Add(new() { Op = HistoryPatchOpKinds.RemoveClip, ClipId = id });
            }
            else if (!ClipJsonEquals(prev, clip, opts))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertClip, Clip = Clone(clip, opts) });
                reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertClip, Clip = Clone(prev, opts) });
            }
        }
        foreach (var (id, prev) in beforeClips)
        {
            if (!afterClips.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveClip, ClipId = id });
                reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertClip, Clip = Clone(prev, opts) });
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
                reverse.Add(new() { Op = HistoryPatchOpKinds.RemoveSoundtrack, SoundtrackId = id });
            }
            else if (!JsonEquals(prev, track, opts))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertSoundtrack, Soundtrack = Clone(track, opts) });
                reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertSoundtrack, Soundtrack = Clone(prev, opts) });
            }
        }
        foreach (var (id, prev) in beforeTracks)
        {
            if (!afterTracks.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveSoundtrack, SoundtrackId = id });
                reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertSoundtrack, Soundtrack = Clone(prev, opts) });
            }
        }

        // 4. Muted tracks & durations
        var beforeMuted = (before.Timeline.MutedTracks ?? []).Order().ToArray();
        var afterMuted = (after.Timeline.MutedTracks ?? []).Order().ToArray();
        if (!beforeMuted.SequenceEqual(afterMuted))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetMutedTracks, MutedTracks = afterMuted });
            reverse.Add(new() { Op = HistoryPatchOpKinds.SetMutedTracks, MutedTracks = beforeMuted });
        }

        if (before.Timeline.Duration != after.Timeline.Duration || before.Timeline.AudioDuration != after.Timeline.AudioDuration)
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetDurations, Duration = after.Timeline.Duration, AudioDuration = after.Timeline.AudioDuration });
            reverse.Add(new() { Op = HistoryPatchOpKinds.SetDurations, Duration = before.Timeline.Duration, AudioDuration = before.Timeline.AudioDuration });
        }

        // 5. Assets
        var beforeAssets = (before.Assets ?? []).Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        var afterAssets = (after.Assets ?? []).Where(a => a.AssetId is not null).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        foreach (var (id, asset) in afterAssets)
        {
            if (!beforeAssets.TryGetValue(id, out var prev))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(asset, opts) });
                reverse.Add(new() { Op = HistoryPatchOpKinds.RemoveAsset, AssetId = id });
            }
            else if (!JsonEquals(prev, asset, opts))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(asset, opts) });
                reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(prev, opts) });
            }
        }
        foreach (var (id, prev) in beforeAssets)
        {
            if (!afterAssets.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveAsset, AssetId = id });
                reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertAsset, Asset = Clone(prev, opts) });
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
                reverse.Add(new() { Op = HistoryPatchOpKinds.RemoveResource, ResourceId = id });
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
                    reverse.Add(new() { Op = HistoryPatchOpKinds.SetResourcePreview, ResourceId = id, HasPreview = prev.HasPreview, PreviewVersionId = prev.PreviewVersionId });
                }
                else
                {
                    forward.Add(new() { Op = HistoryPatchOpKinds.UpsertResource, Resource = entry.Clone() });
                    reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertResource, Resource = prev.Clone() });
                }
            }
        }
        foreach (var (id, prev) in beforeRes)
        {
            if (!afterRes.ContainsKey(id))
            {
                forward.Add(new() { Op = HistoryPatchOpKinds.RemoveResource, ResourceId = id });
                reverse.Add(new() { Op = HistoryPatchOpKinds.UpsertResource, Resource = prev.Clone() });
            }
        }

        if (before.ResourceRevision != after.ResourceRevision && (beforeRes.Count > 0 || afterRes.Count > 0))
        {
            forward.Add(new() { Op = HistoryPatchOpKinds.SetResourceRevision, ResourceRevision = after.ResourceRevision });
            reverse.Add(new() { Op = HistoryPatchOpKinds.SetResourceRevision, ResourceRevision = before.ResourceRevision });
        }

        // Reverse order must undo forward operations symmetrically.
        reverse.Reverse();

        bool hasChanges = forward.Count > 0;
        if (!hasChanges) return (forward, reverse, false, false);

        // If the patch payload is nearly as large as a full snapshot, upgrade to a full snapshot.
        var patchBytes = JsonSerializer.SerializeToUtf8Bytes(new { forward, reverse }, opts).LongLength;
        var fullBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            after.Project,
            after.Timeline,
            after.Assets,
            after.Resources
        }, opts).LongLength;
        bool preferFull = fullBytes > 0 && patchBytes >= fullBytes * FullSnapshotSizeRatioThreshold;

        return (forward, reverse, true, preferFull);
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
                    state.Timeline.ProjectSettings = HistoryProjectMetadata.CloneSettings(state.Project.Settings);
                    break;
                case HistoryPatchOpKinds.UpsertClip when op.Clip is not null:
                {
                    EnsureClips();
                    var idx = clips!.FindIndex(c => c.Id == op.Clip.Id);
                    var clone = Clone(op.Clip, opts);
                    if (idx >= 0) clips[idx] = clone;
                    else clips.Add(clone);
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
                case HistoryPatchOpKinds.ReplaceTimeline when op.Timeline is not null:
                    state.Timeline = Clone(op.Timeline, opts);
                    clips = null;
                    tracks = null;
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
            }
        }

        if (clips is not null) state.Timeline.Clips = clips.ToArray();
        if (tracks is not null) state.Timeline.SoundTracks = tracks.ToArray();
        if (assets is not null) state.Assets = assets.Values.ToList();
        if (resources is not null) state.Resources = resources.Values.ToList();
    }

    internal static List<Guid> CollectResourceRefs(IEnumerable<HistoryPatchOp> forward, IEnumerable<HistoryPatchOp> reverse)
        => forward.Concat(reverse)
            .SelectMany(op => new[] { op.Resource?.VersionId ?? Guid.Empty, op.Resource?.PreviewVersionId ?? Guid.Empty, op.PreviewVersionId ?? Guid.Empty })
            .Where(v => v != Guid.Empty)
            .Distinct()
            .ToList();

    internal static bool ClipJsonEquals(ClipDraftDTO left, ClipDraftDTO right, JsonSerializerOptions options)
    {
        var leftNode = JsonSerializer.SerializeToNode(left, options);
        var rightNode = JsonSerializer.SerializeToNode(right, options);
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

    internal static bool JsonEquals<T>(T left, T right, JsonSerializerOptions options)
        => JsonNode.DeepEquals(
            JsonSerializer.SerializeToNode(left, options),
            JsonSerializer.SerializeToNode(right, options));

    private static T Clone<T>(T value, JsonSerializerOptions options)
        => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, options), options)!;
}
