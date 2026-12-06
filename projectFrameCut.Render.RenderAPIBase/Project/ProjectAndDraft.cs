using projectFrameCut.Render;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace projectFrameCut.Render.RenderAPIBase.Project
{
    /// <summary>
    /// Represents the overall structure of a project in JSON format.
    /// </summary>
    public class ProjectJSONStructure
    {
        /// <summary>
        /// Name of the project.
        /// </summary>
        public string? ProjectName { get; set; }

        /// <summary>
        /// A unique id of this project.
        /// DO NOT change after project creates.
        /// </summary>
        /// <remarks>
        /// Use UUID V7 for all new projects; UUID v4 will indicates the project is auto-updated from earlier version.
        /// </remarks>
        public Guid ProjectUniqueId
        {
            get;
            set
            {
                if (field != Guid.Empty) throw new InvalidOperationException("Cannot set ProjectUniqueId after initialization.");
                if (value == Guid.Empty)
                {
                    Logger.Log($"Setting Guid.Empty for ProjectUniqueId of project {ProjectName ?? "(unknown)"}, ignoring.");
                    return;
                }
                field = value;
            }
        }

        /// <summary>
        /// Determine the version of APIBase while the draft is saved.
        /// </summary>
        public int LastOpenAPIBaseVersion { get; set; } = 0;
        /// <summary>
        /// Determine the version of Application while the draft is saved.
        /// </summary>
        public string LastOpenAppVersion { get; set; } = "0.0.0.0";
        /// <summary>
        /// Determine the name of Application while the draft is saved.
        /// </summary>
        public string LastOpenAppName { get; set; } = "Unknown";
        /// <summary>
        /// Determine the Identifier of Application while the draft is saved.
        /// </summary>
        public string LastOpenAppIdentifier { get; set; } = "Unknown";
        /// <summary>
        /// Determine what plugins used in this project.
        /// </summary>
        public List<string> PluginUsed { get; set; } = new List<string>();

        /// <summary>
        /// Plugins carried by this project and loaded only while this project is open.
        /// </summary>
        public List<ProjectPluginReference> ProjectPlugins { get; set; } = new();

        /// <summary>
        /// The relative width of the draft.
        /// </summary>
        public int RelativeWidth { get; set; } = 1920;
        /// <summary>
        /// The relative height of the draft.
        /// </summary>
        public int RelativeHeight { get; set; } = 1080;
        /// <summary>
        /// The target frame rate of the project.
        /// </summary>
        public uint TargetFrameRate { get; set; } = 60;
        /// <summary>
        /// Some project-wide properties defined by user.
        /// </summary>
        public Dictionary<string, string> UserDefinedProperties { get => field ?? new(); set; } //= new();
        /// <summary>
        /// The properties of the draft. Set and write by code only.
        /// </summary>
        public Dictionary<string, string> Properties { get => field ?? new(); set; } //= new();
        /// <summary>
        /// Gets or sets the file system path to the thumbnail image associated with the item.
        /// </summary>
        public string? ThumbPath { get; set; } = null;

        /// <summary>
        /// Get or set the last changed time of the project.
        /// </summary>
        public DateTime? LastChanged { get; set; }
        /// <summary>
        /// Get or set the last known draft snapshot's ID.
        /// </summary>
        public Guid LastSnapshotID { get; set; } = Guid.Empty;
        /// <summary>
        /// Get whether the project was normally exited.
        /// </summary>
        public bool NormallyExited { get; set; } = false;



        /// <summary>
        /// Get a dictionary of linked-list for a mapping between snapshot IDs and their previous/next snapshot IDs. Used in branch/edition management.
        /// </summary>
        [JsonIgnore]
        public Dictionary<Guid, SnapshotIDMappingStructure> SnapshotIDMapping { get; set; } = new();

        public const string SnapshotMappingFileName = "snapshot_mapping.json";

        /// <summary>
        /// Save <see cref="SnapshotIDMapping"/> to a separate JSON file under the project directory.
        /// This keeps the main project.pjfc file from growing too large.
        /// </summary>
        public void SaveSnapshotMapping(string projectDir, System.Text.Json.JsonSerializerOptions? options = null)
        {
            if (SnapshotIDMapping is null || SnapshotIDMapping.Count == 0)
            {
                var path = System.IO.Path.Combine(projectDir, SnapshotMappingFileName);
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
                return;
            }
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(projectDir, SnapshotMappingFileName),
                System.Text.Json.JsonSerializer.Serialize(SnapshotIDMapping, options));
        }

        /// <summary>
        /// Load <see cref="SnapshotIDMapping"/> from a separate JSON file under the project directory.
        /// Auto-migrates old-format files where "Next" was a scalar Guid instead of an array.
        /// </summary>
        public static Dictionary<Guid, SnapshotIDMappingStructure> LoadSnapshotMapping(string projectDir, System.Text.Json.JsonSerializerOptions? options = null)
        {
            var mappingPath = System.IO.Path.Combine(projectDir, SnapshotMappingFileName);
            if (!System.IO.File.Exists(mappingPath))
                return new();

            var json = System.IO.File.ReadAllText(mappingPath);

            // Try new format first (Next is array)
            try
            {
                var result = System.Text.Json.JsonSerializer.Deserialize<Dictionary<Guid, SnapshotIDMappingStructure>>(json, options);
                if (result is not null) return result;
            }
            catch { }

            // Migration: try old format where Next was a scalar Guid
            try
            {
                var oldMapping = System.Text.Json.JsonSerializer.Deserialize<Dictionary<Guid, OldSnapshotIDMappingStructure>>(json, options);
                if (oldMapping is not null)
                {
                    var newMapping = new Dictionary<Guid, SnapshotIDMappingStructure>();
                    foreach (var kv in oldMapping)
                    {
                        var entry = new SnapshotIDMappingStructure { Previous = kv.Value.Previous };
                        if (kv.Value.Next != Guid.Empty)
                            entry.Next.Add(kv.Value.Next);
                        newMapping[kv.Key] = entry;
                    }
                    return newMapping;
                }
            }
            catch { }

            return new();
        }

        /// <summary>Old-format mapping entry used only for migration.</summary>
        private sealed class OldSnapshotIDMappingStructure
        {
            public Guid Previous { get; set; }
            public Guid Next { get; set; }
        }

        /// <summary>
        /// Rebuild <see cref="SnapshotIDMapping"/> from save slot timeline.json files.
        /// Used as a fallback when migrating from older project files that stored the mapping inline.
        /// </summary>
        public static Dictionary<Guid, SnapshotIDMappingStructure> RebuildSnapshotMappingFromSlots(string projectDir, System.Text.Json.JsonSerializerOptions? options = null)
        {
            var mapping = new Dictionary<Guid, SnapshotIDMappingStructure>();
            var slotsDir = System.IO.Path.Combine(projectDir, "saveSlots");
            if (!System.IO.Directory.Exists(slotsDir))
                return mapping;

            foreach (var slotDir in System.IO.Directory.GetDirectories(slotsDir, "slot_*"))
            {
                var timelinePath = System.IO.Path.Combine(slotDir, "timeline.json");
                if (!System.IO.File.Exists(timelinePath))
                    continue;

                try
                {
                    var json = System.IO.File.ReadAllText(timelinePath);
                    var draft = System.Text.Json.JsonSerializer.Deserialize<DraftStructureJSON>(json, options);
                    if (draft is null || draft.SnapshotID == Guid.Empty)
                        continue;

                    mapping.TryAdd(draft.SnapshotID, new SnapshotIDMappingStructure
                    {
                        Previous = draft.PreviousSnapshot
                    });
                }
                catch { }
            }

            // Link Next pointers
            foreach (var kv in mapping)
            {
                if (kv.Value.Previous != Guid.Empty && mapping.TryGetValue(kv.Value.Previous, out var prevEntry) && !prevEntry.Next.Contains(kv.Key))
                {
                    prevEntry.Next.Add(kv.Key);
                }
            }

            return mapping;
        }

        public sealed record SnapshotIDMappingStructure
        {
            public Guid Previous { get; set; }
            public List<Guid> Next { get; set; } = new();

            [JsonIgnore]
            public Guid PrimaryNext => Next?.Count > 0 ? Next[0] : Guid.Empty;
        }
    }

    [Flags]
    public enum ProjectPluginCapability
    {
        None = 0,
        Effects = 1,
        VideoSources = 2,
        Tools = 4,
        Menus = 8,
        Settings = 16,
        PropertyPanels = 32,
        TextStyles = 64,
        VectorHandlers = 128,
    }

    public sealed class ProjectPluginReference
    {
        public string PluginId { get; set; } = string.Empty;
        public string PackagePath { get; set; } = string.Empty;
        public string PackageSha256 { get; set; } = string.Empty;
        public string PublisherCertificateDer { get; set; } = string.Empty;
        public string PublisherCertificateFingerprint { get; set; } = string.Empty;
        public ProjectPluginCapability Capabilities { get; set; }
        public bool Enabled { get; set; } = true;
        public Dictionary<string, string> Configuration { get; set; } = new();
    }


    /// <summary>
    /// Project settings stored with a draft snapshot.
    /// </summary>
    public sealed class ProjectSettingsSnapshot
    {
        public uint FrameRate { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string? CoverPath { get; set; }
        public Dictionary<string, string> Properties { get; set; } = new();
        public Dictionary<string, string> UserDefinedProperties { get; set; } = new();

        public static ProjectSettingsSnapshot Capture(ProjectJSONStructure project) => new()
        {
            FrameRate = project.TargetFrameRate, Width = project.RelativeWidth, Height = project.RelativeHeight,
            CoverPath = project.ThumbPath, Properties = new(project.Properties), UserDefinedProperties = new(project.UserDefinedProperties),
        };

        public void ApplyTo(ProjectJSONStructure project)
        {
            project.TargetFrameRate = FrameRate;
            project.RelativeWidth = Width;
            project.RelativeHeight = Height;
            project.ThumbPath = CoverPath;
            project.Properties = new(Properties);
            project.UserDefinedProperties = new(UserDefinedProperties);
        }
    }

    public class DraftStructureJSON
    {
        public ProjectSettingsSnapshot? ProjectSettings { get; set; }
        /// <summary>
        /// The unique identifier for the draft snapshot. 
        /// </summary>
        public Guid SnapshotID { get; set; } = Guid.Empty;

        /// <summary>
        /// All of the clips in the draft.
        /// </summary>
        public ClipDraftDTO[] Clips { get; set; } = Array.Empty<ClipDraftDTO>();
        /// <summary>
        /// All of the soundtracks in the draft.
        /// </summary>
        public SoundtrackDTO[] SoundTracks { get; set; } = Array.Empty<SoundtrackDTO>();

        public HashSet<uint> MutedTracks { get; set; } = [];

        public bool IsTrackMuted(uint layerIndex) => MutedTracks?.Contains(layerIndex) == true;

        /// <summary>
        /// Get the total duration of the draft in frames.
        /// </summary>
        public uint Duration { get; set; } = 0;
        /// <summary>
        /// Get the total duration of the audios in frames.
        /// </summary>
        public uint AudioDuration { get; set; } = 0;
        /// <summary>
        /// Get when this draft was last saved.
        /// </summary>
        public DateTime SavedAt { get; set; } = DateTime.MinValue;

        /// <summary>
        /// The user's ID which make this change.  Used in history management and undo/redo system.
        /// </summary>
        public Guid ChangedByUser { get; set; } = Guid.Empty;
        /// <summary>
        /// The user's nickname who made the change. Used in history management and undo/redo system.
        /// </summary>
        public string ChangedByUserDisplayName { get; set; } = string.Empty;

        /// <summary>
        /// Indicates why the draft was changed. 
        /// Used in history management and undo/redo system.
        /// </summary>
        public string ChangeReason { get; set; } = string.Empty;
        /// <summary>
        /// Indicates the detailed reason for the draft change.
        /// </summary>
        public string DetailedChangeReason { get; set; } = string.Empty;

        /// <summary>
        /// Indicates the type of operation that caused the draft change. Used in history management and undo/redo system.
        /// </summary>
        public ClipChangeOperatorKind Operator { get; set; } = ClipChangeOperatorKind.User;

        /// <summary>
        /// Indicates the detail name of the operator that caused the draft change. Used in history management and undo/redo system.
        /// </summary>
        public string OperatorDetailName { get; set; } = string.Empty;

        /// <summary>
        /// The unique identifier of the previous draft snapshot. Used in branch/edition management.
        /// </summary>
        public Guid PreviousSnapshot { get; set; } = Guid.Empty;
    }

    /// <summary>
    /// The data structure of a clip. Mostly used in JSON serialization/deserialization.
    /// </summary>
    public class ClipDraftDTO : IJsonOnSerializing
    {
        public const string ProjectFrameRateMetaKey = "__ProjectFrameRate";
        public const string FrameSemanticVersionMetaKey = "__ClipFrameSemanticVersion";
        public const int CurrentFrameSemanticVersion = 2;

        public string FromPlugin { get; set; } = string.Empty;
        public ClipMode ClipType { get; set; } = ClipMode.Special;
        public string TypeName { get; set; } = string.Empty;
        public Guid Id { get; set; } = Guid.Empty;
        public string Name { get; set; } = string.Empty;
        public string BindedSoundTrack { get; set; } = string.Empty;
        public uint LayerIndex { get; set; }
        public uint SubLayerIndex { get; set; }
        public uint StartFrame { get; set; }
        public uint RelativeStartFrame { get; set; }
        public uint Duration { get; set; }
        public float FrameTime { get; set; } // seconds per frame (1 / framerate)
        public float SecondPerFrameRatio { get; set; }
        public string? FilePath { get; set; }
        public long? SourceDuration { get; set; } // in frames, null for infinite length source
        public bool IsInfiniteLength { get; set; }
        public bool ShouldDisplayInUI { get; set; } = true;
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        public EffectAndMixtureJSONStructure[]? Effects { get; set; }
        [Obsolete("Use EffectProviders instead. Keep for auto migration use only.")]
        public EffectBundleJSONStructure[]? EffectBundles { get; set; }
        public EffectProviderJSONStructure[]? EffectProviders { get; set; }

        [JsonExtensionData]
        public Dictionary<string, object>? MetaData { get; set; }

        void IJsonOnSerializing.OnSerializing() => MetaData = ClipInitializationMetadata.ForPersistence(MetaData);

    }

    public class SoundtrackDTO : IJsonOnSerializing
    {
        public string FromPlugin { get; set; } = string.Empty;
        public TrackMode TrackType { get; set; } = TrackMode.SpecialTrack;
        public string TypeName { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? FilePath { get; set; }
        public uint LayerIndex { get; set; }
        public uint SubLayerIndex { get; set; }
        public uint StartFrame { get; set; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public float SecondPerFrameRatio { get; set; }
        public bool ShouldDisplayInUI { get; set; } = true;
        public EffectAndMixtureJSONStructure[]? Effects { get; set; }
        public EffectProviderJSONStructure[]? EffectProviders { get; set; }

        [JsonExtensionData]
        public Dictionary<string, object>? MetaData { get; set; }

        void IJsonOnSerializing.OnSerializing() => MetaData = ClipInitializationMetadata.ForPersistence(MetaData);

    }

    /// <summary>
    /// Represents an asset item in the project. 
    /// </summary>
    [DebuggerDisplay("{Name}: {DurationDisplay}")]
    public sealed record RemoteAssetReference(Guid SourceId, string AssetId);

    public record AssetItem
    {
        public string Name { get; set; } = string.Empty;
        public string? Path { get; set; }
        public bool IsReference { get; set; }
        public string? SourceHash { get; set; }
        /// <summary>
        /// Persistent identifier issued by the client's <c>FilePayloadProvider</c>. When set,
        /// <see cref="Path"/> is the opaque <c>#FilePayload:&lt;id&gt;</c> reference rather than a file path.
        /// </summary>
        public string? FilePayloadId { get; set; }
        public RemoteAssetReference? RemoteSource { get; set; }
        private AssetType assetType = AssetType.Other;
        public AssetType AssetType
        {
            get => assetType == AssetType.Other && ClipType == ClipMode.VectorComponentClip ? AssetType.VectorComposition : assetType;
            set => assetType = value;
        }
        public ClipMode ClipType { get; set; }

        public long? Duration { get; set; }
        public float SecondPerFrame { get; set; } = -1;
        public string? ThumbnailPath { get; set; }
        public string? AssetId { get; set; }
        public DateTime CreatedAt { get; set; }

        public Guid CreatedBy { get; set; }


        public int Width { get; set; }
        public int Height { get; set; }
        public int BitPerPixel { get; set; }

        public ClipMode GetClipMode()
        {
            return AssetType switch
            {
                AssetType.Video => ClipMode.VideoClip,
                AssetType.Image => ClipMode.PhotoClip,
                AssetType.Audio => ClipMode.AudioClip,
                AssetType.VectorComposition => ClipMode.VectorComponentClip,
                AssetType.Subtitle => ClipMode.SubtitleClip,
                _ => ClipType
            };
        }

        public uint GetLengthInFrames(uint targetFps)
        {
            if (isInfiniteLength || AssetType == AssetType.Image) return 0;
            double frames = AssetType switch
            {
                AssetType.Video when targetFps > 0 => Math.Max(1d, Duration!.Value * SecondPerFrame * (double)targetFps),
                AssetType.Audio => Duration!.Value * (double)targetFps,
                _ => Duration!.Value
            };
            return (uint)Math.Clamp(Math.Round(frames, MidpointRounding.AwayFromZero), 0, uint.MaxValue);
        }

        [JsonIgnore]
        public object? Background { get; set; }

        [JsonIgnore]
        public bool isInfiniteLength => Duration == null || Duration <= 0 || SecondPerFrame <= 0;

        [JsonIgnore]
        public string? Icon
        {
            get => AssetType switch
            {
                projectFrameCut.Shared.AssetType.Video => "\ud83d\udcfd\ufe0f", //📽️
                projectFrameCut.Shared.AssetType.Image => "\ud83d\uddbc\ufe0f",//🖼️
                projectFrameCut.Shared.AssetType.Audio => "\ud83c\udfb5",//🎵
                projectFrameCut.Shared.AssetType.Font => "\ud83d\udd24",//🔤
                projectFrameCut.Shared.AssetType.VectorComposition => "◈",
                _ => ClipType switch
                {
                    projectFrameCut.Shared.ClipMode.VideoClip => "\ud83d\udcfd\ufe0f",//📽️
                    projectFrameCut.Shared.ClipMode.PhotoClip => "\ud83d\uddbc\ufe0f",//🖼️
                    projectFrameCut.Shared.ClipMode.AudioClip => "\ud83c\udfb5",//🎵
                    projectFrameCut.Shared.ClipMode.SolidColorClip => "\ud83d\udfe6",//🟦
                    projectFrameCut.Shared.ClipMode.SubtitleClip => "\ud83d\udcad",//💭
                    projectFrameCut.Shared.ClipMode.ExtendClip => "\ud83d\udd0c",//🔌
                    _ => "\u2754" // ❔
                }
            };
        }

        [JsonIgnore]
        public string DurationTimeDisplay
        {
            get => AssetType switch
            {
                AssetType.Video => ToTimeSpanDisplay((Duration ?? 0) * (double)SecondPerFrame),
                AssetType.Audio => ToTimeSpanDisplay(Duration ?? 0),
                _ => string.Empty
            };
        }

        [JsonIgnore]
        public string DurationDisplay
        {
            get => Icon + " " + DurationTimeDisplay;
        }

        private static string ToTimeSpanDisplay(double seconds)
        {
            return TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond)).ToString("hh\\:mm\\:ss");
        }

        public static AssetType GetAssetType(string path)
        {
            var ext = System.IO.Path.GetExtension(path).ToLower();
            if (ext == ".json" && System.IO.File.Exists(path))
            {
                try
                {
                    using var json = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
                    var root = json.RootElement;
                    if (root.ValueKind == System.Text.Json.JsonValueKind.Array && root.GetArrayLength() > 0)
                        root = root[0];
                    if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        (root.TryGetProperty("VectorCanvas.Components", out _) ||
                         (root.TryGetProperty("TypeName", out _) && root.TryGetProperty("Parameters", out _) && root.TryGetProperty("Index", out _))))
                        return AssetType.VectorComposition;
                }
                catch (System.Text.Json.JsonException) { }
            }
            return ext switch
            {
                ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" => AssetType.Video,
                ".mp3" or ".wav" or ".aac" or ".flac" or ".ogg" => AssetType.Audio,
                ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" => AssetType.Image,
                ".svg" or ".pjfcvec" => AssetType.VectorComposition,
                ".srt" or ".vtt" or ".ass" or ".ssa" => AssetType.Subtitle,
                ".ttf" or ".otf" or ".ttc" => AssetType.Font,
                ".pjfcTemplate" => throw new InvalidOperationException("Don't add template here. Go to the template tab."),
                ".pjfc" => throw new InvalidOperationException("Don't add project (bundle) here. Go to the project tab."),
                ".pjfcPlugin" => throw new InvalidOperationException("Don't add plugin bundle here. Go to the extensibility settings."),
                _ => AssetType.Other
            };
        }

        public static string GetAssetTypeDisplayName(AssetType assetType)
        {
            return assetType switch
            {
                AssetType.Video => "Video",
                AssetType.Audio => "Audio",
                AssetType.Image => "Image",
                AssetType.Font => "Font",
                AssetType.VectorComposition => "VectorComposition",
                AssetType.Subtitle => "Subtitle",
                _ => "Other"
            };
        }

        public override int GetHashCode() => Guid.TryParse(AssetId, out var guid) ? guid.GetHashCode() : AssetId?.GetHashCode() ?? base.GetHashCode();
        public override string ToString() => $"{Name}: {DurationDisplay} ({AssetId})";
    }

    public class AssetItemComparer : IEqualityComparer<AssetItem>
    {
        public bool Equals(AssetItem? x, AssetItem? y)
        {
            return x?.AssetId != null && y?.AssetId != null && x.AssetId == y.AssetId;
        }

        public int GetHashCode([DisallowNull] AssetItem obj)
        {
#pragma warning disable CS8602 // already [DisallowNull]
            return obj.GetHashCode();
#pragma warning restore CS8602 // 
        }
    }



}
