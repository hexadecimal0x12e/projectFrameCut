using LocalizedResources;
using projectFrameCut.Controls;
using projectFrameCut.Render.Diagnostics;

namespace projectFrameCut.Setting.SettingPages;

public partial class RenderDiagnosticPage : ContentPage
{
    private readonly FrameTimingChartDrawable _frameTimingDrawable = new();
    private readonly StageShareDrawable _stageShareDrawable = new();
    private readonly StageRankingDrawable _stageRankingDrawable = new();
    private readonly LineSeriesChartDrawable _schedulingDrawable = new();
    private readonly LineSeriesChartDrawable _resourceDrawable = new();

    private CancellationTokenSource? _loadCts;
    private IReadOnlyList<RenderDiagnosticSessionInfo> _sessions = [];
    private IReadOnlyList<RenderDiagnosticFrame> _frames = [];
    private bool _suppressPickerChange;
    private int _currentFramePos = -1;

    public RenderDiagnosticPage()
    {
        InitializeComponent();

        _frameTimingDrawable.EmptyText = Localized.RenderDiagnostic_NoSamples;
        _stageShareDrawable.EmptyText = Localized.RenderDiagnostic_NoStages;
        _stageRankingDrawable.EmptyText = Localized.RenderDiagnostic_NoStages;
        _schedulingDrawable.EmptyText = Localized.RenderDiagnostic_NoSamples;
        _resourceDrawable.EmptyText = Localized.RenderDiagnostic_NoSamples;

        FrameTimingChart.Drawable = _frameTimingDrawable;
        StageShareChart.Drawable = _stageShareDrawable;
        StageRankingChart.Drawable = _stageRankingDrawable;
        SchedulingChart.Drawable = _schedulingDrawable;
        ResourceChart.Drawable = _resourceDrawable;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadSessionsAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        CancelActiveLoad();
    }

    private void CancelActiveLoad()
    {
        var cts = Interlocked.Exchange(ref _loadCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch { }
        cts.Dispose();
    }

    private async void OnRefreshClicked(object sender, EventArgs e)
    {
        await LoadSessionsAsync();
    }

    private async Task LoadSessionsAsync()
    {
        CancelActiveLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var token = cts.Token;

        SetBusy(true);
        try
        {
            string root = RenderDiagnostics.GetDefaultRoot(MauiProgram.DataPath);
            var sessions = await Task.Run(() => RenderDiagnosticStore.ListSessionsAsync(root, token), token);
            if (token.IsCancellationRequested) return;

            _sessions = sessions;
            _suppressPickerChange = true;
            SessionPicker.ItemsSource = sessions.Select(FormatSessionItem).ToList();
            if (sessions.Count > 0)
            {
                SessionPicker.SelectedIndex = 0;
                EmptyStateCard.IsVisible = false;
            }
            else
            {
                SessionPicker.SelectedIndex = -1;
                EmptyStateCard.IsVisible = true;
                DetailsContainer.IsVisible = false;
            }
            _suppressPickerChange = false;

            if (sessions.Count > 0)
            {
                await LoadSessionDetailAsync(sessions[0], token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, "Load render diagnostic sessions", this);
            EmptyStateCard.IsVisible = true;
            DetailsContainer.IsVisible = false;
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                SetBusy(false);
            }
        }
    }

    private async void OnSessionSelectionChanged(object sender, EventArgs e)
    {
        if (_suppressPickerChange) return;
        int index = SessionPicker.SelectedIndex;
        if (index < 0 || index >= _sessions.Count) return;

        CancelActiveLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        SetBusy(true);
        try
        {
            await LoadSessionDetailAsync(_sessions[index], cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, "Load render diagnostic session", this);
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts)) SetBusy(false);
        }
    }

    private async Task LoadSessionDetailAsync(RenderDiagnosticSessionInfo info, CancellationToken token)
    {
        var manifest = await Task.Run(() => RenderDiagnosticStore.ReadManifestAsync(info.Directory, token), token);
        var frames = await Task.Run(() => RenderDiagnosticStore.ReadFramesAsync(info.Directory, token), token);
        if (token.IsCancellationRequested) return;

        if (manifest is null)
        {
            DetailsContainer.IsVisible = false;
            EmptyStateCard.IsVisible = true;
            return;
        }

        _frames = frames;
        _currentFramePos = -1;

        RenderSummary(manifest);
        RenderFrameTimingChart(manifest, frames);
        RenderStageCharts(manifest);
        RenderSampleCharts(manifest);
        ConfigureFrameSlider(frames);

        EmptyStateCard.IsVisible = false;
        DetailsContainer.IsVisible = true;
    }

    private void RenderSummary(RenderDiagnosticManifest manifest)
    {
        var s = manifest.Summary;
        var opt = manifest.RenderOptions;

        SummaryProjectLabel.Text = string.IsNullOrWhiteSpace(manifest.ProjectName) ? manifest.SessionId : manifest.ProjectName;

        StatusLabel.Text = FormatStatus(manifest.Status);
        StatusBadge.BackgroundColor = manifest.Status switch
        {
            RenderDiagnosticStatus.Completed => Color.FromArgb("#10B981"),
            RenderDiagnosticStatus.Cancelled => Color.FromArgb("#F59E0B"),
            RenderDiagnosticStatus.Failed => Color.FromArgb("#EF4444"),
            _ => Color.FromArgb("#3B82F6"),
        };

        if (!string.IsNullOrWhiteSpace(manifest.Error))
        {
            SummaryErrorLabel.Text = $"{Localized.RenderDiagnostic_Summary_Error}: {manifest.Error}";
            SummaryErrorLabel.IsVisible = true;
        }
        else
        {
            SummaryErrorLabel.IsVisible = false;
        }

        MetricTotalTime.Text = FormatDurationMs(s.TotalMs);
        MetricFrames.Text = $"{s.CompletedFrames}/{s.TotalFrames}";
        MetricAvgFps.Text = s.AverageFps > 0 ? $"{s.AverageFps:F2}" : "--";
        MetricLowFps.Text = s.OnePercentLowFps > 0 ? $"{s.OnePercentLowFps:F2}" : "--";
        MetricAvgFrame.Text = s.AverageFrameMs > 0 ? $"{s.AverageFrameMs:F2} ms" : "--";
        MetricPercentiles.Text = $"P50 {s.MedianFrameMs:F1} / P90 {s.P90FrameMs:F1} / P99 {s.P99FrameMs:F1} ms";
        MetricAvgPrepare.Text = s.AveragePrepareMs > 0 ? $"{s.AveragePrepareMs:F2} ms" : "--";

        var tags = new List<string>
        {
            $"{opt.TargetWidth}x{opt.TargetHeight}",
            opt.UseHDR ? "HDR" : "SDR",
            opt.Use16Bit ? "16-bit" : "8-bit",
            opt.EnableDeferredComposition ? "Deferred" : "Immediate",
            $"Threads: {opt.MaxThreads}",
        };
        if (manifest.ChunkCount > 1) tags.Add($"Chunk {manifest.ChunkIndex + 1}/{manifest.ChunkCount}");
        if (!string.IsNullOrWhiteSpace(opt.VideoCodec)) tags.Add(opt.VideoCodec);
        SummaryConfigLabel.Text = string.Join(" · ", tags);

        SummaryPipelineLabel.Text = string.IsNullOrWhiteSpace(s.PipelineInfo) ? string.Empty : s.PipelineInfo;
        SummaryPipelineLabel.IsVisible = !string.IsNullOrWhiteSpace(s.PipelineInfo);
    }

    private void RenderFrameTimingChart(RenderDiagnosticManifest manifest, IReadOnlyList<RenderDiagnosticFrame> frames)
    {
        _frameTimingDrawable.Frames = frames;
        _frameTimingDrawable.AverageRenderMs = manifest.Summary.AverageFrameMs;
        FrameTimingChart.Invalidate();
    }

    private void RenderStageCharts(RenderDiagnosticManifest manifest)
    {
        var categories = manifest.Summary.StageCategories;
        bool hasStages = categories.Count > 0 && categories.Any(c => c.TotalSelfMs > 0);
        NoStageSummaryLabel.IsVisible = !hasStages;
        StageChartsContainer.IsVisible = hasStages;

        _stageShareDrawable.Categories = categories;
        _stageRankingDrawable.Categories = categories;
        StageShareChart.Invalidate();
        StageRankingChart.Invalidate();

        StageLegendContainer.Children.Clear();
        if (!hasStages) return;

        int i = 0;
        foreach (var cat in categories.OrderByDescending(c => c.TotalSelfMs).Take(10))
        {
            var color = RenderDiagChartPalette.Slices[i < 5 ? i : RenderDiagChartPalette.Slices.Length - 1];
            var row = new Grid
            {
                ColumnDefinitions = [new ColumnDefinition(14), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
                ColumnSpacing = 8,
            };
            if (i % 2 == 0) row.BackgroundColor = Color.FromArgb("#20808080");
            row.Add(new BoxView { Color = color, WidthRequest = 10, HeightRequest = 10, CornerRadius = 2, VerticalOptions = LayoutOptions.Center }, 0);
            row.Add(new Label { Text = cat.Category, FontSize = 12, LineBreakMode = LineBreakMode.TailTruncation, VerticalOptions = LayoutOptions.Center }, 1);
            row.Add(new Label
            {
                Text = $"{cat.Share:P1} · self avg {cat.AvgSelfMs:F2}ms · inc avg {cat.AvgInclusiveMs:F2}ms",
                FontSize = 11,
                TextColor = RenderDiagChartPalette.MutedTextColor,
                VerticalOptions = LayoutOptions.Center,
            }, 2);
            StageLegendContainer.Children.Add(row);
            i++;
        }
    }

    private void RenderSampleCharts(RenderDiagnosticManifest manifest)
    {
        var samples = manifest.Samples;
        bool hasSamples = samples.Count > 0;
        NoSamplesLabel.IsVisible = !hasSamples;
        SamplesChartsContainer.IsVisible = hasSamples;

        PeakWorkersLabel.Text = $"{Localized.RenderDiagnostic_Legend_PeakWorkers}: {manifest.Summary.PeakActiveWorkers}/{manifest.Summary.PeakAliveWorkers}";
        PeakCacheLabel.Text = $"{Localized.RenderDiagnostic_Legend_PeakCache}: {manifest.Summary.PeakCachedClips}";

        if (!hasSamples)
        {
            _schedulingDrawable.Series = [];
            _resourceDrawable.Series = [];
            SchedulingChart.Invalidate();
            ResourceChart.Invalidate();
            return;
        }

        string endLabel = FormatDurationMs(samples[^1].ElapsedMs);

        _schedulingDrawable.XStartLabel = "0s";
        _schedulingDrawable.XEndLabel = endLabel;
        _schedulingDrawable.Unit = "fps";
        _schedulingDrawable.Series =
        [
            new ChartLineSeries(Localized.RenderDiagnostic_Series_Fps, RenderDiagChartPalette.FpsLine, samples.Select(s => s.Fps).ToArray()),
        ];
        SchedulingChart.Invalidate();

        const double mib = 1024.0 * 1024.0;
        _resourceDrawable.XStartLabel = "0s";
        _resourceDrawable.XEndLabel = endLabel;
        _resourceDrawable.Unit = "MiB";
        _resourceDrawable.Series =
        [
            new ChartLineSeries(Localized.RenderDiagnostic_Series_Memory, RenderDiagChartPalette.WorkingSetLine, samples.Select(s => s.WorkingSetBytes / mib).ToArray()),
            new ChartLineSeries(Localized.RenderDiagnostic_Series_GcHeap, RenderDiagChartPalette.GcHeapLine, samples.Select(s => s.GcHeapBytes / mib).ToArray()),
            new ChartLineSeries(Localized.RenderDiagnostic_Series_Buffered, RenderDiagChartPalette.BufferedLine, samples.Select(s => s.BufferedBytes / mib).ToArray()),
        ];
        ResourceChart.Invalidate();
    }

    private void ConfigureFrameSlider(IReadOnlyList<RenderDiagnosticFrame> frames)
    {
        if (frames.Count == 0)
        {
            FrameSlider.IsEnabled = false;
            FrameSlider.Maximum = 0;
            FrameSlider.Value = 0;
            FrameSliderValueLabel.Text = "--";
            FrameMetricsLabel.Text = string.Empty;
            FrameClipsContainer.Children.Clear();
            FrameStagesContainer.Children.Clear();
            FrameStepsContainer.Children.Clear();
            NoFrameClipsLabel.IsVisible = true;
            NoFrameStagesLabel.IsVisible = true;
            NoFrameStepsLabel.IsVisible = true;
            return;
        }

        FrameSlider.IsEnabled = frames.Count > 1;
        FrameSlider.Minimum = 0;
        FrameSlider.Maximum = Math.Max(1, frames.Count - 1);
        FrameSlider.Value = 0;
        ShowFrameDetail(0);
    }

    private void OnFrameSliderValueChanged(object sender, ValueChangedEventArgs e)
    {
        if (_frames.Count == 0) return;
        int pos = Math.Clamp((int)Math.Round(e.NewValue), 0, _frames.Count - 1);
        if (pos == _currentFramePos) return;
        ShowFrameDetail(pos);
    }

    private void ShowFrameDetail(int pos)
    {
        _currentFramePos = pos;
        var frame = _frames[pos];
        FrameSliderValueLabel.Text = $"#{frame.FrameIndex}";
        FrameMetricsLabel.Text =
            $"Frame {frame.FrameIndex} · {(frame.Succeeded ? "OK" : "ABORT")} · " +
            $"Total {FmtMs(frame.TotalMs)} · Prepare {FmtMs(frame.PrepareMs)} · Render {FmtMs(frame.RenderMs)} · " +
            $"Compose {FmtMs(frame.CompositionMs)} · Write {FmtMs(frame.WriteMs)} · Dirty {FmtMs(frame.DirtyMs)}";

        FrameClipsContainer.Children.Clear();
        bool hasClips = frame.Clips.Count > 0;
        NoFrameClipsLabel.IsVisible = !hasClips;
        if (hasClips)
        {
            int i = 0;
            foreach (var clip in frame.Clips.OrderByDescending(c => c.ElapsedMs))
            {
                var row = new Grid
                {
                    ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
                    ColumnSpacing = 8,
                };
                if (i++ % 2 == 0) row.BackgroundColor = Color.FromArgb("#20808080");
                row.Add(new Label
                {
                    Text = string.IsNullOrWhiteSpace(clip.Name) ? clip.ClipId.ToString() : $"{clip.Name} ({clip.ClipId})",
                    FontSize = 12,
                    LineBreakMode = LineBreakMode.TailTruncation,
                }, 0);
                row.Add(new Label
                {
                    Text = $"{clip.ElapsedMs:F2} ms",
                    FontSize = 11,
                    TextColor = RenderDiagChartPalette.MutedTextColor,
                }, 1);
                FrameClipsContainer.Children.Add(row);
            }
        }

        FrameStagesContainer.Children.Clear();
        bool hasStages = frame.Stages.Count > 0;
        NoFrameStagesLabel.IsVisible = !hasStages;
        if (hasStages)
        {
            int i = 0;
            foreach (var stage in frame.Stages)
            {
                string prefix = stage.IsWorkerSum ? "[W] " : string.Empty;
                var row = new Grid
                {
                    ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
                    ColumnSpacing = 8,
                    Padding = new Thickness(Math.Min(stage.Depth, 8) * 14, 1, 0, 1),
                };
                if (i++ % 2 == 0) row.BackgroundColor = Color.FromArgb("#20808080");
                row.Add(new Label
                {
                    Text = $"{prefix}{stage.Name} ({stage.Category})",
                    FontSize = 12,
                    LineBreakMode = LineBreakMode.TailTruncation,
                    FontAttributes = stage.IsWorkerSum ? FontAttributes.Italic : FontAttributes.None,
                }, 0);
                row.Add(new Label
                {
                    Text = $"{stage.ElapsedMs:F2} ms (self {stage.SelfMs:F2}, ch={stage.ChildCount})",
                    FontSize = 11,
                    TextColor = RenderDiagChartPalette.MutedTextColor,
                }, 1);
                FrameStagesContainer.Children.Add(row);
            }
        }

        FrameStepsContainer.Children.Clear();
        bool hasSteps = frame.Steps.Count > 0;
        NoFrameStepsLabel.IsVisible = !hasSteps;
        if (hasSteps)
        {
            int i = 0;
            foreach (var step in frame.Steps)
            {
                string compactProps = string.IsNullOrWhiteSpace(step.PropertiesJson)
                    ? string.Empty
                    : (step.PropertiesJson.Length > 100 ? step.PropertiesJson[..97] + "..." : step.PropertiesJson);

                var stack = new VerticalStackLayout { Spacing = 1, Padding = new Thickness(6, 4) };
                var topRow = new Grid
                {
                    ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
                    ColumnSpacing = 8,
                };
                topRow.Add(new Label
                {
                    Text = $"[{step.Path}] {step.StepKey}",
                    FontSize = 12,
                    FontAttributes = FontAttributes.Bold,
                    LineBreakMode = LineBreakMode.TailTruncation,
                }, 0);
                topRow.Add(new Label
                {
                    Text = FmtMs(step.ElapsedMs),
                    FontSize = 11,
                    TextColor = RenderDiagChartPalette.MutedTextColor,
                }, 1);
                stack.Children.Add(topRow);

                if (!string.IsNullOrWhiteSpace(step.OperatorFullName))
                {
                    stack.Children.Add(new Label
                    {
                        Text = step.OperatorFullName,
                        FontSize = 11,
                        TextColor = RenderDiagChartPalette.MutedTextColor,
                        LineBreakMode = LineBreakMode.MiddleTruncation,
                    });
                }

                if (!string.IsNullOrEmpty(compactProps))
                {
                    stack.Children.Add(new Label
                    {
                        Text = compactProps,
                        FontSize = 11,
                        TextColor = RenderDiagChartPalette.MutedTextColor,
                        LineBreakMode = LineBreakMode.TailTruncation,
                    });
                }

                var border = new Border
                {
                    StrokeThickness = 1,
                    StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 6 },
                    Stroke = RenderDiagChartPalette.GridColor,
                    Content = stack,
                };
                if (i++ % 2 == 0) border.BackgroundColor = Color.FromArgb("#20808080");

                if (!string.IsNullOrWhiteSpace(step.PropertiesJson))
                {
                    string fullJson = step.PropertiesJson;
                    string title = $"{Localized.RenderDiagnostic_PropertiesTitle} - {step.StepKey}";
                    var tap = new TapGestureRecognizer();
                    tap.Tapped += async (_, _) => await DisplayAlertAsync(title, fullJson, Localized._OK);
                    border.GestureRecognizers.Add(tap);
                }

                FrameStepsContainer.Children.Add(border);
            }
        }
    }

    private void SetBusy(bool busy)
    {
        BusyOverlay.IsVisible = busy;
        RefreshButton.IsEnabled = !busy;
    }

    private static string FormatSessionItem(RenderDiagnosticSessionInfo info)
    {
        string time = info.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        string name = string.IsNullOrWhiteSpace(info.ProjectName) ? info.SessionId : info.ProjectName;
        string chunk = info.ChunkCount > 1 ? $" [C{info.ChunkIndex + 1}/{info.ChunkCount}]" : string.Empty;
        return $"{time} · {FormatStatus(info.Status)} · {FormatDurationMs(info.TotalMs)} · {info.FrameCount}f · {name}{chunk}";
    }

    private static string FormatStatus(RenderDiagnosticStatus status) => status switch
    {
        RenderDiagnosticStatus.Completed => Localized.RenderDiagnostic_Status_Completed,
        RenderDiagnosticStatus.Cancelled => Localized.RenderDiagnostic_Status_Cancelled,
        RenderDiagnosticStatus.Failed => Localized.RenderDiagnostic_Status_Failed,
        _ => status.ToString(),
    };

    private static string FormatDurationMs(double ms)
    {
        if (!double.IsFinite(ms) || ms <= 0) return "0ms";
        if (ms < 1000) return $"{ms:F0}ms";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.TotalMinutes >= 1 ? ts.ToString(@"mm\:ss\.f") : $"{ts.TotalSeconds:F2}s";
    }

    private static string FmtMs(double? ms) => ms is double v ? $"{v:F2} ms" : "--";
}
