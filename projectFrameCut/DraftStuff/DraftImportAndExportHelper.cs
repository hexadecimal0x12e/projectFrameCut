#if !HEADLESS
using projectFrameCut.ApplicationAPIBase.Effect;
#endif

using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;


namespace projectFrameCut.DraftStuff
{
    internal static class DraftImportAndExportHelper
    {
        public static JsonSerializerOptions DraftJSONOption { get; } = new()
        {
            WriteIndented = true,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private const string ProjectDirectoryDesktopIni =
"""
[.ShellClassInfo]
DirectoryClass=projectFrameCut.ProjectDirectory
IconResource=%localappdata%\Packages\projectFrameCut.InstanceSelector_f91nmrsqwpk6y\LocalState\appicon.ico,0
""";
        private const string InternalPlaceEffectName = "__Internal_Place__";
        private const string InternalResizeEffectName = "__Internal_Resize__";
        private const string SolidColorOutputWidthKey = "SolidColorOutputWidth";
        private const string SolidColorOutputHeightKey = "SolidColorOutputHeight";
        private const string SolidColorUseFixedOutputSizeKey = "SolidColorUseFixedOutputSize";

        public static void EnsureProjectDirectoryShellIntegration(string projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath)) return;

            try
            {
                string desktopIniPath = Path.Combine(projectPath, "desktop.ini");
                if (OperatingSystem.IsWindows() && File.Exists(desktopIniPath))
                {
                    File.SetAttributes(
                        desktopIniPath,
                        File.GetAttributes(desktopIniPath) & ~(FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly));
                }
                File.WriteAllText(desktopIniPath, ProjectDirectoryDesktopIni);
                if (OperatingSystem.IsWindows())
                {
                    File.SetAttributes(desktopIniPath, FileAttributes.Hidden | FileAttributes.System);
                    File.SetAttributes(projectPath, File.GetAttributes(projectPath) | FileAttributes.ReadOnly);
                }
            }
            catch (Exception ex)
            {
                Log(ex, $"Update project directory shell integration for {projectPath}");
            }
        }

#if !HEADLESS
        internal static void ApplyTextStyleEffects(ClipElementUI element, ClipDraftDTO dto, int width, int height)
        {
            element.Effects = dto.Effects?.ToDictionary(e => string.IsNullOrWhiteSpace(e.Name) ? Guid.NewGuid().ToString() : e.Name,
                e => PluginManager.CreateEffect(e, width, height)) ?? new();
            element.EffectProviders = EffectBindingHelper.MigrateToEffectProviders(dto.EffectProviders, null, out var diagnostics);
            if (diagnostics.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, diagnostics.Select(d => d.Message)));
            ClipInfoBuilder.EnsureClipArgumentProvider(element, null, dto);
            ClipInfoBuilder.RebuildAllEffects(element);
        }

        private static void InitializeEffects(ClipElementUI element, ClipDraftDTO dto, int relativeWidth, int relativeHeight)
        {
            ClipInitializationFailure.Clear(element.ExtraData);
            try
            {
                if (element.ClipType == ClipMode.TextClip)
                    TextClip.MigrateLegacyTextEntries(element.ExtraData);
                VideoClipRotation.Migrate(dto);
                if (element.ClipType == ClipMode.ExtendClip)
                {
                    using var owner = PluginManager.CreateClip(JsonSerializer.SerializeToElement(dto));
                    element.DeclaredStages = owner.SupportedStages.ToArray();
                }
                element.Rotation = dto.Rotation;
                element.Opacity = dto.Opacity;
                element.Effects = dto.Effects?.ToDictionary(
                    effect => string.IsNullOrWhiteSpace(effect.Name) ? $"Effect-{Guid.NewGuid()}" : effect.Name,
                    effect => PluginManager.CreateEffect(effect, relativeWidth, relativeHeight))
                    ?? new Dictionary<string, IEffect>();
                element.EffectProviders = EffectBindingHelper.MigrateToEffectProviders(dto.EffectProviders, dto.EffectBundles);
                ClipInfoBuilder.RebuildAllEffects(element);
            }
            catch (Exception ex)
            {
                ClipInitializationFailure.Mark(element.ExtraData, "Effect initialization", ex);
                Log(ex, $"Initialize effects for clip {element.DisplayName}; using fallback", nameof(DraftImportAndExportHelper));
            }
        }

        private static void RebuildEffectsForExport(ClipElementUI element)
        {
            if (ClipInitializationFailure.IsMarked(element.ExtraData)) return;

            try
            {
                ClipInfoBuilder.RebuildAllEffects(element);
            }
            catch (Exception ex)
            {
                ClipInitializationFailure.Mark(element.ExtraData, "Effect graph initialization", ex);
                element.ApplyInitializationFailureIndicator();
                Log(ex, $"Rebuild effects for clip {element.DisplayName} during export; preserving fallback state", nameof(DraftImportAndExportHelper));
            }
        }

        [return: NotNullIfNotNull(nameof(page))]
        [return: NotNullIfNotNull(nameof(element))]
        public static ClipDraftDTO ExportClipElementFromDraftPage(projectFrameCut.DraftPage? page, ClipElementUI? element, bool wrapSoundtrackAsClip = true, bool rebuildEffects = true)
        {
            if (page == null || element == null) return null!;

            if (!TryFindElementBorder(page, element, out var border, out var trackIndex))
            {
                throw new KeyNotFoundException($"Cannot find clip element '{element.Id}' in current draft page tracks.");
            }

            if (rebuildEffects) RebuildEffectsForExport(element);

            // Ghost/Shadow check: Guid-based IDs cannot use string prefix matching.
            // These clips are filtered upstream in the calling code.

            return CreateClipDraftDTO(page, border, element, (uint)trackIndex, wrapSoundtrackAsClip);
        }

        public static DraftStructureJSON ExportFromDraftPage(
            projectFrameCut.DraftPage page,
            bool wrapSoundtrackAsClip = false,
            bool includeUiOnlyClips = true,
            bool fixOverlap = false,
            bool rebuildEffects = true)
        {
            if (page == null) throw new ArgumentNullException(nameof(page));

#if DIAGHUB_ENABLE_TRACE_SYSTEM
            using var exportMark = new UserMarkRange("Draft.Export", $"clips={page.Clips.Count}, rebuildEffects={rebuildEffects}");
#endif
            page.SyncGeneratedSoundTracks();

            var clips = new List<ClipDraftDTO>();
            var soundtracks = new List<SoundtrackDTO>();

            var trackKeys = page.Tracks.Keys.OrderBy(k => k).ToArray();
            foreach (var trackKey in trackKeys)
            {
                if (!page.Tracks.TryGetValue(trackKey, out var layout)) continue;

                foreach (var child in layout.Children)
                {
                    if (child is Microsoft.Maui.Controls.Border border)
                    {
                        if (border.BindingContext is not ClipElementUI elem) continue;
                        if (rebuildEffects)
                            RebuildEffectsForExport(elem);

                        // Ghost/Shadow check: Guid-based IDs cannot use string prefix matching.
                        if (!includeUiOnlyClips && elem.ClipType == ClipMode.MarkingClip
                            && !RenderOutputClip.IsRenderOutputMarker(elem.TypeName)) continue;

                        ResolveExportTiming(page, border, elem, out uint startFrame, out uint durationFrames);

                        string name = string.IsNullOrWhiteSpace(elem.DisplayName) ? ExtractLabelText(border) ?? elem.Id.ToString() : elem.DisplayName;

                        if (elem.ClipType == ClipMode.AudioClip)
                        {
                            bool generatedSoundTrack = SoundTrackMetadata.ReadBool(elem.ExtraData, SoundTrackMetadata.GeneratedFromVideoKey);
                            if (elem.ExtraData.ContainsKey(TtsClip.TimbreKey) || elem.ExtraData.ContainsKey(TtsClip.SourceKey) || wrapSoundtrackAsClip && !generatedSoundTrack)
                            {
                                var clipDto = CreateClipDraftDTO(page, border, elem, (uint)trackKey, true);
                                clips.Add(clipDto);
                            }
                            else
                            {
                                var dto = new SoundtrackDTO
                                {
                                    Id = elem.Id.ToString(),
                                    Name = name,
                                    FromPlugin = string.IsNullOrEmpty(elem.FromPlugin) ? InternalPluginBase.InternalPluginBaseID : elem.FromPlugin,
                                    TypeName = string.IsNullOrEmpty(elem.TypeName) ? "NormalTrack" : elem.TypeName,
                                    TrackType = TrackMode.NormalTrack,
                                    LayerIndex = (uint)trackKey,
                                    SubLayerIndex = (uint)Math.Max(0, elem.SubLayerIndex),
                                    StartFrame = startFrame,
                                    RelativeStartFrame = elem.relativeStartFrame,
                                    Duration = durationFrames,
                                    SecondPerFrameRatio = elem.SecondPerFrameRatio,
                                    FilePath = elem.SourcePath,
                                    ShouldDisplayInUI = elem.ShouldDisplayInUI,
                                    Effects = SerializeEffects(elem),
                                    EffectProviders = elem.EffectProviders?.Values.Select(EffectBindingHelper.SerializeProvider).ToArray(),
                                    MetaData = ClipInitializationMetadata.ForPersistence(elem.ExtraData)
                                };
                                soundtracks.Add(dto);
                            }
                        }
                        else
                        {
                            var dto = CreateClipDraftDTO(page, border, elem, (uint)trackKey, false);

                            clips.Add(dto);
                        }
                    }
                }
            }

            long max = 0, audMax = 0;
            foreach (var dto in clips.OfType<ClipDraftDTO>())
            {
                var range = page.Clips.TryGetValue(dto.Id, out var element) ? page.GetClipFrameRange(element)
                    : (Start: dto.StartFrame, Duration: dto.Duration);
                ulong end = (ulong)range.Start + range.Duration;
                if (end > uint.MaxValue)
                {
                    Log($"Ignoring overflowing clip end during draft export: {dto.Id}/{dto.Name}, start={range.Start}, duration={range.Duration}.", "warn");
                    end = (ulong)range.Start + 1;
                }
                if (dto.ClipType == ClipMode.AudioClip)
                {
                    audMax = Math.Max((long)end, audMax);
                }
                else if (!RenderOutputClip.IsRenderOutput(dto))
                {
                    max = Math.Max((long)end, max);
                }
            }

            foreach (var track in soundtracks)
            {
                var range = Guid.TryParse(track.Id, out var id) && page.Clips.TryGetValue(id, out var element)
                    ? page.GetClipFrameRange(element) : (Start: track.StartFrame, Duration: track.Duration);
                ulong end = (ulong)range.Start + range.Duration;
                if (end > uint.MaxValue)
                {
                    Log($"Ignoring overflowing soundtrack end during draft export: {track.Id}/{track.Name}, start={track.StartFrame}, duration={track.Duration}.", "warn");
                    end = (ulong)track.StartFrame + 1;
                }
                audMax = Math.Max((long)end, audMax);
            }

            if (max > uint.MaxValue)
            {
                throw new OverflowException($"Project duration overflow, total frames exceed {uint.MaxValue}.");
            }

            var d = new DraftStructureJSON
            {
                ProjectSettings = ProjectSettingsSnapshot.Capture(page.ProjectInfo),
                Clips = clips.ToArray(),
                SoundTracks = soundtracks.ToArray(),
                MutedTracks = new(page.MutedTracks.Order()),
                Duration = (uint)max,
                SavedAt = DateTime.Now
            };
            d.AudioDuration = (uint)audMax;
            if (fixOverlap)
            {
                try
                {
                    FixSmallOverlaps(d, 3);
                }
                catch (Exception ex)
                {
                    Log(ex, "Fix small overlap");
                }
            }
            return d;
        }

        private static bool TryFindElementBorder(projectFrameCut.DraftPage page, ClipElementUI element, [NotNullWhen(true)] out Microsoft.Maui.Controls.Border? border, out int trackIndex)
        {
            var trackKeys = page.Tracks.Keys.OrderBy(k => k).ToArray();
            foreach (var key in trackKeys)
            {
                if (!page.Tracks.TryGetValue(key, out var layout)) continue;
                foreach (var child in layout.Children)
                {
                    if (child is Microsoft.Maui.Controls.Border currentBorder && ReferenceEquals(currentBorder.BindingContext, element))
                    {
                        border = currentBorder;
                        trackIndex = key;
                        return true;
                    }
                }
            }

            border = null;
            trackIndex = -1;
            return false;
        }

        private static ClipDraftDTO CreateClipDraftDTO(projectFrameCut.DraftPage page, Microsoft.Maui.Controls.Border border, ClipElementUI elem, uint layerIndex, bool wrapSoundtrackAsClip)
        {
            ResolveExportTiming(page, border, elem, out uint startFrame, out uint durationFrames);

            string name = string.IsNullOrWhiteSpace(elem.DisplayName) ? ExtractLabelText(border) ?? elem.Id.ToString() : elem.DisplayName;

            if (elem.ClipType == ClipMode.AudioClip && wrapSoundtrackAsClip)
            {
                var normalizedMeta = NormalizeClipMetaData(elem.ExtraData, page.ProjectInfo.TargetFrameRate);

                return new ClipDraftDTO
                {
                    Id = elem.Id,
                    Name = name,
                    BindedSoundTrack = elem.BindedSoundTrack,
                    FromPlugin = InternalPluginBase.InternalPluginBaseID,
                    TypeName = normalizedMeta.ContainsKey(TtsClip.TimbreKey) || normalizedMeta.ContainsKey(TtsClip.SourceKey) ? nameof(TtsClip)
                        : elem.TypeName == nameof(VirtualSourceAudioClip) ? nameof(VirtualSourceAudioClip)
                        : nameof(SoundTrackToClipWrapper),
                    ClipType = ClipMode.AudioClip,
                    LayerIndex = layerIndex,
                    SubLayerIndex = (uint)Math.Max(0, elem.SubLayerIndex),
                    StartFrame = startFrame,
                    RelativeStartFrame = elem.relativeStartFrame,
                    Duration = durationFrames,
                    FrameTime = elem.sourceSecondPerFrame,
                    FilePath = elem.SourcePath,
                    SourceDuration = elem.maxFrameCount > 0 ? (long?)elem.maxFrameCount : null,
                    IsInfiniteLength = elem.isInfiniteLength,
                    ShouldDisplayInUI = elem.ShouldDisplayInUI,
                    SecondPerFrameRatio = elem.SecondPerFrameRatio,
                    TargetWidth = elem.TargetWidth,
                    TargetHeight = elem.TargetHeight,
                    TargetX = elem.TargetX,
                    TargetY = elem.TargetY,
                    Rotation = elem.Rotation,
                    Opacity = elem.Opacity,
                    StartingX = elem.StartingX,
                    StartingY = elem.StartingY,
                    MetaData = normalizedMeta,
                    Effects = SerializeEffects(elem),
                    EffectProviders = elem.EffectProviders?.Values.Select(EffectBindingHelper.SerializeProvider).ToArray()
                };
            }

            var normalizedMeta2 = NormalizeClipMetaData(elem.ExtraData, page.ProjectInfo.TargetFrameRate);

            // For TextClips without explicit dimensions, compute the text bounds from TextEntries
            int exportTargetWidth = elem.TargetWidth;
            int exportTargetHeight = elem.TargetHeight;
            if (elem.ClipType == ClipMode.TextClip
                && exportTargetWidth <= 0
                && elem.ExtraData is not null
                && elem.ExtraData.TryGetValue("TextEntries", out var rawEntries))
            {
                try
                {
                    IReadOnlyList<TextEntry>? entries = rawEntries as IReadOnlyList<TextEntry>;
                    if (entries is null && rawEntries is JsonElement je)
                        entries = je.Deserialize<IReadOnlyList<TextEntry>>();
                    if (entries is { Count: > 0 })
                    {
                        var bounds = TextServices.MeasureBounds(entries, 1920, 1080);
                        if (bounds.Width > 0 && bounds.Height > 0)
                        {
                            exportTargetWidth = Math.Max(1, (int)Math.Ceiling(bounds.Width));
                            exportTargetHeight = Math.Max(1, (int)Math.Ceiling(bounds.Height));
                        }
                    }
                }
                catch
                {
                    // fall through to use elem.TargetWidth (0 or user-set)
                }
            }

            return new ClipDraftDTO
            {
                Id = elem.Id,
                Name = name,
                BindedSoundTrack = elem.BindedSoundTrack,
                FromPlugin = elem.FromPlugin,
                TypeName = elem.TypeName,
                ClipType = elem.ClipType,
                LayerIndex = layerIndex,
                SubLayerIndex = (uint)Math.Max(0, elem.SubLayerIndex),
                StartFrame = startFrame,
                RelativeStartFrame = elem.relativeStartFrame,
                Duration = durationFrames,
                FrameTime = elem.sourceSecondPerFrame,
                FilePath = elem.SourcePath,
                SourceDuration = elem.maxFrameCount > 0 ? (long?)elem.maxFrameCount : null,
                IsInfiniteLength = elem.isInfiniteLength,
                ShouldDisplayInUI = elem.ShouldDisplayInUI,
                SecondPerFrameRatio = elem.SecondPerFrameRatio,
                TargetWidth = exportTargetWidth,
                TargetHeight = exportTargetHeight,
                TargetX = elem.TargetX,
                TargetY = elem.TargetY,
                Rotation = elem.Rotation,
                Opacity = elem.Opacity,
                StartingX = elem.StartingX,
                StartingY = elem.StartingY,
                MetaData = normalizedMeta2,
                Effects = SerializeEffects(elem),
                EffectBundles = null,
                EffectProviders = elem.EffectProviders?.Values.Select(EffectBindingHelper.SerializeProvider).ToArray()
            };
        }

        private static EffectAndMixtureJSONStructure[]? SerializeEffects(ClipElementUI elem)
        {
            return elem.Effects?.Where(kv => !DynamicEffectBindings.IsGraphEffect(kv.Value)).Select(kv =>
            {
                var effect = kv.Value;
                return new EffectAndMixtureJSONStructure
                {
                    Name = kv.Key,
                    FromPlugin = effect.FromPlugin,
                    TypeName = effect.TypeName,
                    Parameters = effect.Parameters is { Count: > 0 }
                        ? effect.Parameters.Where(p => !DynamicParam.IsDynamicValue(p.Value)).ToDictionary(p => p.Key, p => p.Value)
                        : effect.Parameters,
                    Index = effect.Index,
                    Enabled = effect.Enabled,
                    RelativeHeight = effect.RelativeHeight,
                    RelativeWidth = effect.RelativeWidth,
                    IsContinuousEffect = effect.TypeOfEffect == EffectType.ContinuousEffect,
                    ImplementType = effect.ImplementType,
                    BindedEffectGroupID = effect.BindedEffectProvidingSystemID ?? ""
                };
            }).ToArray();
        }

        private static void ResolveExportTiming(
            projectFrameCut.DraftPage page,
            Microsoft.Maui.Controls.Border border,
            ClipElementUI elem,
            out uint startFrame,
            out uint durationFrames)
        {
            elem.AttachTiming(page);
            startFrame = elem.TimelineStartFrame!.Value;
            durationFrames = elem.lengthInFrame;
        }

#endif

        private static Dictionary<string, object> NormalizeClipMetaData(Dictionary<string, object>? source, uint targetFrameRate)
        {
            int capacity = Math.Max(4, source?.Count ?? 0);
            var normalized = new Dictionary<string, object>(capacity);
            if (source != null)
            {
                foreach (var kv in source)
                {
                    if (kv.Key == "TextEntries")
                    {
                        try { normalized[kv.Key] = JsonSerializer.SerializeToElement(kv.Value); }
                        catch { normalized[kv.Key] = kv.Value; }
                    }
                    else
                    {
                        normalized[kv.Key] = kv.Value;
                    }
                }
            }

            normalized[ClipDraftDTO.ProjectFrameRateMetaKey] = targetFrameRate;
            normalized[ClipDraftDTO.FrameSemanticVersionMetaKey] = ClipDraftDTO.CurrentFrameSemanticVersion;
            ClipInitializationFailure.Clear(normalized);
            return normalized;
        }

        public static IClip[] JSONToIClips(DraftStructureJSON json, bool InitAtLoad = true, IPicture.PicturePixelMode? targetPPB = null,
            IReadOnlyDictionary<string, AssetItem>? projectAssets = null)
        {
            var clips = json.Clips;
            if (clips is null || clips.Length == 0)
            {
                return Array.Empty<IClip>();
            }

            var clipsList = new List<IClip>();

            foreach (var clip in clips)
            {
                if (clip.ClipType == ClipMode.MarkingClip && !RenderOutputClip.IsRenderOutput(clip))
                {
                    continue;
                }

                EmptySourceMigration.MigrateClip(clip);
                var clipJson = JsonSerializer.SerializeToElement(clip);
                ProjectReferenceRuntime.BindPart(clip.MetaData, Environment.CurrentDirectory);
                if (clip.ClipType == ClipMode.ProjectReferenceClip && ProjectReference.Read(clip.MetaData) is { } reference)
                    clip.FilePath = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, reference.SnapshotPath));
                clipJson = JsonSerializer.SerializeToElement(clip);
                var clipInstance = PluginManager.CreateClip(clipJson) ?? throw new NullReferenceException($"PluginManager.CreateClip(clip) failed to create clip for the specific clip.\r\n({JsonSerializer.Serialize(clip, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })})");
                if (clipInstance.FilePath?.StartsWith('$') ?? false)
                {
                    try
                    {
                        var id = clipInstance.FilePath.Substring(1);
                        clipInstance.FilePath = projectAssets is not null && projectAssets.TryGetValue(id, out var asset)
                            ? asset.Path
                            : LocalAssetLibrary.Snapshot.TryGetValue(id, out var globalAsset) ? globalAsset.Path : clipInstance.FilePath;
                    }
                    catch (InvalidOperationException)
                    {
                        //safe to ignore
                    }
                    catch (Exception)
                    {
                        throw;
                    }
                }
                else if (string.IsNullOrEmpty(clipInstance.FilePath) && !string.IsNullOrEmpty(clip.FilePath) && clipInstance.NeedFilePath)
                {
                    try
                    {
                        clipInstance.FilePath = clip.FilePath;
                    }
                    catch (InvalidOperationException)
                    {
                        //safe to ignore
                    }
                    catch (Exception)
                    {
                        throw;
                    }
                }
                try
                {
                    if (InitAtLoad) clipInstance.ReInit(targetPPB ?? throw new NullReferenceException("You must provide a targetPPB."));
                }
                catch (Exception ex)
                {
                    ClipInitializationFailure.Mark(clipInstance, "SourceReading", ex);
                    Log(ex, $"Initialize clip {clipInstance.Name} ({clipInstance.Id}); using fallback", nameof(DraftImportAndExportHelper));
                }
                try
                {
                    // 从 EffectProviders 重建（保留动态绑定），无 provider 时回退静态 Effects。
                    clipInstance.EffectsInstances = EffectHelper.GetClipEffectsInstances(clipInstance);
                }
                catch (Exception ex)
                {
                    ClipInitializationFailure.Mark(clipInstance, "ResolveEffect", ex);
                    Log(ex, $"Initialize clip {clipInstance.Name} ({clipInstance.Id}); using fallback", nameof(DraftImportAndExportHelper));
                }
                if (clipInstance is IVectorContentClip vc && clipInstance.ExtraData.TryGetValue("VectorAntiAliasMode", out var aaObj) && aaObj is string aaStr && !string.IsNullOrEmpty(aaStr))
                {
                    var aaProp = typeof(IVectorContentClip).GetProperty("ClipAntiAliasMode");
                    if (aaProp != null)
                    {
                        var aaType = Nullable.GetUnderlyingType(aaProp.PropertyType) ?? aaProp.PropertyType;
                        if (Enum.TryParse(aaType, aaStr, ignoreCase: true, out var aaMode))
                        {
                            aaProp.SetValue(vc, aaMode);
                        }
                    }
                }
                if (clipInstance is null) throw new NullReferenceException();
                clipsList.Add(clipInstance);

            }
            return clipsList.SelectMany(c => c is ProjectReferenceClip reference ? reference.GetLayers(true) : new[] { c }).ToArray();
        }

        public static ISoundTrack[] JSONToISoundTracks(DraftStructureJSON json, bool InitAtLoad = true,
            IReadOnlyDictionary<string, AssetItem>? projectAssets = null)
        {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
            using var audioMark = new UserMarkRange("Draft.LoadSoundTracks", $"soundtracks={json.SoundTracks?.Length ?? 0}, initialize={InitAtLoad}");
#endif
            var tracks = json.SoundTracks;
            if ((tracks is null || tracks.Length == 0) && !json.Clips.Any(c => c.ClipType == ClipMode.ProjectReferenceClip))
            {
                return Array.Empty<ISoundTrack>();
            }

            var tracksList = new List<ISoundTrack>();

            foreach (var track in tracks ?? [])
            {
                if (json.IsTrackMuted(track.LayerIndex)) continue;
                EmptySourceMigration.MigrateTrack(track);
                ProjectReferenceRuntime.BindPart(track.MetaData, Environment.CurrentDirectory);
                if (ProjectReferencePart.Read(track.MetaData) is not null && !string.IsNullOrWhiteSpace(track.FilePath))
                {
                    if (track.FilePath.StartsWith('$'))
                        track.FilePath = projectAssets is not null && projectAssets.TryGetValue(track.FilePath[1..], out var asset)
                            ? asset.Path
                            : LocalAssetLibrary.Snapshot.TryGetValue(track.FilePath[1..], out var globalAsset) ? globalAsset.Path : track.FilePath;
                    else if (!track.FilePath.StartsWith('#')) track.FilePath = Path.GetFullPath(track.FilePath);
                }
                var trackJson = JsonSerializer.SerializeToElement(track);
                var trackInstance = PluginManager.CreateSoundTrack(trackJson);
                trackInstance.ExtraData = track.MetaData ?? new();
                trackInstance.Ratio = track.SecondPerFrameRatio > 0 ? track.SecondPerFrameRatio : 1f;

                if (trackInstance.ExtraData.TryGetValue("Volume", out var trackVolObj))
                {
                    trackInstance.Volume = trackVolObj switch
                    {
                        double d => (float)d,
                        float f => f,
                        System.Text.Json.JsonElement je when je.TryGetDouble(out var jd) => (float)jd,
                        _ when float.TryParse(trackVolObj?.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var pv) => pv,
                        _ => 1f
                    };
                }

                if (trackInstance.FilePath?.StartsWith('$') ?? false)
                {
                    try
                    {
                        var id = trackInstance.FilePath.Substring(1);
                        trackInstance.FilePath = projectAssets is not null && projectAssets.TryGetValue(id, out var asset)
                            ? asset.Path
                            : LocalAssetLibrary.Snapshot.TryGetValue(id, out var globalAsset) ? globalAsset.Path : trackInstance.FilePath;
                    }
                    catch (InvalidOperationException)
                    {
                        //safe to ignore
                    }
                    catch (Exception)
                    {
                        throw;
                    }
                }
                else if (string.IsNullOrEmpty(trackInstance.FilePath) && !string.IsNullOrEmpty(track.FilePath) && trackInstance.NeedFilePath)
                {
                    try
                    {
                        trackInstance.FilePath = track.FilePath;
                    }
                    catch (InvalidOperationException)
                    {
                        //safe to ignore
                    }
                    catch (Exception)
                    {
                        throw;
                    }
                }

                if (InitAtLoad && SoundTrackMetadata.ReadBool(trackInstance.ExtraData, SoundTrackMetadata.EnabledKey, true)) SoundTrackMetadata.ReInit(trackInstance);
                tracksList.Add(trackInstance);
            }

            foreach (var dto in json.Clips.Where(c => c.ClipType == ClipMode.ProjectReferenceClip && !json.IsTrackMuted(c.LayerIndex)))
            {
                var reference = ProjectReference.Read(dto.MetaData) ?? throw new InvalidDataException("Missing project reference configuration.");
                var node = JsonSerializer.SerializeToNode(dto, DraftJSONOption)!;
                node["FilePath"] = Path.GetFullPath(reference.SnapshotPath);
                var owner = (ProjectReferenceClip)PluginManager.CreateClip(JsonSerializer.SerializeToElement(node, DraftJSONOption));
                try
                {
                    var audio = owner.GetSoundTracks(true);
                    if (audio.Length == 0) owner.Dispose();
                    tracksList.AddRange(audio);
                }
                catch { owner.Dispose(); throw; }
            }
            return tracksList.ToArray();
        }

        public static ConcurrentDictionary<string, AssetItem> ImportAssetsFromJSON(string json)
        {
            var assets = JsonSerializer.Deserialize<IEnumerable<AssetItem>>(json);
            if (assets is null) return new();
            var assetDict = assets.ToDictionary((a) => a.AssetId ?? $"unknown+{Random.Shared.Next()}", (a) => a);
            return new ConcurrentDictionary<string, AssetItem>(assetDict);
        }

        private static bool HasExplicitTargetRect(ClipDraftDTO clip)
            => clip.TargetX != 0 || clip.TargetY != 0 || clip.TargetWidth > 0 || clip.TargetHeight > 0;

        private static bool IsLegacyInternalPlaceEffect(EffectAndMixtureJSONStructure effect)
        {
            if (string.Equals(effect.Name, InternalPlaceEffectName, StringComparison.Ordinal))
            {
                return true;
            }

            return string.IsNullOrWhiteSpace(effect.Name)
                && string.Equals(effect.TypeName, "Place", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLegacyInternalResizeEffect(EffectAndMixtureJSONStructure effect)
        {
            if (string.Equals(effect.Name, InternalResizeEffectName, StringComparison.Ordinal))
            {
                return true;
            }

            return string.IsNullOrWhiteSpace(effect.Name)
                && string.Equals(effect.TypeName, "Resize", StringComparison.OrdinalIgnoreCase);
        }

        private static int ScaleLegacyValue(int value, int sourceRelative, int targetRelative, bool clampPositive)
        {
            int scaled = value;
            if (sourceRelative > 0 && targetRelative > 0 && sourceRelative != targetRelative)
            {
                scaled = (int)Math.Round(value * ((double)targetRelative / sourceRelative), MidpointRounding.AwayFromZero);
            }

            return clampPositive ? Math.Max(1, scaled) : scaled;
        }

        private static bool TryReadInt(object? raw, out int value)
        {
            switch (raw)
            {
                case int i:
                    value = i;
                    return true;
                case long l when l <= int.MaxValue && l >= int.MinValue:
                    value = (int)l;
                    return true;
                case uint ui when ui <= int.MaxValue:
                    value = (int)ui;
                    return true;
                case short s:
                    value = s;
                    return true;
                case ushort us:
                    value = us;
                    return true;
                case double d when d <= int.MaxValue && d >= int.MinValue:
                    value = (int)Math.Round(d, MidpointRounding.AwayFromZero);
                    return true;
                case float f when f <= int.MaxValue && f >= int.MinValue:
                    value = (int)Math.Round(f, MidpointRounding.AwayFromZero);
                    return true;
                case JsonElement je when je.ValueKind == JsonValueKind.Number:
                    if (je.TryGetInt32(out var num))
                    {
                        value = num;
                        return true;
                    }

                    if (je.TryGetDouble(out var dbl) && dbl <= int.MaxValue && dbl >= int.MinValue)
                    {
                        value = (int)Math.Round(dbl, MidpointRounding.AwayFromZero);
                        return true;
                    }
                    break;
                case JsonElement je when je.ValueKind == JsonValueKind.String:
                    if (int.TryParse(je.GetString(), out var strNum))
                    {
                        value = strNum;
                        return true;
                    }
                    break;
            }

            if (int.TryParse(raw?.ToString(), out var parsed))
            {
                value = parsed;
                return true;
            }

            value = 0;
            return false;
        }

        private static bool TryReadEffectParameterInt(EffectAndMixtureJSONStructure effect, string key, out int value)
        {
            value = 0;
            if (effect.Parameters == null || !effect.Parameters.TryGetValue(key, out var raw))
            {
                return false;
            }

            return TryReadInt(raw, out value);
        }

        internal static void MigrateLegacyPlaceResizeToTargetRect(ClipDraftDTO dto, ProjectJSONStructure proj)
        {
            if (dto.Effects == null || dto.Effects.Length == 0)
            {
                return;
            }

            var placeEffect = dto.Effects.FirstOrDefault(IsLegacyInternalPlaceEffect);
            var resizeEffect = dto.Effects.FirstOrDefault(IsLegacyInternalResizeEffect);

            if (placeEffect == null && resizeEffect == null)
            {
                return;
            }

            int projectWidth = Math.Max(1, proj.RelativeWidth);
            int projectHeight = Math.Max(1, proj.RelativeHeight);

            if (!HasExplicitTargetRect(dto))
            {
                if (placeEffect != null)
                {
                    int placeRelativeWidth = placeEffect.RelativeWidth > 0 ? placeEffect.RelativeWidth : projectWidth;
                    int placeRelativeHeight = placeEffect.RelativeHeight > 0 ? placeEffect.RelativeHeight : projectHeight;

                    if (TryReadEffectParameterInt(placeEffect, "StartX", out var startX))
                    {
                        dto.TargetX = ScaleLegacyValue(startX, placeRelativeWidth, projectWidth, false);
                    }

                    if (TryReadEffectParameterInt(placeEffect, "StartY", out var startY))
                    {
                        dto.TargetY = ScaleLegacyValue(startY, placeRelativeHeight, projectHeight, false);
                    }
                }

                if (resizeEffect != null)
                {
                    int resizeRelativeWidth = resizeEffect.RelativeWidth > 0 ? resizeEffect.RelativeWidth : projectWidth;
                    int resizeRelativeHeight = resizeEffect.RelativeHeight > 0 ? resizeEffect.RelativeHeight : projectHeight;

                    if (TryReadEffectParameterInt(resizeEffect, "Width", out var width))
                    {
                        dto.TargetWidth = ScaleLegacyValue(width, resizeRelativeWidth, projectWidth, true);
                    }

                    if (TryReadEffectParameterInt(resizeEffect, "Height", out var height))
                    {
                        dto.TargetHeight = ScaleLegacyValue(height, resizeRelativeHeight, projectHeight, true);
                    }
                }
            }

            dto.Effects = dto.Effects
                .Where(e => !IsLegacyInternalPlaceEffect(e) && !IsLegacyInternalResizeEffect(e))
                .ToArray();

            if (dto.Effects.Length == 0)
            {
                dto.Effects = null;
            }

            if (dto.ClipType == ClipMode.SolidColorClip && (dto.TargetWidth > 0 || dto.TargetHeight > 0))
            {
                dto.MetaData ??= new Dictionary<string, object>();
                if (dto.TargetWidth > 0) dto.MetaData[SolidColorOutputWidthKey] = dto.TargetWidth;
                if (dto.TargetHeight > 0) dto.MetaData[SolidColorOutputHeightKey] = dto.TargetHeight;
                dto.MetaData[SolidColorUseFixedOutputSizeKey] = true;
            }
        }

#if !HEADLESS
        public static (ConcurrentDictionary<Guid, ClipElementUI>, int) ImportFromJSON(DraftStructureJSON draft, ProjectJSONStructure proj)
            => ImportFromJsonCoreAsync(draft, proj, yieldToDispatcher: false, CancellationToken.None).GetAwaiter().GetResult();

        internal static Task<(ConcurrentDictionary<Guid, ClipElementUI>, int)> ImportFromJSONAsync(
            DraftStructureJSON draft, ProjectJSONStructure proj, CancellationToken cancellationToken)
            => ImportFromJsonCoreAsync(draft, proj, yieldToDispatcher: true, cancellationToken);

        private static async Task<(ConcurrentDictionary<Guid, ClipElementUI>, int)> ImportFromJsonCoreAsync(
            DraftStructureJSON draft, ProjectJSONStructure proj, bool yieldToDispatcher, CancellationToken cancellationToken)
        {
            if (draft == null) throw new ArgumentNullException(nameof(draft));

            int processed = 0;
            var dtos = new List<ClipDraftDTO>();
            foreach (var obj in draft.Clips ?? Array.Empty<object>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (obj)
                {
                    case JsonElement je:
                        try
                        {
                            var dto = je.Deserialize<ClipDraftDTO>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            if (dto != null) dtos.Add(dto);
                        }
                        catch { }
                        break;
                    case ClipDraftDTO dto:
                        dtos.Add(dto);
                        break;
                }
                if (yieldToDispatcher && ++processed % 16 == 0) await Task.Delay(1, cancellationToken);
            }

            foreach (var dto in dtos)
            {
                cancellationToken.ThrowIfCancellationRequested();
                MigrateLegacyPlaceResizeToTargetRect(dto, proj);
                EmptySourceMigration.MigrateClip(dto, proj);
                if (yieldToDispatcher && ++processed % 16 == 0) await Task.Delay(1, cancellationToken);
            }

            int trackCount = dtos.Count == 0 ? 1 : (int)(dtos.Max(d => (int)d.LayerIndex) + 1);

            var clipsDict = new ConcurrentDictionary<Guid, ClipElementUI>();

            foreach (var dto in dtos.OrderBy(d => d.LayerIndex).ThenBy(d => d.StartFrame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                double startPx = dto.StartFrame;
                double widthPx = Math.Max(1, (double)dto.Duration);

                uint maxFrames = dto.SourceDuration is null ? dto.Duration : (uint)Math.Max(dto.SourceDuration.Value, dto.Duration);

                var element = ClipElementUI.CreateClip(
                    startX: startPx,
                    width: widthPx,
                    trackIndex: (int)dto.LayerIndex,
                    id: dto.Id == Guid.Empty ? null : dto.Id,
                    labelText: string.IsNullOrWhiteSpace(dto.Name) ? null : dto.Name,
                    background: ClipElementUI.DetermineAssetColor(dto.ClipType),
                    prototype: null,
                    relativeStart: dto.RelativeStartFrame,
                    maxFrames: maxFrames
                );

                element.DisplayName = string.IsNullOrWhiteSpace(dto.Name) ? element.Id.ToString() : dto.Name;
                element.origTrack = (int)dto.LayerIndex;
                element.origLength = widthPx;
                element.origX = startPx;
                element.TimelineStartFrame = dto.StartFrame;
                element.lengthInFrame = Math.Max(1u, dto.Duration);
                element.SubLayerIndex = (int)dto.SubLayerIndex;
                element.relativeStartFrame = dto.RelativeStartFrame;
                element.maxFrameCount = maxFrames;
                element.isInfiniteLength = dto.IsInfiniteLength;
                element.ShouldDisplayInUI = dto.ShouldDisplayInUI;
                element.Clip.IsVisible = dto.ShouldDisplayInUI;
                element.SourcePath = dto.FilePath ?? (dto.MetaData?.TryGetValue("FilePath", out var filePath) == true ? filePath?.ToString() : null);
                element.BindedSoundTrack = dto.BindedSoundTrack;
                element.ClipType = dto.ClipType;
                element.ExtraData = dto.MetaData ?? new();
                element.sourceSecondPerFrame = dto.FrameTime;
                element.TargetWidth = dto.TargetWidth;
                element.TargetHeight = dto.TargetHeight;
                element.TargetX = dto.TargetX;
                element.TargetY = dto.TargetY;
                element.StartingX = dto.StartingX;
                element.StartingY = dto.StartingY;
                element.TypeName = dto.TypeName;
                if (dto.ClipType == ClipMode.AudioClip && dto.TypeName == nameof(TtsClip)
                    && !element.ExtraData.ContainsKey(TtsClip.TimbreKey))
                    element.ExtraData.TryAdd(TtsClip.SourceKey, TtsClip.DefaultSource);
                element.FromPlugin = dto.FromPlugin;
                InitializeEffects(element, dto, proj.RelativeWidth, proj.RelativeHeight);
                element.ApplySpeedRatio();
                element.ApplyInitializationFailureIndicator();

                if (element.ClipType == ClipMode.TransformClip
                    || element.ClipType == ClipMode.MarkingClip && !RenderOutputClip.IsRenderOutputMarker(element.TypeName))
                {
                    element.LeftHandle.IsVisible = false;
                    element.RightHandle.IsVisible = false;
                    element.LeftHandle.GestureRecognizers.Clear();
                    element.RightHandle.GestureRecognizers.Clear();
                }

                clipsDict.AddOrUpdate(element.Id, element, (_, _) => element);
                if (yieldToDispatcher && ++processed % 16 == 0) await Task.Delay(1, cancellationToken);
            }

            // Import SoundTracks
            var soundtrackDtos = new List<SoundtrackDTO>();
            foreach (var obj in draft.SoundTracks ?? Array.Empty<object>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (obj)
                {
                    case JsonElement je:
                        try
                        {
                            var dto = je.Deserialize<SoundtrackDTO>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            if (dto != null) soundtrackDtos.Add(dto);
                        }
                        catch { }
                        break;
                    case SoundtrackDTO dto:
                        soundtrackDtos.Add(dto);
                        break;
                }
                if (yieldToDispatcher && ++processed % 16 == 0) await Task.Delay(1, cancellationToken);
            }

            // Update trackCount to include soundtrack layers
            if (soundtrackDtos.Count > 0)
            {
                trackCount = Math.Max(trackCount, (int)(soundtrackDtos.Max(d => (int)d.LayerIndex) + 1));
            }

            foreach (var dto in soundtrackDtos.OrderBy(d => d.LayerIndex).ThenBy(d => d.StartFrame))
            {
                cancellationToken.ThrowIfCancellationRequested();
                EmptySourceMigration.MigrateTrack(dto);
                double startPx = dto.StartFrame;
                double widthPx = Math.Max(1, (double)dto.Duration);

                var element = ClipElementUI.CreateClip(
                    startX: startPx,
                    width: widthPx,
                    trackIndex: (int)dto.LayerIndex,
                    id: Guid.TryParse(dto.Id, out var soundId) ? soundId : null,
                    labelText: string.IsNullOrWhiteSpace(dto.Name) ? null : dto.Name,
                    background: ClipElementUI.DetermineAssetColor(ClipMode.AudioClip),
                    prototype: null,
                    relativeStart: dto.RelativeStartFrame,
                    maxFrames: dto.Duration
                );

                element.DisplayName = string.IsNullOrWhiteSpace(dto.Name) ? element.Id.ToString() : dto.Name;
                element.origTrack = (int)dto.LayerIndex;
                element.origLength = widthPx;
                element.origX = startPx;
                element.TimelineStartFrame = dto.StartFrame;
                element.lengthInFrame = Math.Max(1u, dto.Duration);
                element.relativeStartFrame = dto.RelativeStartFrame;
                element.SubLayerIndex = (int)dto.SubLayerIndex;
                element.maxFrameCount = ProjectReferencePart.Read(dto.MetaData) is null ? dto.Duration : checked(dto.RelativeStartFrame + dto.Duration);
                element.isInfiniteLength = false;
                element.SourcePath = dto.FilePath ?? (dto.MetaData?.TryGetValue("FilePath", out var filePath) == true ? filePath?.ToString() : null);
                element.ClipType = ClipMode.AudioClip;
                element.ExtraData = dto.MetaData ?? new();
                element.ShouldDisplayInUI = dto.ShouldDisplayInUI;
                element.Clip.IsVisible = dto.ShouldDisplayInUI;
                element.sourceSecondPerFrame = 1f / proj.TargetFrameRate;
                //element.SecondPerFrameRatio = dto.SecondPerFrameRatio;
                element.TypeName = dto.TypeName;
                element.FromPlugin = dto.FromPlugin;
                InitializeEffects(element, new ClipDraftDTO { Effects = dto.Effects, EffectProviders = dto.EffectProviders }, proj.RelativeWidth, proj.RelativeHeight);
                element.ApplySpeedRatio();

                clipsDict.AddOrUpdate(element.Id, element, (_, _) => element);
                if (yieldToDispatcher && ++processed % 16 == 0) await Task.Delay(1, cancellationToken);
            }

            return (clipsDict, trackCount);
        }

#endif

        public static void FixSmallOverlaps(DraftStructureJSON draft, uint thresholdFrames = 3)
        {
            ArgumentNullException.ThrowIfNull(draft, nameof(draft));

            var dtos = new List<ClipDraftDTO>();
            foreach (var obj in draft.Clips ?? Array.Empty<object>())
            {
                switch (obj)
                {
                    case JsonElement je:
                        try
                        {
                            var dto = je.Deserialize<ClipDraftDTO>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            if (dto != null) dtos.Add(dto);
                        }
                        catch { }
                        break;
                    case ClipDraftDTO dto:
                        dtos.Add(dto);
                        break;
                }
            }

            var grouped = dtos.Where(d => !RenderOutputClip.IsRenderOutput(d)).GroupBy(d => d.LayerIndex);
            foreach (var g in grouped)
            {
                var list = g.OrderBy(d => d.StartFrame).ToList();
                for (int i = 0; i < list.Count - 1; i++)
                {
                    var cur = list[i];
                    var next = list[i + 1];
                    ulong curEnd = (ulong)cur.StartFrame + cur.Duration;
                    if (curEnd > uint.MaxValue)
                    {
                        Log($"Skipping overlap repair for overflowing clip {cur.Id}/{cur.Name}: start={cur.StartFrame}, duration={cur.Duration}.", "warn");
                        continue;
                    }
                    if (curEnd > next.StartFrame)
                    {
                        ulong overlap = curEnd - next.StartFrame;
                        if (overlap > 0 && overlap < thresholdFrames)
                        {
                            next.StartFrame = (uint)(next.StartFrame + overlap);
                        }
                    }
                }
            }


            ulong max = 0, audMax = 0;
            foreach (var dto in dtos)
            {
                var end = (ulong)dto.StartFrame + dto.Duration;
                if (end > uint.MaxValue)
                {
                    Log($"Ignoring overflowing clip end while fixing overlaps: {dto.Id}/{dto.Name}, start={dto.StartFrame}, duration={dto.Duration}.", "warn");
                    end = (ulong)dto.StartFrame + 1;
                }
                if (dto.ClipType == ClipMode.AudioClip)
                {
                    audMax = Math.Max(audMax, end);
                }
                else
                {
                    max = Math.Max(max, end);
                }
            }

            if (max > uint.MaxValue)
            {
                throw new OverflowException($"Project duration overflow, total frames exceed {uint.MaxValue}.");
            }

            draft.Duration = (uint)max;
            if (audMax > 0) draft.AudioDuration = (uint)audMax;

            draft.Clips = dtos.ToArray();
        }

#if !HEADLESS
        private static string? ExtractLabelText(Microsoft.Maui.Controls.Border border)
        {
            try
            {
                if (border.Content is Microsoft.Maui.Controls.Grid g)
                {
                    foreach (var child in g.Children)
                    {
                        if (child is Microsoft.Maui.Controls.Label l) return l.Text;
                        if (child is Microsoft.Maui.Controls.Layout layout)
                        {
                            foreach (var sub in layout.Children)
                            {
                                if (sub is Microsoft.Maui.Controls.Label sl) return sl.Text;
                            }
                        }
                    }
                }
                else if (border.Content is Microsoft.Maui.Controls.Layout layout)
                {
                    foreach (var sub in layout.Children)
                    {
                        if (sub is Microsoft.Maui.Controls.Label sl) return sl.Text;
                    }
                }
            }
            catch { }
            return null;
        }

        internal static ClipElementUI ConvertToElement(ClipDraftDTO clip)
        {
            double widthPx = Math.Max(1, (double)clip.Duration);
            uint maxFrames = clip.SourceDuration is null ? clip.Duration : (uint)Math.Max(clip.SourceDuration.Value, clip.Duration);

            var element = ClipElementUI.CreateClip(
                startX: clip.StartFrame,
                width: widthPx,
                trackIndex: (int)clip.LayerIndex,
                id: clip.Id,
                labelText: string.IsNullOrWhiteSpace(clip.Name) ? null : clip.Name,
                background: ClipElementUI.DetermineAssetColor(clip.ClipType),
                prototype: null,
                relativeStart: clip.RelativeStartFrame,
                maxFrames: maxFrames
            );

            element.DisplayName = string.IsNullOrWhiteSpace(clip.Name) ? element.Id.ToString() : clip.Name;
            element.origTrack = (int)clip.LayerIndex;
            element.origLength = widthPx;
            element.origX = clip.StartFrame;
            element.TimelineStartFrame = clip.StartFrame;
            element.lengthInFrame = Math.Max(1u, clip.Duration);
            element.SubLayerIndex = (int)clip.SubLayerIndex;
            element.relativeStartFrame = clip.RelativeStartFrame;
            element.maxFrameCount = maxFrames;
            element.isInfiniteLength = clip.IsInfiniteLength;
            element.ShouldDisplayInUI = clip.ShouldDisplayInUI;
            element.Clip.IsVisible = clip.ShouldDisplayInUI;
            element.SourcePath = clip.FilePath ?? (clip.MetaData?.TryGetValue("FilePath", out var filePath) == true ? filePath?.ToString() : null);
            element.BindedSoundTrack = clip.BindedSoundTrack;
            element.ClipType = clip.ClipType;
            element.ExtraData = clip.MetaData ?? new();
            element.sourceSecondPerFrame = clip.FrameTime;
            //element.SecondPerFrameRatio = clip.SecondPerFrameRatio;
            element.TargetWidth = clip.TargetWidth;
            element.TargetHeight = clip.TargetHeight;
            element.TargetX = clip.TargetX;
            element.TargetY = clip.TargetY;
            element.StartingX = clip.StartingX;
            element.StartingY = clip.StartingY;

            element.TypeName = clip.TypeName;
            element.FromPlugin = clip.FromPlugin;

            InitializeEffects(element, clip, 1, 1);

            // Apply visual properties after effect initialization has been attempted.
            element.ApplySpeedRatio();
            element.ApplyClipColor();
            element.ApplyInitializationFailureIndicator();

            if (element.ClipType == ClipMode.TransformClip
                || element.ClipType == ClipMode.MarkingClip && !RenderOutputClip.IsRenderOutputMarker(element.TypeName))
            {
                element.LeftHandle.IsVisible = false;
                element.RightHandle.IsVisible = false;
                element.LeftHandle.GestureRecognizers.Clear();
                element.RightHandle.GestureRecognizers.Clear();
            }

            return element;
        }
#endif
    }
}
