using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.Converters;
using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Path = System.IO.Path;


namespace projectFrameCut.DraftStuff
{
    [DebuggerDisplay("{DisplayName}, {ClipType} ({Id})")]
    public class ClipElementUI : IClipElementUI
    {
        public required Guid Id { get; set; }
        [JsonIgnore]
        public required Border Clip { get; set; }
        [JsonIgnore]
        public required Border LeftHandle { get; set; }
        [JsonIgnore]
        public required Border RightHandle { get; set; }

        public bool ShouldDisplayInUI { get; set; } = true;

        public string DisplayName { get; set; } = "Clip";

        public ClipMovingStatus MovingStatus { get; set; } = ClipMovingStatus.Free;
        public double layoutX { get; set; }
        public double layoutY { get; set; }
        public double ghostLayoutX { get; set; }
        public double ghostLayoutY { get; set; }
        public double handleLayoutX { get; set; }

        public double defaultY { get; set; } = -1.0;
        public int? origTrack { get; set; } = null;
        public double origLength { get; set; } = 0;
        public double origX { get; set; } = 0;

        public bool IsMoveable { get; set; } = true;
        public bool IsHorizontalResizable { get; set; } = true;
        public bool IsVerticalResizable { get; set; } = true;
        public bool CanSnapWhilePlacing { get; set; } = true;
        public bool CanSnapWhileResizing { get; set; } = true;
        public bool AllowFreeScaleResize { get; set; } = false;
        public bool ShowDefaultBorder { get; set; } = true;
        [JsonIgnore]
        public bool ShowDefaultHandles { get; set; } = true;

        private uint _lengthInFrame;
        public uint lengthInFrame
        {
            get => _lengthInFrame;
            set
            {
                if (_lengthInFrame == value) return;
                _lengthInFrame = value;
                TimingPage?.InvalidateTimelineTiming(this);
            }
        }
        internal uint? TimelineStartFrame { get; set; }
        internal DraftPage? TimingPage { get; private set; }
        private bool _projectingTiming;
        internal ISpeedVarianceProvider? SpeedProvider
        {
            get
            {
                if (ExtraData.ContainsKey(projectFrameCut.Render.RenderAPIBase.Project.ProjectReferencePart.MetadataKey)) return null;
                return Effects?.Values.OfType<ISpeedVarianceProvider>().FirstOrDefault();
            }
        }
        internal uint? AvailableSourceLength => GetAvailableSourceLength(relativeStartFrame);
        internal uint? GetAvailableSourceLength(uint start) => !isInfiniteLength && maxFrameCount > 0
            ? ClipTiming.AvailableSourceLength(maxFrameCount, ClipType == ClipMode.VideoClip ? sourceSecondPerFrame : 0,
                TimingPage?.ProjectInfo.TargetFrameRate ?? 0, start) : null;
        private Task<SpeedVarianceFrameMap>? customSpeedTask;
        internal uint TimelineDuration
        {
            get
            {
                var provider = SpeedProvider;
                if (provider is not IDirectSpeedVarianceProvider speed)
                    return ClipTiming.EffectiveDuration(lengthInFrame, provider, AvailableSourceLength);
                var task = speed.GetFrameMapAsync(lengthInFrame, AvailableSourceLength);
                if (task.IsCompletedSuccessfully) return task.Result.Length;
                if (!ReferenceEquals(customSpeedTask, task))
                {
                    customSpeedTask = task;
                    _ = RefreshCustomSpeedAsync(task);
                }
                return lengthInFrame;
            }
        }

        private async Task RefreshCustomSpeedAsync(Task<SpeedVarianceFrameMap> task)
        {
            try
            {
                await task;
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    if (!ReferenceEquals(customSpeedTask, task)) return;
                    TimingPage?.InvalidateTimelineTiming(this);
                    ProjectTiming();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception) { } // The speed provider logs failures; the property panel displays them.
        }
        internal ulong TimelineEnd => (ulong)(TimelineStartFrame ?? 0) + TimelineDuration;

        internal void AttachTiming(DraftPage page)
        {
            if (TimingPage == page) return;
            Clip.PropertyChanged -= OnTimelineLayoutChanged;
            TimelineStartFrame ??= page.EditPixelToFrame(Math.Max(0, origX));
            if (lengthInFrame == 0) lengthInFrame = Math.Max(1u, page.EditPixelToFrame(Math.Max(0, origLength)));
            TimingPage = page;
            Clip.PropertyChanged += OnTimelineLayoutChanged;
            ProjectTiming();
        }

        private void OnTimelineLayoutChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_projectingTiming || TimingPage is null || IsExtraDataOptionIsTrue("ExtendToWholeDraft")
                || e.PropertyName != nameof(Clip.TranslationX)) return;
            TimelineStartFrame = TimingPage.EditPixelToFrame(Math.Max(0, Clip.TranslationX));
            TimingPage.InvalidateTimelineTiming(this);
            ProjectTiming();
        }

        internal void SetTimelineStart(uint frame)
        {
            TimelineStartFrame = frame;
            TimingPage?.InvalidateTimelineTiming(this);
            ProjectTiming();
        }

        internal void ProjectTiming()
        {
            if (TimingPage is null) return;
            _projectingTiming = true;
            try
            {
                origX = TimingPage.FrameToPixel(TimelineStartFrame ?? 0);
                origLength = TimingPage.FrameToPixel(lengthInFrame);
                var range = TimingPage.GetClipFrameRange(this);
                Clip.TranslationX = TimingPage.FrameToPixel(range.Start);
                Clip.WidthRequest = TimingPage.FrameToPixel(range.Duration);
            }
            finally { _projectingTiming = false; }
        }
        /// <summary>
        /// Indicates whether a clip's <b>SOURCE</b> is infinite length.
        /// <b>NOT MEANS The Clip itself is infinite length</b> when this prop is true.
        /// </summary>
        // this is a legacy thing and pretty confusing
        public bool isInfiniteLength { get; set; } = false;
        public uint maxFrameCount { get; set; } = 0;
        public uint relativeStartFrame { get; set; } = 0u;

        public float sourceSecondPerFrame { get; set; } = 1f;
        public float SecondPerFrameRatio => GetAverageSpeedRatio();

        public ClipMode ClipType { get; set; } = ClipMode.Special;
        public string FromPlugin { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string? SourcePath { get; set; } = null;
        public string BindedSoundTrack { get; set; } = string.Empty;
        public int TargetWidth { get; set; } = 0;
        public int TargetHeight { get; set; } = 0;
        public int TargetX { get; set; } = 0;
        public int TargetY { get; set; } = 0;
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; } = 0;
        public int StartingY { get; set; } = 0;
        public int SubLayerIndex { get; set; } = 0;
        public int SubTrackIndex
        {
            get => SubLayerIndex;
            set => SubLayerIndex = value;
        }

        public string? ClipColor
        {
            get => ExtraData?.GetValueOrDefault("ClipColor")?.ToString();
            set
            {
                ExtraData ??= new();
                if (string.IsNullOrWhiteSpace(value)) ExtraData.Remove("ClipColor");
                else ExtraData["ClipColor"] = value;
            }
        }

        /// <summary>
        /// Indicates whether this clip is a temporary "ghost" overlay used during drag-and-drop operations.
        /// </summary>
        [JsonIgnore]
        public bool IsGhost { get; set; } = false;

        /// <summary>
        /// Indicates whether this clip is a temporary "shadow" overlay used during drag-and-drop operations.
        /// </summary>
        [JsonIgnore]
        public bool IsShadow { get; set; } = false;

        public Dictionary<string, IEffect>? Effects { get; set; } = new();

        public Dictionary<Guid, IEffectProvider>? EffectProviders { get; set; } = new();

        public Dictionary<string, object> ExtraData { get; set; } = new();

        public float GetAverageSpeedRatio()
        {
            return lengthInFrame > 0 ? (float)TimelineDuration / lengthInFrame : 1f;
        }

        public void UpdateSourceDuration(uint targetFrameRate = 0)
        {
            if (ClipType == ClipMode.ProjectReferenceClip) return;
            if (ClipType != ClipMode.VideoClip && ClipType != ClipMode.AudioClip && ClipType != ClipMode.ExtendClip)
            {
                isInfiniteLength = true;
                return;
            }
            if (string.IsNullOrWhiteSpace(SourcePath)) return;
            if (ClipType == ClipMode.AudioClip && projectFrameCut.Render.EncodeAndDecode.RemoteRpcAudioSource.IsExternalPath(SourcePath)) return;
            try
            {
                using var src = PluginManager.CreateVideoSource(SourcePath, 8);
                uint frames = (uint)Math.Max(0, src.TotalFrames);
                // 帧语义 v2 的 maxFrameCount 使用工程帧，需要把源的原始帧率换算到工程帧率。
                if (ClipType == ClipMode.VideoClip && targetFrameRate > 0 && sourceSecondPerFrame > 0 && frames > 0)
                {
                    double timelineFrames = frames * (double)sourceSecondPerFrame * targetFrameRate;
                    maxFrameCount = timelineFrames >= uint.MaxValue
                        ? uint.MaxValue
                        : (uint)Math.Max(1d, Math.Round(timelineFrames, MidpointRounding.AwayFromZero));
                }
                else maxFrameCount = frames;

            }
            catch (Exception ex)
            {
                Log(ex, $"Refresh clip {DisplayName}'s duration", this);
            }
        }

        public void ApplySpeedRatio()
        {
            if (TimingPage is not null)
            {
                TimingPage.InvalidateTimelineTiming(this);
                ProjectTiming();
            }
            else
            {
                Clip.WidthRequest = origLength * GetAverageSpeedRatio();
            }
        }

        public void ApplyClipColor()
        {
            if (!string.IsNullOrWhiteSpace(ClipColor))
            {
                try
                {
                    var color = Color.FromArgb(ClipColor);
                    Clip.Background = new SolidColorBrush(color);
                    return;
                }
                catch
                {
                    // Invalid color string, fall through to generate a new one
                }
            }

            // Generate a random color and persist it so the clip keeps the same color
            // across reloads instead of getting a different random color each time.
            var brush = DetermineAssetColor(ClipType);
            Clip.Background = brush;
            if (brush is SolidColorBrush scb)
            {
                ClipColor = scb.Color.ToArgbHex();
            }
        }

        internal const string ClipLockBadgeClassId = "ClipLockIndicatorBadge";
        private bool _hasClipLockIndicator;
        private bool _isClipLockedBySelf;
        private string? _clipLockOwnerText;

        internal bool HasInitializationFailureIndicator { get; private set; }

        public void ApplyClipLockIndicator(bool isLocked, bool isLockedBySelf, string? ownerDisplayName)
        {
            _hasClipLockIndicator = isLocked;
            _isClipLockedBySelf = isLocked && isLockedBySelf;
            _clipLockOwnerText = isLocked ? ownerDisplayName : null;
            SyncClipLockIndicatorVisual();
        }

        private void SyncClipLockIndicatorVisual()
        {
            if (Clip.Content is not Grid grid) return;

            for (int i = grid.Children.Count - 1; i >= 0; i--)
            {
                if (grid.Children[i] is Element element && element.ClassId == ClipLockBadgeClassId)
                {
                    grid.Children.RemoveAt(i);
                }
            }

            if (!_hasClipLockIndicator)
            {
                if (!HasInitializationFailureIndicator)
                {
                    ToolTipProperties.SetText(Clip, DisplayName);
                    SemanticProperties.SetDescription(Clip, $"{DisplayName}, {TypeName}");
                }
                return;
            }

            var badge = new Border
            {
                ClassId = ClipLockBadgeClassId,
                InputTransparent = true,
                ZIndex = 20,
                HorizontalOptions = LayoutOptions.End,
                VerticalOptions = LayoutOptions.Start,
                Margin = new Thickness(0, 4, 4, 0),
                Padding = new Thickness(5, 2),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                BackgroundColor = _isClipLockedBySelf
                    ? Color.FromArgb("#CC064E3B")
                    : Color.FromArgb("#CC1F2937"),
                Stroke = _isClipLockedBySelf
                    ? Color.FromArgb("#10B981")
                    : Color.FromArgb("#F59E0B"),
                Content = new Label
                {
                    ClassId = ClipLockBadgeClassId,
                    Text = "\ue897",
                    FontFamily = "Icons",
                    FontSize = 13,
                    TextColor = _isClipLockedBySelf
                        ? Color.FromArgb("#34D399")
                        : Color.FromArgb("#FBBF24"),
                    InputTransparent = true,
                    VerticalOptions = LayoutOptions.Center,
                    HorizontalOptions = LayoutOptions.Center
                }
            };
            grid.Children.Add(badge);
            Grid.SetColumn(badge, 1);

            if (!HasInitializationFailureIndicator)
            {
                var lockText = _isClipLockedBySelf
                    ? Localized.DraftPage_ClipLock_LockedBySelf
                    : Localized.DraftPage_ClipLock_LockedBadgeTooltip(_clipLockOwnerText ?? "?");
                ToolTipProperties.SetText(Clip, $"{DisplayName}\n{lockText}");
                SemanticProperties.SetDescription(Clip, $"{DisplayName}, {lockText}");
            }
        }

        public void ApplyInitializationFailureIndicator()
        {
            if (!ClipInitializationFailure.IsMarked(ExtraData)) return;

            HasInitializationFailureIndicator = true;
            var description = ClipInitializationFailure.GetDescription(ExtraData);
            Clip.Stroke = new SolidColorBrush(Color.FromArgb("#FFFF00FF"));
            Clip.StrokeThickness = 4;
            ToolTipProperties.SetText(Clip, $"{DisplayName}\nClip initialization failed\n{description}");
            SemanticProperties.SetDescription(Clip, $"{DisplayName}, initialization failed, {description}");

            if (Clip.Content is Grid grid)
            {
                var content = grid.Children
                    .OfType<View>()
                    .FirstOrDefault(view => Grid.GetColumn(view) == 1);
                if (content is HorizontalStackLayout row && !row.Children.Any(child => child is Element element && element.ClassId == "ClipInitializationFailureIndicator"))
                {
                    row.Children.Insert(0, new Label
                    {
                        Text = "⚠",
                        TextColor = Colors.Magenta,
                        FontAttributes = FontAttributes.Bold,
                        InputTransparent = true,
                        ClassId = "ClipInitializationFailureIndicator"
                    });
                }
            }
        }

        public void ClearInitializationFailureIndicator()
        {
            ClipInitializationFailure.Clear(ExtraData);
            HasInitializationFailureIndicator = false;
            Clip.Stroke = Colors.Gray;
            Clip.StrokeThickness = 2;
            ToolTipProperties.SetText(Clip, DisplayName);
            SemanticProperties.SetDescription(Clip, $"{DisplayName}, {TypeName}");

            if (Clip.Content is Grid grid)
            {
                var content = grid.Children.OfType<View>().FirstOrDefault(view => Grid.GetColumn(view) == 1);
                if (content is HorizontalStackLayout row)
                {
                    var indicators = row.Children.Where(child => child is Element element && element.ClassId == "ClipInitializationFailureIndicator").ToArray();
                    foreach (var indicator in indicators) row.Children.Remove(indicator);
                }
            }
            SyncClipLockIndicatorVisual();
        }

        public bool IsExtraDataOptionIsTrue(string option) => ExtraData.TryGetValue(option, out var o) && IsObjectTrue(o);

        public bool IsClipFallInRange(uint targetFrame, IDraftPage workingPage)
        {
            var extend = IsExtraDataOptionIsTrue("ExtendToWholeDraft");
            if (workingPage is null || extend)
            {
                return extend;
            }

            if (workingPage is DraftPage page) AttachTiming(page);
            ulong start = TimelineStartFrame ?? workingPage.PixelToFrame(Math.Max(0, Clip.TranslationX));
            ulong endExclusive = start + TimelineDuration;
            ulong frame = targetFrame;

            return frame >= start && frame < endExclusive;
        }

        private static bool IsObjectTrue(object? input)
        {
            if (input is null) return false;
            if (input is bool b) return b;
            if (input is string s) return bool.TryParse(s, out b) && b;
            if (input is JsonElement e) return e.ValueKind == JsonValueKind.True;
            return false;
        }

        public bool SupportsNativeEffects => ClipType is ClipMode.TextClip or ClipMode.SubtitleClip or ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip
            || ClipType == ClipMode.PhotoClip && (TypeName == nameof(VectorPhotoClip) || string.Equals(Path.GetExtension(SourcePath), ".svg", StringComparison.OrdinalIgnoreCase));

        public IReadOnlyList<EffectStage>? DeclaredStages { get; set; }
        public IReadOnlyList<EffectStage> SupportedStages => DeclaredStages ?? (ClipType == ClipMode.AudioClip ? EffectStages.Audio
            : IsRenderOutputMarker ? [EffectStage.Composition]
            : ClipType is ClipMode.TextClip or ClipMode.SubtitleClip ? EffectStages.Text
            : ClipType is ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip ? EffectStages.Vector
            : SupportsNativeEffects ? EffectStages.VectorImage : EffectStages.Picture);

        public bool IsRenderOutputMarker => ClipType == ClipMode.MarkingClip
            && RenderOutputClip.IsRenderOutputMarker(TypeName);

        public EffectTarget GetEffectSelectionTarget(EffectStage stage) => stage switch
        {
            EffectStage.Text => EffectTarget.Text | EffectTarget.ValueProvider,
            EffectStage.Parameters => EffectTarget.ValueProvider,
            EffectStage.VectorContent => EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.ValueProvider,
            EffectStage.SpeedVariance => EffectTarget.SpeedVariance | EffectTarget.ValueProvider,
            EffectStage.Composition => EffectTarget.Transform | EffectTarget.ValueProvider
                | (ClipType == ClipMode.AudioClip ? EffectTarget.Audio | EffectTarget.AudioMixture
                    : EffectTarget.Mixture | EffectTarget.Video | EffectTarget.ColorAdjustment
                        | (ClipType == ClipMode.VideoClip || !string.IsNullOrWhiteSpace(BindedSoundTrack) ? EffectTarget.Audio | EffectTarget.AudioMixture : 0)),
            EffectStage.SourceReplacement => EffectTarget.SourceReplacement | EffectTarget.ValueProvider,
            EffectStage.Render => EffectTarget.ValueProvider | (ClipType == ClipMode.AudioClip ? EffectTarget.Audio
                : EffectTarget.Video | EffectTarget.ColorAdjustment | EffectTarget.ClipPosition | (!string.IsNullOrWhiteSpace(BindedSoundTrack) ? EffectTarget.Audio : 0)),
            _ => EffectTarget.Video | EffectTarget.ColorAdjustment | EffectTarget.ClipPosition | EffectTarget.ValueProvider,
        };

        public EffectTarget GetEffectTarget() => IsRenderOutputMarker
            ? EffectTarget.Transform | EffectTarget.ValueProvider | EffectTarget.Mixture
            : ClipType switch
        {
            ClipMode.Special or ClipMode.MarkingClip => EffectTarget.NotSpecified,
            ClipMode.AudioClip => EffectTarget.Audio,
            ClipMode.TextClip or ClipMode.SubtitleClip => EffectTarget.Text | EffectTarget.Video | EffectTarget.VectorPicture | EffectTarget.ClipPosition,
            ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip => EffectTarget.Video | EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.ClipPosition,
            _ => EffectTarget.Video | EffectTarget.ClipPosition | (SupportsNativeEffects ? EffectTarget.VectorPicture : 0)
        };

        public EffectTarget GetEffectSelectionTarget() => GetEffectTarget();

        public void UpdateContent(View? content)
        {
            if (content is not null) content.BindingContext = this;
            var cont = content ?? new HorizontalStackLayout
            {
                Children =
                {
                    new Label
                    {
                        Text = ClipType == ClipMode.ProjectReferenceClip
                            ? $"▣ {DisplayName} · {(projectFrameCut.Render.RenderAPIBase.Project.ProjectReference.Read(ExtraData)?.Mode == projectFrameCut.Render.RenderAPIBase.Project.ProjectReferenceMode.Linked ? Localized.ProjectReference_Linked : Localized.ProjectReference_Snapshot)}"
                            : string.IsNullOrWhiteSpace(DisplayName) ? $"Unnamed clip {Id.ToString()[^4..]}" : DisplayName,
                        LineBreakMode = LineBreakMode.TailTruncation,
                        MaxLines = 1,
                        HorizontalOptions = LayoutOptions.Center,
                        VerticalOptions = LayoutOptions.Center,
                        HorizontalTextAlignment = TextAlignment.Center,
                        VerticalTextAlignment = TextAlignment.Center,
                        InputTransparent = true
                    }
                },
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                InputTransparent = true,
                Padding = 0,
                Spacing = 0,
                BindingContext = this
            };

            Grid.SetColumn(LeftHandle, 0);
            Grid.SetColumn(RightHandle, 2);
            Grid.SetColumn(cont, 1);

            if (Clip.Content is Grid existingGrid)
            {
                // Update in-place: swap only the content column so gesture recognizers on the Grid survive.
                for (int i = existingGrid.Children.Count - 1; i >= 0; i--)
                {
                    if (existingGrid.Children[i] is Microsoft.Maui.Controls.View v && Grid.GetColumn(v) == 1)
                        existingGrid.Children.RemoveAt(i);
                }
                existingGrid.Children.Add(cont);
                Grid.SetColumn(cont, 1);
            }
            else
            {
                Clip.Content = new Grid
                {
                    Children =
                    {
                        LeftHandle,
                        cont,
                        RightHandle
                    },
                    ColumnDefinitions =
                    {
                        new ColumnDefinition { Width = new GridLength(30, GridUnitType.Absolute) },
                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                        new ColumnDefinition { Width = new GridLength(30, GridUnitType.Absolute) }
                    }
                };
            }

            ToolTipProperties.SetText(Clip, DisplayName);
            SemanticProperties.SetDescription(Clip, $"{DisplayName}, {TypeName}");
            SyncClipLockIndicatorVisual();

        }

        public override string ToString()
        {
            return $"{DisplayName}, {ClipType} ({Id})";
        }

        public override bool Equals(object? obj)
        {
            if (obj is not ClipElementUI c) return false;
            return c.Id == Id;
        }

        public override int GetHashCode()
        {
            return Id.GetHashCode();
        }

        [SetsRequiredMembers]
#pragma warning disable CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑添加 "required" 修饰符或声明为可为 null。
        public ClipElementUI()
#pragma warning restore CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑添加 "required" 修饰符或声明为可为 null。
        {
        }

        private static double _defaultClipHeight = 62;

        static ClipElementUI()
        {
            ClipUpdateEventArgs.LocalizedChangeReasonBuilder = BuildLocalizedChangeReason;
        }

        private static string? BuildLocalizedChangeReason(ClipUpdateReason? reason, string? sourceName, string? details)
        {
            try
            {
                if (reason == ClipUpdateReason.PropertyChanged)
                {
                    return Localized.ClipUpdateReason_PropertyChanged(sourceName ?? "Clip", details ?? "Unknown");
                }

                if (Localized.IsItemExist($"ClipUpdateReason_{reason}"))
                {
                    return Localized.DynamicLookupWithArgs($"ClipUpdateReason_{reason}", sourceName ?? "Clip");
                }
            }
            catch
            {
                return null;
            }

            return null;
        }

        public static ClipElementUI CreateClip(
        double startX,
        double width,
        int trackIndex,
        Guid? id = null,
        string? labelText = null,
        Brush? background = null,
        Border? prototype = null,
        uint relativeStart = 0,
        uint maxFrames = 0,
        View? ContentOverride = null)
        {

            Guid cid = id ?? Guid.NewGuid();

            // Build UI
            var clipBorder = new Border
            {
                AutomationId = $"Draft_Clip_{cid:N}",
                Stroke = prototype?.Stroke ?? Colors.Gray,
                StrokeThickness = prototype?.StrokeThickness ?? 2,
                Background = background ?? prototype?.Background ?? new SolidColorBrush(Colors.CornflowerBlue),
                WidthRequest = width,
                HeightRequest = prototype?.HeightRequest > 0 ? prototype!.HeightRequest : _defaultClipHeight,
                StrokeShape = prototype?.StrokeShape is RoundRectangle r ? new RoundRectangle { CornerRadius = r.CornerRadius }
                    : prototype?.StrokeShape ?? new RoundRectangle
                {
                    CornerRadius = 20,
                    BackgroundColor = Colors.White,
                    StrokeThickness = 0
                }
            };

            var leftHandle = new Border
            {
                Stroke = Colors.Gray,
                StrokeThickness = 2,
                Background = new SolidColorBrush(Colors.White),
                WidthRequest = 25,
                HeightRequest = 55,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                StrokeShape = new RoundRectangle
                {
                    CornerRadius = 20,
                    BackgroundColor = Colors.White,
                }
            };

            var rightHandle = new Border
            {
                Stroke = Colors.Gray,
                StrokeThickness = 2,
                Background = new SolidColorBrush(Colors.White),
                WidthRequest = 25,
                HeightRequest = 55,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                StrokeShape = new RoundRectangle
                {
                    CornerRadius = 20,
                    BackgroundColor = Colors.White,
                }
            };

            var element = new ClipElementUI
            {
                Id = cid,
                DisplayName = labelText ?? "Unnamed Clip",
                layoutX = 0,
                layoutY = 0,
                Clip = clipBorder,
                LeftHandle = leftHandle,
                RightHandle = rightHandle,
                maxFrameCount = maxFrames,
                relativeStartFrame = relativeStart,
                isInfiniteLength = width <= 0,
                origLength = width,
                origTrack = trackIndex,
                origX = startX
            };

            var titleLabel = new Label
            {
                AutomationId = $"Draft_ClipLabel_{cid:N}",
                Text = string.IsNullOrWhiteSpace(labelText) ? $"Unnamed clip {cid.ToString()[^4..]}" : labelText,
                LineBreakMode = LineBreakMode.TailTruncation,
                MaxLines = 1,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalTextAlignment = TextAlignment.Center,
                InputTransparent = true
            };

            var cont = ContentOverride ?? new HorizontalStackLayout
            {
                Children =
                {
                    titleLabel
                },
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                InputTransparent = true,
                Padding = 0,
                Spacing = 0
            };

            Grid.SetColumn(element.LeftHandle, 0);
            Grid.SetColumn(element.RightHandle, 2);
            Grid.SetColumn(cont, 1);

            element.Clip.Content = new Grid
            {
                Children =
                {
                    element.LeftHandle,
                    cont,
                    element.RightHandle
                },
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = new GridLength(30, GridUnitType.Absolute) },
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = new GridLength(30, GridUnitType.Absolute) }
                }
            };

            element.Clip.BindingContext = element;
            element.LeftHandle.BindingContext = element;
            element.RightHandle.BindingContext = element;

            if (!string.IsNullOrWhiteSpace(element.DisplayName))
            {
                ToolTipProperties.SetText(titleLabel, element.DisplayName);
                SemanticProperties.SetDescription(element.Clip, $"{element.DisplayName}, {element.TypeName}");
            }
            AutomationProperties.SetIsInAccessibleTree(element.Clip, true);

            return element;
        }

        public static ClipMode DetermineClipMode(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return ClipMode.Special;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            // Common video extensions
            string[] video = [".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v"];
            string[] image = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tiff"];
            string[] audio = [".mp3", ".wav", ".aac", ".flac", ".m4a", ".ogg"];
            string[] subtitle = [".srt", ".vtt", ".ass", ".ssa"];

            if (video.Contains(ext)) return ClipMode.VideoClip;
            if (image.Contains(ext)) return ClipMode.PhotoClip;
            if (audio.Contains(ext)) return ClipMode.AudioClip;
            if (subtitle.Contains(ext)) return ClipMode.SubtitleClip;

            return ClipMode.Special; // fallback
        }

        private static readonly Brush[] _defaultClipColorPalette = new Brush[]
        {
            new SolidColorBrush(Color.FromRgb(255, 107, 107)),  // 柔和红
            new SolidColorBrush(Color.FromRgb(78, 205, 196)),   // 青绿
            new SolidColorBrush(Color.FromRgb(255, 159, 67)),   // 橙色
            new SolidColorBrush(Color.FromRgb(69, 162, 255)),   // 蓝色
            new SolidColorBrush(Color.FromRgb(255, 214, 10)),   // 黄色
            new SolidColorBrush(Color.FromRgb(175, 82, 222)),   // 紫色
            new SolidColorBrush(Color.FromRgb(46, 213, 115)),   // 绿色
            new SolidColorBrush(Color.FromRgb(255, 82, 82)),    // 珊瑚红
            new SolidColorBrush(Color.FromRgb(100, 181, 246)),  // 浅蓝
            new SolidColorBrush(Color.FromRgb(255, 138, 101)),  // 深橙
            new SolidColorBrush(Color.FromRgb(129, 199, 132)),  // 浅绿
            new SolidColorBrush(Color.FromRgb(186, 104, 200)),  // 紫罗兰
            new SolidColorBrush(Color.FromRgb(255, 171, 145)),  // 桃色
            new SolidColorBrush(Color.FromRgb(128, 222, 234)),  // 青色
            new SolidColorBrush(Color.FromRgb(240, 98, 146)),   // 粉红
        };

        private static Brush[]? _clipColorPalette;

        private static Brush[] GetPalette()
        {
            if (_clipColorPalette == null)
            {
                _clipColorPalette = TryLoadPaletteFromFile() ?? _defaultClipColorPalette;
            }
            return _clipColorPalette;
        }

        private static Brush[]? TryLoadPaletteFromFile()
        {
            try
            {
                var palettePath = Path.Combine(MauiProgram.DataPath, "palette.json");
                if (!System.IO.File.Exists(palettePath)) return null;

                var json = System.IO.File.ReadAllText(palettePath);
                var hexColors = JsonSerializer.Deserialize<string[]>(json);
                if (hexColors == null || hexColors.Length == 0) return null;

                var brushes = new Brush[hexColors.Length];
                for (int i = 0; i < hexColors.Length; i++)
                {
                    brushes[i] = new SolidColorBrush(Color.FromArgb(hexColors[i]));
                }
                return brushes;
            }
            catch
            {
                return null;
            }
        }

        public static Brush DetermineAssetColor(ClipMode? mode)
        {
            var palette = GetPalette();
            return palette[Random.Shared.Next(palette.Length)];
        }
        public static Brush DetermineAssetColor(AssetType type, ClipMode? mode = null)
        {
            var palette = GetPalette();
            return palette[Random.Shared.Next(palette.Length)];
        }

        internal static Color GetPaletteColor(int index)
        {
            var palette = GetPalette();
            return palette[index % palette.Length] is SolidColorBrush brush ? brush.Color : Colors.Gray;
        }

    }

}
