using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Asset;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;
using ContentView = Microsoft.Maui.Controls.ContentView;
using GridLength = Microsoft.Maui.GridLength;
using Switch = Microsoft.Maui.Controls.Switch;
using Thickness = Microsoft.Maui.Thickness;

namespace projectFrameCut.DraftStuff
{
    public partial class ClipInfoBuilder
    {
        #region timing

        private View BuildTimingTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler)
        {
            var tabs = new CompactTabView { AutomationId = "ClipInfo_TimingSubTabs" };
            Action refreshTiming = () => { };
            Action refreshSpeed = () => { };
            tabs.TabItems.Add(new TabbedViewItem
            {
                Header = PPLocalizedResources.Tabs_Timing,
                Tag = "timing",
                LazyContentFactory = () => BuildTimingOptions(clip, handler, out refreshTiming)
            });
            if (!clip.isInfiniteLength && clip.ClipType is not (ClipMode.MarkingClip or ClipMode.ProjectReferenceClip)
                && !clip.ExtraData.ContainsKey(ProjectReferencePart.MetadataKey))
            {
                tabs.TabItems.Add(new TabbedViewItem
                {
                    Header = PPLocalizedResources.Tabs_SpeedRatio,
                    Tag = "speedAndRatio",
                    LazyContentFactory = () => BuildSpeedAndRatioTab(clip, handler, out refreshSpeed)
                });
            }
            else
            {
                tabs.IsTabBarVisible = false;
            }

            tabs.OnTabSwitched += (_, item) => RunPanelAction(() =>
            {
                page.SelectedTimingTab = item.Tag;
                if (item.Tag == "timing") refreshTiming();
                else refreshSpeed();
            });
            tabs.SelectByTag(page.SelectedTimingTab);
            return tabs;
        }

        private uint ReadTimingLength(ClipElementUI clip) => Math.Max(1u, clip.lengthInFrame);

        private View BuildTimingOptions(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler, out Action refresh)
        {
            static bool ReadExtendToWholeDraft(ClipElementUI c)
            {
                if (c.ExtraData is null) return false;
                if (!c.ExtraData.TryGetValue("ExtendToWholeDraft", out var raw) || raw is null) return false;
                if (raw is bool b) return b;
                if (raw is JsonElement je)
                {
                    if (je.ValueKind == JsonValueKind.True) return true;
                    if (je.ValueKind == JsonValueKind.False) return false;
                    if (je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out var parsed)) return parsed;
                }
                return bool.TryParse(raw.ToString(), out var fallback) && fallback;
            }
            var clipArguments = EnsureClipArgumentProvider(clip, page);
            bool startBound = IsClipArgumentBound(clipArguments, nameof(IClip.StartFrame));
            bool sourceStartBound = IsClipArgumentBound(clipArguments, nameof(IClip.RelativeStartFrame));
            bool lengthBound = IsClipArgumentBound(clipArguments, nameof(IClip.Duration));

            float fps = page.ProjectInfo.TargetFrameRate;
            bool finite = !clip.isInfiniteLength && clip.maxFrameCount > 0 && clip.ClipType != ClipMode.ProjectReferenceClip;
            bool extendToWhole = ReadExtendToWholeDraft(clip);
            bool updating = false;
            int applyRevision = 0;
            var stack = new VerticalStackLayout { Spacing = 8, Padding = new Thickness(8) };

            string srcInfo = clip.isInfiniteLength
                ? PPLocalizedResources.Timing_InfLength
                : PPLocalizedResources.Timing_LengthInfo(clip.maxFrameCount, fps);
            stack.Children.Add(new Label
            {
                Text = srcInfo,
                FontSize = 12,
                TextColor = Color.FromArgb("#AAAAAA"),
                Margin = new Thickness(0, 0, 0, 8)
            });

            bool isSubTrack = (clip.origTrack ?? 0) >= DraftPage.SubTrackOffset;
            var compatibleTracks = page.Tracks.Keys
                .Where(id => (id >= DraftPage.SubTrackOffset) == isSubTrack)
                .OrderBy(id => id)
                .ToList();
            if (clip.origTrack is int currentTrackId && !compatibleTracks.Contains(currentTrackId))
            {
                compatibleTracks.Add(currentTrackId);
                compatibleTracks.Sort();
            }
            var trackPicker = new Picker
            {
                AutomationId = "ClipInfo_Timing_TrackPicker",
                HorizontalOptions = LayoutOptions.Fill,
                IsEnabled = page.CanSessionEditClip(clip.Id) && compatibleTracks.Count > 1,
                ItemsSource = compatibleTracks.Select(id => isSubTrack ? $"S{id - DraftPage.SubTrackOffset}" : $"V{id}").ToList()
            };
            stack.Children.Add(new Label { Text = Localized.DraftPage_ClipLock_Track, FontSize = 13 });
            stack.Children.Add(trackPicker);

            var fields = new VerticalStackLayout { Spacing = 8, IsEnabled = !extendToWhole };
            var startEntry = new Entry { AutomationId = "ClipInfo_Timing_StartEntry", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
            var sourceEntry = new Entry { AutomationId = "ClipInfo_Timing_SourceStartEntry", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
            var lengthEntry = new Entry { AutomationId = "ClipInfo_Timing_LengthEntry", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
            fields.Children.Add(new Label { Text = PPLocalizedResources.Timing_StartFrame, FontSize = 13 });
            fields.Children.Add(startEntry);
            if (!clip.isInfiniteLength)
            {
                fields.Children.Add(new Label { Text = PPLocalizedResources.Timing_SourceStartFrame, FontSize = 13 });
                fields.Children.Add(sourceEntry);
            }
            fields.Children.Add(new Label { Text = PPLocalizedResources.Timing_InfLength_Input, FontSize = 13 });
            fields.Children.Add(lengthEntry);

            var infoLabel = new Label { AutomationId = "ClipInfo_Timing_InfoLabel", FontSize = 12, TextColor = Colors.Gray };
            var errorLabel = new Label { AutomationId = "ClipInfo_Timing_ErrorLabel", FontSize = 12, TextColor = Colors.Orange, IsVisible = false };
            var applyBtn = new Button { AutomationId = "ClipInfo_Timing_ApplyButton", Text = Localized._Apply, HorizontalOptions = LayoutOptions.End };
            var shortenBtn = new Button { AutomationId = "ClipInfo_Timing_ShortenButton", Text = "-1s" };
            var lengthenBtn = new Button { AutomationId = "ClipInfo_Timing_LengthenButton", Text = "+1s" };
            ClipRangeSlider? rangeSlider = null;
            if (finite)
            {
                string? thumbPath = null;
                if (clip.SourcePath is { Length: > 0 } sourcePath)
                {
                    if (sourcePath.StartsWith('$'))
                    {
                        var assetId = sourcePath[1..];
                        if (page.Assets.TryGetValue(assetId, out var asset) || page.GlobalAssetSnapshot.TryGetValue(assetId, out asset))
                            thumbPath = asset.ThumbnailPath;
                    }
                    else if (clip.ClipType == ClipMode.PhotoClip)
                    {
                        thumbPath = sourcePath;
                    }
                }
                if (clip.ClipType == ClipMode.VideoClip && !File.Exists(thumbPath) && !string.IsNullOrEmpty(page.WorkingPath))
                    thumbPath = Path.Combine(page.GetTimelineThumbnailDirectory(clip), "0.png");

                rangeSlider = new ClipRangeSlider
                {
                    Maximum = clip.maxFrameCount,
                    ThumbnailPath = File.Exists(thumbPath) ? thumbPath : null,
                    Margin = new Thickness(10, 20, 10, 20)
                };
                rangeSlider.ValuesChanged += (s, e) => RunPanelAction(() =>
                {
                    uint newStart = (uint)Math.Round(rangeSlider.LowerValue);
                    uint newEnd = (uint)Math.Round(rangeSlider.UpperValue);
                    updating = true;
                    sourceEntry.Text = newStart.ToString();
                    lengthEntry.Text = Math.Max(1u, newEnd - newStart).ToString();
                    updating = false;
                    UpdatePreview();
                });
                rangeSlider.DragCompleted += (s, e) => RunPanelAction(() =>
                {
                    uint newStart = (uint)Math.Round(rangeSlider.LowerValue);
                    uint newEnd = (uint)Math.Round(rangeSlider.UpperValue);
                    ApplyFrames(s, ReadStartFrame(), newStart, Math.Max(1u, newEnd - newStart));
                });
                fields.Children.Add(rangeSlider);
            }

            fields.Children.Add(new HorizontalStackLayout
            {
                HorizontalOptions = LayoutOptions.End,
                Spacing = 8,
                Children =
                {
                    shortenBtn,
                    lengthenBtn
                }
            });
            shortenBtn.Command = new Command(() => RunPanelAction(() => ChangeLength(-Math.Max(1L, (long)Math.Round(fps)))));
            lengthenBtn.Command = new Command(() => RunPanelAction(() => ChangeLength(Math.Max(1L, (long)Math.Round(fps)))));
            fields.Children.Add(infoLabel);
            fields.Children.Add(errorLabel);
            fields.Children.Add(applyBtn);
            stack.Children.Add(fields);

            DisableBoundClipArgument(clipArguments, nameof(IClip.StartFrame), startEntry);
            DisableBoundClipArgument(clipArguments, nameof(IClip.RelativeStartFrame), sourceEntry);
            DisableBoundClipArgument(clipArguments, nameof(IClip.Duration), lengthEntry);
            if (lengthBound)
            {
                DisableBoundClipArgument(clipArguments, nameof(IClip.Duration), shortenBtn, lengthenBtn);
            }
            if (rangeSlider is not null)
                rangeSlider.IsEnabled = !startBound && !sourceStartBound && !lengthBound;
            applyBtn.IsEnabled = !startBound && !sourceStartBound && !lengthBound;
            if (startBound || sourceStartBound || lengthBound)
            {
                string message = PPLocalizedResources.Effect_ClipArgument_BoundInParameters;
                if (rangeSlider is not null) Microsoft.Maui.Controls.ToolTipProperties.SetText(rangeSlider, message);
                Microsoft.Maui.Controls.ToolTipProperties.SetText(applyBtn, message);
            }

            uint ReadStartFrame() => page.GetClipFrameRange(clip).Start;

            bool TryReadFrames(out uint start, out uint sourceStart, out uint length)
            {
                sourceStart = clip.relativeStartFrame;
                length = 0;
                return uint.TryParse(startEntry.Text, out start)
                    && (clip.isInfiniteLength || uint.TryParse(sourceEntry.Text, out sourceStart))
                    && uint.TryParse(lengthEntry.Text, out length) && length > 0
                    && (ulong)start + (clip.SpeedProvider is IDirectSpeedVarianceProvider ? length : ClipTiming.EffectiveDuration(length, clip.SpeedProvider, clip.GetAvailableSourceLength(sourceStart))) <= uint.MaxValue
                    && (ulong)sourceStart + length <= uint.MaxValue
                    && (!finite || (ulong)sourceStart + length <= clip.maxFrameCount);
            }

            void UpdatePreview()
            {
                if (updating) return;
                bool valid = TryReadFrames(out _, out var sourceStart, out var length);
                applyBtn.IsEnabled = valid && !startBound && !sourceStartBound && !lengthBound;
                errorLabel.IsVisible = !valid;
                errorLabel.Text = valid ? string.Empty : PPLocalizedResources.Timing_InvalidFrames;
                infoLabel.Text = valid && fps > 0 ? PPLocalizedResources.Timing_LengthInfo_Start(sourceStart, length, fps) : string.Empty;
                if (valid && rangeSlider is not null)
                {
                    rangeSlider.LowerValue = sourceStart;
                    rangeSlider.UpperValue = (double)sourceStart + length;
                }
            }

            void SyncFields()
            {
                uint sourceStart = finite ? Math.Min(clip.relativeStartFrame, clip.maxFrameCount - 1) : clip.relativeStartFrame;
                updating = true;
                startEntry.Text = ReadStartFrame().ToString();
                sourceEntry.Text = sourceStart.ToString();
                lengthEntry.Text = (finite ? Math.Min(ReadTimingLength(clip), clip.maxFrameCount - sourceStart) : ReadTimingLength(clip)).ToString();
                fields.IsEnabled = !ReadExtendToWholeDraft(clip);
                int selectedTrackIndex = clip.origTrack is int trk ? compatibleTracks.IndexOf(trk) : -1;
                if (selectedTrackIndex >= 0) trackPicker.SelectedIndex = selectedTrackIndex;
                trackPicker.IsEnabled = page.CanSessionEditClip(clip.Id) && compatibleTracks.Count > 1;
                updating = false;
                UpdatePreview();
            }

            async void ApplyFrames(object? sender, uint start, uint sourceStart, uint length)
            {
                int revision = ++applyRevision;
                var speed = clip.SpeedProvider;
                uint effectiveLength;
                try
                {
                    effectiveLength = speed is IDirectSpeedVarianceProvider direct
                        ? (await direct.GetFrameMapAsync(length, clip.GetAvailableSourceLength(sourceStart))).Length
                        : ClipTiming.EffectiveDuration(length, speed, clip.GetAvailableSourceLength(sourceStart));
                }
                catch (Exception ex)
                {
                    errorLabel.Text = ex.Message;
                    errorLabel.IsVisible = true;
                    return;
                }
                if (revision != applyRevision || !ReferenceEquals(speed, clip.SpeedProvider) || (ulong)start + effectiveLength > uint.MaxValue || (ulong)sourceStart + length > uint.MaxValue) return;
                var old = (ReadStartFrame(), clip.relativeStartFrame, ReadTimingLength(clip));
                if (old == (start, sourceStart, length)) return;
                clip.relativeStartFrame = sourceStart;
                clip.lengthInFrame = length;
                clip.SetTimelineStart(start);
                clip.ApplySpeedRatio();
                SyncFields();
                Log($"Updated clip {clip.Id} timing: {old} -> {(start, sourceStart, length)}.");
                handler?.Invoke(sender, new PropertyPanelPropertyChangedEventArgs("timing", (start, sourceStart, length), old));
            }

            void ChangeLength(long delta)
            {
                if (!uint.TryParse(lengthEntry.Text, out var length)) return;
                uint max = uint.MaxValue;
                if (finite)
                {
                    if (!uint.TryParse(sourceEntry.Text, out var sourceStart) || sourceStart >= clip.maxFrameCount) return;
                    max = clip.maxFrameCount - sourceStart;
                }
                lengthEntry.Text = Math.Clamp((long)length + delta, 1, max).ToString();
            }

            void ApplyEntries(object? sender, EventArgs e)
                => RunPanelAction(() =>
            {
                if (TryReadFrames(out var start, out var sourceStart, out var length)) ApplyFrames(sender, start, sourceStart, length);
            });
            startEntry.TextChanged += (_, _) => RunPanelAction(() => UpdatePreview());
            sourceEntry.TextChanged += (_, _) => RunPanelAction(() => UpdatePreview());
            lengthEntry.TextChanged += (_, _) => RunPanelAction(() => UpdatePreview());
            applyBtn.Clicked += ApplyEntries;
            startEntry.Completed += ApplyEntries;
            sourceEntry.Completed += ApplyEntries;
            lengthEntry.Completed += ApplyEntries;
            trackPicker.SelectedIndexChanged += async (_, _) =>
            {
                if (updating || trackPicker.SelectedIndex < 0 || trackPicker.SelectedIndex >= compatibleTracks.Count) return;
                int targetTrack = compatibleTracks[trackPicker.SelectedIndex];
                if (clip.origTrack == targetTrack) return;
                if (!await page.MoveClipToTrackAsync(clip, targetTrack))
                {
                    SyncFields();
                }
            };

            if (!finite && (clip.origTrack ?? -1) >= DraftPage.SubTrackOffset)
            {
                bool hasOtherClipsInTrack = page.Clips.Values.Any(c => c is not null && c.Id != clip.Id
                    && c.ShouldDisplayInUI && !c.IsGhost && !c.IsShadow && c.origTrack == clip.origTrack);
                var extendSwitch = new Switch
                {
                    IsToggled = extendToWhole,
                    HorizontalOptions = LayoutOptions.End,
                    VerticalOptions = LayoutOptions.Center,
                    IsEnabled = !hasOtherClipsInTrack
                };
                extendSwitch.Toggled += (s, e) => RunPanelAction(() =>
                {
                    clip.ExtraData ??= new Dictionary<string, object>();
                    clip.ExtraData["ExtendToWholeDraft"] = e.Value;
                    fields.IsEnabled = !e.Value;
                    handler?.Invoke(s, new PropertyPanelPropertyChangedEventArgs("ExtendToWholeDraft", e.Value, extendToWhole));
                    extendToWhole = e.Value;
                });
                var row = new Grid
                {
                    ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
                    ColumnSpacing = 8,
                    Margin = new Thickness(0, 8, 0, 0)
                };
                row.Add(new Label
                {
                    Text = PPLocalizedResources.Timing_InfLength_ExtendToWholeDraft,
                    FontSize = 13,
                    VerticalOptions = LayoutOptions.Center
                }, 0, 0);
                row.Add(extendSwitch, 1, 0);
                stack.Children.Add(row);
                stack.Children.Add(new Label
                {
                    Text = hasOtherClipsInTrack ? PPLocalizedResources.Timing_InfLength_ExtendToWholeDraft_NotAvailable
                        : PPLocalizedResources.Timing_InfLength_ExtendToWholeDraft_Available,
                    FontSize = 11,
                    TextColor = hasOtherClipsInTrack ? Colors.Orange : Colors.Gray
                });
            }

            refresh = SyncFields;
            SyncFields();
            return new ScrollView { Content = stack };
        }
        #endregion

        #region speed and ratio

        private View BuildSpeedAndRatioTab(ClipElementUI clip, EventHandler<PropertyPanelPropertyChangedEventArgs> handler, out Action refresh)
        {
            clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();

            var ppb = new PropertyPanelBuilder();
            float fps = page.ProjectInfo.TargetFrameRate;
            var durationHintLabel = new Label { FontSize = 12, TextColor = Colors.Gray };
            int durationHintRevision = 0;
            async void UpdateDurationHint()
            {
                int revision = ++durationHintRevision;
                uint length = ReadTimingLength(clip);
                var speed = clip.SpeedProvider;
                try
                {
                    uint effectiveLength = speed is IDirectSpeedVarianceProvider direct
                        ? (await direct.GetFrameMapAsync(length, clip.AvailableSourceLength)).Length
                        : ClipTiming.EffectiveDuration(length, speed, clip.AvailableSourceLength);
                    if (revision != durationHintRevision || !ReferenceEquals(speed, clip.SpeedProvider)) return;
                    durationHintLabel.Text = fps > 0 ? PPLocalizedResources.SpeedAndRatio_Duration(length / (double)fps, effectiveLength / (double)fps) : string.Empty;
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (revision == durationHintRevision && ReferenceEquals(speed, clip.SpeedProvider)) durationHintLabel.Text = ex.Message;
                }
            }
            refresh = UpdateDurationHint;

            if (clip.SpeedProvider is null)
                ppb.AddText(new SingleLineLabel(PPLocalizedResources.SpeedAndRatio_None, 22));
            ppb.AddButton(Localized.Effect_Stage_SpeedVariance, (s, e) =>
            {
                clip.ExtraData["__EffectStageTab__"] = nameof(EffectStage.SpeedVariance);
                _ = page.Dispatcher.DispatchAsync(async () =>
                {
                    await page.RefreshPropertyPanelAsync(clip, keepTab: false);
                    page.SelectPropertyTab("effect");
                });
            });
            ppb.AddSeparator();
            UpdateDurationHint();
            ppb.AddCustomChild(durationHintLabel);

            return ppb.BuildWithScrollView();
        }

        #endregion
    }
}
