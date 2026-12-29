using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationPluginBase.Effect;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using Color = Microsoft.Maui.Graphics.Color;

namespace projectFrameCut.DraftStuff;

public partial class DraftEffectBindingView
{
    private sealed record StepValue(string Text, ImageSource? Image, bool Inactive);

    private sealed record StepInputPort(
        string Key,
        string Kind,
        string DisplayName,
        string TypeName,
        EffectArgumentFieldType FieldType,
        bool IsAnchor,
        EffectBindingPreviewValue Value,
        string? Source);

    private sealed record StepOutputPort(
        string Key,
        string DisplayName,
        EffectArgumentFieldType FieldType,
        EffectBindingPreviewValue Value);

    /// <summary>管线单步执行时被激活的一个节点，以及该步骤各接口的取值。</summary>
    private sealed class StepRecord
    {
        public required NodeViewModel Node;
        public Guid ProviderId;
        public string Title = "";
        public string SubTitle = "";
        public bool Inactive;
        public string? Error;
        public List<StepInputPort> Inputs = [];
        public List<StepOutputPort> Outputs = [];
    }

    private readonly List<StepRecord> _steps = [];
    private readonly List<(BoxView Box, Color Color, double Scale)> _stepPortRestore = [];
    private readonly List<(View View, double Opacity)> _stepOpacityRestore = [];
    private (Border Frame, Brush? Stroke, double Thickness)? _stepFrameRestore;
    private string? _stepError;
    private double _stepElapsedMs;
    private bool _stepDebugEnabled;
    private int _stepIndex = -1, _stepRunVersion;

    private void OnStepDebugToggleClicked(object? sender, EventArgs e) => ToggleStepDebug();

    private void ToggleStepDebug()
    {
        try { ToggleStepDebugCore(); }
        catch (Exception ex) { Log(ex, "Toggle single-step mode", this); }
    }

    private void ToggleStepDebugCore()
    {
        if (_stepDebugEnabled)
        {
            StopStepDebug();
            return;
        }
        if (_clip is null || _page is null || _nodes.Count == 0) return;

        // If the interactive Tryout overlay was open, cleanly close it first.
        if (EffectTryoutOverlay.IsVisible)
            CloseEffectTryout();

        EndPortConnection();
        StaticInputTooltip.IsVisible = false;
        _stepDebugEnabled = true;
        _stepError = null;
        _stepElapsedMs = 0;

        ConfigureOverlayForStepDebugMode();
        StepDebugToggleButton.BackgroundColor = Colors.CornflowerBlue;
        SetStatusText(Localized.Effect_StepDebug_Hint);
        Log($"Entered single-step execution mode for clip {_clip.Id}, stage {_stage}.");
        _ = RunStepDebugAsync();
    }

    private void ConfigureOverlayForStepDebugMode()
    {
        EnsureTryoutEventsHooked();
        DisposeTryoutOutputResources();
        _tryoutInputBindings.Clear();
        _tryoutInputPortLinks.Clear();
        _tryoutOutputPortLinks.Clear();
        _tryoutNodeInputPortViews.Clear();
        _tryoutNodeOutputPortViews.Clear();
        _tryoutCurrentInputs.Clear();
        _tryoutCurrentOutputs.Clear();
        DetachTryoutOutsidePointerHandler();

        // Hide interactive Tryout-only selectors & actions; show read-only step list & stepping controls.
        EffectTryoutStepListColumn.Width = new GridLength(DeviceInfo.Idiom == DeviceIdiom.Phone ? 150 : 220);
        EffectTryoutStepListContainer.IsVisible = true;
        EffectTryoutContextExpanderCard.IsVisible = false;
        EffectTryoutProviderExpanderCard.IsVisible = false;
        EffectTryoutRunButton.IsVisible = false;
        EffectTryoutApplyButton.IsVisible = false;
        StepDebugOverlayBar.IsVisible = true;
        SetTryoutExpanders(contextExpanded: false, providerExpanded: false);

        EffectTryoutInputsHeaderLabel.Text = Localized.EffectGroup_Input;
        EffectTryoutSummaryLabel.Text = Localized.Effect_Tryout_Outputs;
        EffectTryoutHintLabel.Text = Localized.Effect_StepDebug_Hint;
        StepDebugTitleLabel.Text = Localized.Effect_StepDebug_Title;
        StepDebugCounterLabel.Text = "0/0";
        StepPrevButton.IsEnabled = false;
        StepNextButton.IsEnabled = false;
        StepLastButton.IsEnabled = false;

        ShowTryoutError("");
        StepDebugListPanel.Children.Clear();
        EffectTryoutInputsPanel.Children.Clear();
        EffectTryoutOutputsPanel.Children.Clear();
        EffectTryoutNodeHost.Children.Clear();
        EffectTryoutNodeHost.Children.Add(new Label
        {
            Text = Localized.Effect_StepDebug_Running,
            TextColor = Colors.Gray,
            FontSize = 13,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        });
        EffectTryoutConnectionsLayer.Invalidate();
        EffectTryoutOverlay.IsVisible = true;
        ScheduleTryoutConnectionsRefresh();
    }

    private async Task RunStepDebugAsync()
    {
        if (!_stepDebugEnabled || _clip is null) return;
        var clip = _clip;
        int version = ++_stepRunVersion;
        PreviewBusyIndicator.IsVisible = PreviewBusyIndicator.IsRunning = true;
        EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = true;
        StepRunButton.IsEnabled = false;
        try
        {
            if (!_stepDebugEnabled || !ReferenceEquals(_clip, clip)) return;
            await GeneratePreviews();
        }
        catch (Exception ex)
        {
            if (version == _stepRunVersion)
            {
                _stepError = ex.Message;
                SetStatusText(ex.Message);
            }
        }
        finally
        {
            if (_previewCts is null) PreviewBusyIndicator.IsVisible = PreviewBusyIndicator.IsRunning = false;
            if (version == _stepRunVersion)
            {
                EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = false;
                StepRunButton.IsEnabled = true;
            }
            if (version == _stepRunVersion && _stepDebugEnabled && ReferenceEquals(_clip, clip))
            {
                _stepIndex = _steps.Count > 0 ? 0 : -1;
                UpdateStepDebugUI();
                if (_stepIndex >= 0) EnsureStepNodeVisible(_steps[0].Node);
                Log($"Captured {_steps.Count} single-step records for clip {clip.Id}.");
            }
        }
    }

    private void StopStepDebug()
    {
        try
        {
            bool active = _stepDebugEnabled || _steps.Count > 0;
            _stepRunVersion++;
            _stepDebugEnabled = false;
            _steps.Clear();
            if (active) _previewCts?.Cancel();
            _stepError = null;
            _stepElapsedMs = 0;
            _stepIndex = -1;
            ClearStepHighlightVisuals();
            if (!active) return;

            DisposeTryoutOutputResources();
            _tryoutInputPortLinks.Clear();
            _tryoutOutputPortLinks.Clear();
            _tryoutNodeInputPortViews.Clear();
            _tryoutNodeOutputPortViews.Clear();
            StepDebugToggleButton.ClearValue(Button.BackgroundColorProperty);
            StepDebugListPanel.Children.Clear();
            EffectTryoutInputsPanel.Children.Clear();
            EffectTryoutOutputsPanel.Children.Clear();
            EffectTryoutNodeHost.Children.Clear();
            EffectTryoutConnectionsLayer.Invalidate();
            StepDebugCounterLabel.Text = "";
            StepDebugTitleLabel.Text = Localized.Effect_StepDebug_Title;
            EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = false;
            StepRunButton.IsEnabled = true;
            ShowTryoutError("");
            ConfigureOverlayForTryoutMode();
            EffectTryoutOverlay.IsVisible = false;
        }
        catch (Exception ex) { Log(ex, "Stop single-step mode", this); }
    }

    private void BeginStepRecording()
    {
        ClearStepHighlightVisuals();
        _stepError = null;
        _stepElapsedMs = 0;
        _stepIndex = -1;
        _steps.Clear();
    }

    private static ImageSource? StepImage(byte[] png) => png.Length == 0 ? null
        : ImageSource.FromStream(() => new MemoryStream(png, writable: false));

    private static StepValue ReadStepValue(EffectBindingPreviewValue value) => new(
        value.Inactive ? Localized.Effect_StepDebug_Inactive : value.IsVector ? Localized.Effect_VectorContentType : value.Text,
        StepImage(value.Png), value.Inactive);

    private static EffectTryoutOutputValue ToTryoutValue(string key, string displayName, EffectBindingPreviewValue value, string? fallbackFieldType = null)
    {
        string fieldType = !string.IsNullOrWhiteSpace(value.FieldType) ? value.FieldType : (fallbackFieldType ?? "");
        string valueKind = !string.IsNullOrWhiteSpace(value.ValueKind)
            ? value.ValueKind
            : !string.IsNullOrWhiteSpace(value.Error) ? "Error"
            : value.Inactive ? "Inactive"
            : value.IsVector ? "VectorPicture"
            : value.Png is { Length: > 0 } ? "Picture"
            : value.AudioWav is { Length: > 0 } ? "AudioSample"
            : "Scalar";
        string text = value.Inactive
            ? Localized.Effect_StepDebug_Inactive
            : value.IsVector && string.IsNullOrWhiteSpace(value.Text)
                ? Localized.Effect_VectorContentType
                : value.Text;
        return new EffectTryoutOutputValue
        {
            FieldId = key,
            DisplayName = displayName,
            FieldType = fieldType,
            ValueKind = valueKind,
            Text = text,
            JsonValue = value.JsonValue ?? "",
            Png = value.Png ?? [],
            ImageWidth = value.ImageWidth,
            ImageHeight = value.ImageHeight,
            Inactive = value.Inactive,
            IsVector = value.IsVector,
            Error = value.Error,
            AudioWav = value.AudioWav ?? [],
        };
    }

    private void FinishStepRecording(EffectBindingPreviewResponse response)
    {
        _steps.Clear();
        _stepError = response.Error;
        _stepElapsedMs = response.ElapsedMilliseconds;

        if (_inputNode is { } input && response.Sources.TryGetValue("input", out var source))
        {
            var outputType = input.OutputPorts.FirstOrDefault()?.FieldType ?? EffectArgumentFieldType.IPicture;
            _steps.Add(new StepRecord
            {
                Node = input,
                ProviderId = input.Provider?.Id ?? IEffectProvider.InputAnchorGUID,
                Title = input.DisplayName,
                SubTitle = ContentSourceName,
                Outputs = [new StepOutputPort(EffectProviderAnchorExtensions.InputKey, Localized.Effect_StepDebug_Content, outputType, source)],
            });
        }

        if (_nodes.Values.FirstOrDefault(n => n.Provider is MixtureSourceProvider { IsUnder: true }) is { } underNode
            && response.Sources.TryGetValue("under", out var underSource))
        {
            var outputType = underNode.OutputPorts.FirstOrDefault()?.FieldType ?? EffectArgumentFieldType.IPicture;
            _steps.Add(new StepRecord
            {
                Node = underNode,
                ProviderId = underNode.Provider!.Id,
                Title = underNode.DisplayName,
                SubTitle = ContentSourceName,
                Outputs = [new StepOutputPort(EffectProviderAnchorExtensions.OutputKey, Localized.Effect_StepDebug_Content, outputType, underSource)],
            });
        }

        foreach (var recorded in response.Steps)
        {
            NodeViewModel? node = recorded.NodeId != Guid.Empty
                ? _nodes.GetValueOrDefault(recorded.NodeId)
                : recorded.ProviderId != Guid.Empty
                    ? VisiblePortNode(recorded.ProviderId)
                    : _mixturePlaceholder is { } placeholder && string.Equals(recorded.TypeName, placeholder.TypeName, StringComparison.Ordinal)
                        ? _nodes.GetValueOrDefault(placeholder.Id)
                        : null;
            if (node is null || node.Kind is NodeKind.Input or NodeKind.Output) continue;
            var provider = _clip?.EffectProviders?.GetValueOrDefault(recorded.ProviderId)
                ?? (recorded.ProviderId == Guid.Empty && node.Provider?.Id == MixturePlaceholderId ? node.Provider : null)
                ?? node.Provider;
            var typeLabel = provider?.TypeName
                ?? (!string.IsNullOrWhiteSpace(recorded.TypeName) ? recorded.TypeName : null)
                ?? node.Group?.Name
                ?? "?";
            var step = new StepRecord
            {
                Node = node,
                ProviderId = recorded.ProviderId != Guid.Empty ? recorded.ProviderId : node.Provider?.Id ?? Guid.Empty,
                Title = node.DisplayName,
                SubTitle = $"{typeLabel} · {EffectStageUI.Name(_stage)}",
                Inactive = recorded.Inactive || (recorded.Outputs.Count > 0 && recorded.Outputs.Values.All(v => v.Inactive)),
                Error = recorded.Error,
            };

            // Collect parameter inputs before anchor inputs so the left column matches the node card's top-to-bottom port order.
            foreach (var (port, kind, isAnchor) in node.ParamPorts.Select(p => (p, Localized.Transform_Parameters, false))
                .Concat(node.InputPorts.Select(p => (p, Localized.EffectGroup_Input, true))))
            {
                if (node.Group is not null && port.Id != recorded.ProviderId) continue;
                if (!recorded.Inputs.TryGetValue(port.Key, out var value)) continue;
                string? boundTo = null;
                if (provider is not null && TryGetPortBindingSource(provider, port.Key, out var sourceId))
                    boundTo = GetBoundSourceDisplayName(provider, sourceId);
                else if (!string.IsNullOrWhiteSpace(value.SourceId) && provider is not null)
                    boundTo = GetBoundSourceDisplayName(provider, value.SourceId);

                step.Inputs.Add(new StepInputPort(
                    port.Key,
                    kind,
                    port.DisplayName,
                    PortTypeHelper.HumanizeTypeName(port.FieldType, port.TypeContract),
                    port.FieldType,
                    isAnchor,
                    value,
                    boundTo));
            }

            foreach (var (field, value) in recorded.Outputs)
            {
                var matchingPort = node.OutputPorts.FirstOrDefault(p => p.Key == field && (node.Group is null || p.Id == recorded.ProviderId))
                    ?? (recorded.Outputs.Count == 1 ? node.OutputPorts.FirstOrDefault() : null);
                var displayName = matchingPort?.DisplayName
                    ?? (provider is null ? Localized.Effect_StepDebug_Content : EffectProviderUIHelper.FieldName(provider, field, false, field));
                var fieldType = matchingPort?.FieldType ?? ParseOutputFieldType(value.FieldType, value.ValueKind);
                step.Outputs.Add(new StepOutputPort(matchingPort?.Key ?? field, displayName, fieldType, value));
            }

            _steps.Add(step);
        }

        if (_outputNode is { } output && response.Sources.TryGetValue("output", out var result))
        {
            var outputType = output.InputPorts.FirstOrDefault()?.FieldType ?? EffectArgumentFieldType.IPicture;
            _steps.Add(new StepRecord
            {
                Node = output,
                ProviderId = output.Provider?.Id ?? IEffectProvider.OutputAnchorGUID,
                Title = output.DisplayName,
                SubTitle = ContentOutputName,
                Outputs = [new StepOutputPort("content", Localized.Effect_StepDebug_Content, outputType, result)],
            });
        }

        _stepIndex = _steps.Count > 0 ? 0 : -1;
        UpdateStepDebugUI();
    }

    // ── Stepping UI ──────────────────────────────────────────────────────

    private void OnStepPrevClicked(object? sender, EventArgs e) => GoToStep(_stepIndex - 1);
    private void OnStepNextClicked(object? sender, EventArgs e) => GoToStep(_stepIndex + 1);
    private void OnStepLastClicked(object? sender, EventArgs e) => GoToStep(_steps.Count - 1);
    private void OnStepRunClicked(object? sender, EventArgs e) => _ = RunStepDebugAsync();

    private void GoToStep(int index)
    {
        try
        {
            if (_steps.Count == 0) return;
            _stepIndex = Math.Clamp(index, 0, _steps.Count - 1);
            UpdateStepDebugUI();
            EnsureStepNodeVisible(_steps[_stepIndex].Node);
        }
        catch (Exception ex) { Log(ex, "Move to single-step index", this); }
    }

    private void UpdateStepDebugUI()
    {
        if (!_stepDebugEnabled) return;
        try { UpdateStepDebugUICore(); }
        catch (Exception ex) { Log(ex, "Update single-step overlay", this); }
    }

    private void UpdateStepDebugUICore()
    {
        DisposeTryoutOutputResources();
        StepDebugListPanel.Children.Clear();
        EffectTryoutInputsPanel.Children.Clear();
        EffectTryoutOutputsPanel.Children.Clear();
        EffectTryoutNodeHost.Children.Clear();
        _tryoutInputPortLinks.Clear();
        _tryoutOutputPortLinks.Clear();
        _tryoutNodeInputPortViews.Clear();
        _tryoutNodeOutputPortViews.Clear();

        EffectTryoutHintLabel.Text = Localized.Effect_StepDebug_Hint;
        bool has = _stepIndex >= 0 && _stepIndex < _steps.Count;
        StepDebugCounterLabel.Text = has ? $"{_stepIndex + 1}/{_steps.Count}" : $"0/{_steps.Count}";
        StepPrevButton.IsEnabled = has && _stepIndex > 0;
        StepNextButton.IsEnabled = has && _stepIndex < _steps.Count - 1;
        StepLastButton.IsEnabled = has && _stepIndex < _steps.Count - 1;
        StepDebugTitleLabel.Text = has
            ? $"{Localized.Effect_StepDebug_Title} · {_stepIndex + 1}/{_steps.Count}"
            : Localized.Effect_StepDebug_Title;
        EffectTryoutSummaryLabel.Text = _stepElapsedMs > 0
            ? $"{Localized.Effect_Tryout_Outputs} · {_stepElapsedMs:0.0} ms"
            : Localized.Effect_Tryout_Outputs;

        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(_stepError)) errors.Add(_stepError);
        if (has && !string.IsNullOrWhiteSpace(_steps[_stepIndex].Error) && !errors.Contains(_steps[_stepIndex].Error!))
            errors.Add(_steps[_stepIndex].Error!);
        ShowTryoutError(string.Join(Environment.NewLine, errors));

        if (!has)
        {
            EffectTryoutNodeHost.Children.Add(new Label
            {
                Text = Localized.Effect_StepDebug_Empty,
                TextColor = Colors.Gray,
                FontSize = 13,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                LineBreakMode = LineBreakMode.WordWrap,
            });
            ClearStepHighlightVisuals();
            EffectTryoutConnectionsLayer.Invalidate();
            return;
        }

        var step = _steps[_stepIndex];
        BuildStepList();
        BuildStepOverlayWorkspace(step);
        ApplyStepHighlight(step);
        ScheduleTryoutConnectionsRefresh();
    }

    private void BuildStepList()
    {
        Border? selectedRow = null;
        for (int i = 0; i < _steps.Count; i++)
        {
            int index = i;
            var step = _steps[i];
            bool selected = i == _stepIndex;
            var rawSummary = step.Outputs.FirstOrDefault()?.Value is { } outVal ? ReadStepValue(outVal).Text : "";
            var summary = rawSummary.ReplaceLineEndings(" ");
            if (summary.Length > 26) summary = summary[..26] + "…";
            var row = new Border
            {
                BackgroundColor = selected ? Color.FromArgb("#233640") : Colors.Transparent,
                Stroke = selected ? Color.FromArgb("#00E5FF") : Colors.Transparent,
                StrokeThickness = selected ? 1 : 0,
                StrokeShape = new RoundRectangle { CornerRadius = 4 },
                Padding = new Thickness(6, 4),
                Content = new Label
                {
                    Text = string.IsNullOrWhiteSpace(summary) ? $"{i + 1}. {step.Title}" : $"{i + 1}. {step.Title} · {summary}",
                    FontSize = 11,
                    TextColor = selected ? Color.FromArgb("#00E5FF") : step.Inactive ? Colors.OrangeRed : Colors.LightGray,
                    LineBreakMode = LineBreakMode.TailTruncation,
                },
            };
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => GoToStep(index);
            row.GestureRecognizers.Add(tap);
            StepDebugListPanel.Children.Add(row);
            if (selected) selectedRow = row;
        }
        if (selectedRow is not null)
            Dispatcher.Dispatch(() => ScrollStepListTo(selectedRow));
    }

    /// <summary>
    /// 用坐标滚动把当前步骤滚到列表中间。不用 ScrollToAsync(Element, ScrollToPosition, bool)：
    /// 该方法在 Windows 上会对元素归属做校验并同步抛 ArgumentException，异常从 Dispatcher 回调逃逸会直接终止进程。
    /// </summary>
    private void ScrollStepListTo(Border row)
    {
        try
        {
            double viewport = StepDebugListScroll.Height;
            double y = row.Y;
            if (viewport <= 0 || y <= 0) return;
            double rowHeight = row.Height > 0 ? row.Height : 24;
            double target = Math.Max(0, y - Math.Max(0, (viewport - rowHeight) / 2));
            var task = StepDebugListScroll.ScrollToAsync(0, target, false);
            if (task is not null)
                _ = task.ContinueWith(t => Log(t.Exception!.GetBaseException(), "Scroll single-step list", this),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex) { Log(ex, "Scroll single-step list", this); }
    }

    private void BuildStepOverlayWorkspace(StepRecord step)
    {
        // ── Left column: Read-only input cards ────────────────────────────
        if (step.Inputs.Count == 0)
        {
            EffectTryoutInputsPanel.Children.Add(new Label
            {
                Text = "-",
                TextColor = Colors.Gray,
                FontSize = 12,
            });
        }
        else
        {
            foreach (var input in step.Inputs)
            {
                var tryoutVal = ToTryoutValue(input.Key, input.DisplayName, input.Value, input.TypeName);
                string? badge = !string.IsNullOrWhiteSpace(input.Source)
                    ? $"{Localized.Effect_EndpointSource}: {input.Source}"
                    : null;
                string typeMeta = string.IsNullOrWhiteSpace(input.TypeName)
                    ? $"{input.Kind} · {input.Key}"
                    : $"{input.Kind} · {input.TypeName}";
                var card = BuildTryoutValueCard(input.Key, input.DisplayName, tryoutVal, badge, typeMeta, badge);
                var portColor = PortTypeHelper.GetTypeColor(input.FieldType);
                _tryoutInputPortLinks.Add(new TryoutPortLink(input.Key, card, portColor));
                EffectTryoutInputsPanel.Children.Add(card);
            }
        }

        // ── Center column: Actual node card (read-only) ───────────────────
        var paramInputs = step.Inputs
            .Where(i => !i.IsAnchor)
            .Select(i => (i.Key, i.DisplayName, PortTypeHelper.GetTypeColor(i.FieldType), i.FieldType))
            .ToList();
        var anchorInputs = step.Inputs
            .Where(i => i.IsAnchor)
            .Select(i => (i.Key, i.DisplayName, PortTypeHelper.GetTypeColor(i.FieldType), i.FieldType))
            .ToList();
        var outputs = step.Outputs
            .Select(o => (o.Key, o.DisplayName, PortTypeHelper.GetTypeColor(o.FieldType), o.FieldType))
            .ToList();

        var accent = step.Inactive ? Color.FromArgb("#FF5252") : Color.FromArgb("#00E5FF");
        string subtitle = step.Inactive
            ? $"{step.SubTitle} · {Localized.Effect_StepDebug_InactiveNode}"
            : step.SubTitle;
        BuildOverlayNodeCard(step.Title, subtitle, paramInputs, anchorInputs, outputs, accent, 2.5);

        // ── Right column: Read-only output cards ──────────────────────────
        if (step.Outputs.Count == 0)
        {
            EffectTryoutOutputsPanel.Children.Add(new Label
            {
                Text = Localized.Effect_Tryout_NoOutputs,
                TextColor = Colors.Gray,
                FontSize = 12,
            });
        }
        else
        {
            foreach (var output in step.Outputs)
            {
                var tryoutVal = ToTryoutValue(output.Key, output.DisplayName, output.Value, output.FieldType.BaseType().ToString());
                var card = BuildTryoutValueCard(output.Key, output.DisplayName, tryoutVal);
                var portColor = PortTypeHelper.GetTypeColor(output.FieldType);
                _tryoutOutputPortLinks.Add(new TryoutPortLink(output.Key, card, portColor));
                EffectTryoutOutputsPanel.Children.Add(card);
            }
        }
    }

    // ── Highlighting ─────────────────────────────────────────────────────

    private void ApplyStepHighlight(StepRecord step)
    {
        ClearStepHighlightVisuals();
        var node = step.Node;
        if (node.View is null || _nodes.GetValueOrDefault(node.Id) != node) return;
        var accent = step.Inactive ? Color.FromArgb("#FF5252") : Color.FromArgb("#00E5FF");
        foreach (var other in _nodes.Values)
        {
            if (other.View is null) continue;
            _stepOpacityRestore.Add((other.View, other.View.Opacity));
            other.View.Opacity = other == node ? 1 : 0.4;
        }
        if (node.Frame is { } frame)
        {
            _stepFrameRestore = (frame, frame.Stroke, frame.StrokeThickness);
            frame.Stroke = accent;
            frame.StrokeThickness = 4;
        }
        HighlightStepPorts(node, node.InputPorts, node.InputPortViews, step.ProviderId, step.Inactive ? accent : Color.FromArgb("#FFD54F"));
        HighlightStepPorts(node, node.ParamPorts, node.ParamPortViews, step.ProviderId, step.Inactive ? accent : Color.FromArgb("#FFD54F"));
        HighlightStepPorts(node, node.OutputPorts, node.OutputPortViews, step.ProviderId, accent);
        _stepFocusNode = node;
        ConnectionsLayer.Invalidate();
    }

    private void HighlightStepPorts(NodeViewModel node, List<NodePort> ports, List<View> views, Guid providerId, Color color)
    {
        for (int i = 0; i < views.Count && i < ports.Count; i++)
        {
            if (node.Group is not null && ports[i].Id != providerId) continue;
            if (views[i] is not BoxView box) continue;
            _stepPortRestore.Add((box, box.Color, box.Scale));
            box.Color = color;
            box.Scale = 1.6;
        }
    }

    private void ClearStepHighlightVisuals()
    {
        foreach (var (view, opacity) in _stepOpacityRestore) view.Opacity = opacity;
        _stepOpacityRestore.Clear();
        if (_stepFrameRestore is { } frame && frame.Frame is { } border)
        {
            border.Stroke = frame.Stroke;
            border.StrokeThickness = frame.Thickness;
        }
        _stepFrameRestore = null;
        foreach (var (box, color, scale) in _stepPortRestore)
        {
            box.Color = color;
            box.Scale = scale;
        }
        _stepPortRestore.Clear();
        if (_stepFocusNode is not null)
        {
            _stepFocusNode = null;
            ConnectionsLayer.Invalidate();
        }
    }

    /// <summary>把执行焦点节点移到画布可见区域，方便退出叠层后直接观察。</summary>
    private void EnsureStepNodeVisible(NodeViewModel node)
    {
        try
        {
            if (_closing || _isDraggingNodeOrPort || node.View is null) return;
            double width = ConnectionsLayer.Width, height = ConnectionsLayer.Height;
            if (width <= 0 || height <= 0) return;
            double scale = NodesContainer.Scale;
            double left = node.X * scale + NodesContainer.TranslationX;
            double top = node.Y * scale + NodesContainer.TranslationY;
            double w = Math.Max(node.Width, NodeDefaultWidth) * scale;
            double h = Math.Max(node.BodyHeight, NodeDefaultHeight) * scale;
            if (left >= 12 && top >= 44 && left + w <= width - 12 && top + h <= height - 12) return;
            NodesContainer.TranslationX = width / 2 - (node.X + node.Width / 2) * scale;
            NodesContainer.TranslationY = height / 2 - (node.Y + node.BodyHeight / 2) * scale;

            ConnectionsLayer.Invalidate();
            SaveViewTransform();
        }
        catch (Exception ex) { Log(ex, "Focus single-step node", this); }
    }
}
