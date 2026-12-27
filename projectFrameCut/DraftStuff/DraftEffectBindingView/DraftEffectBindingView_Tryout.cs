using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationPluginBase.Effect;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Globalization;
using System.Text.Json;
using Color = Microsoft.Maui.Graphics.Color;
using Image = Microsoft.Maui.Controls.Image;

namespace projectFrameCut.DraftStuff;

public partial class DraftEffectBindingView
{
    private sealed class TryoutInputControlBinding
    {
        public required string Key { get; init; }
        public required EffectArgumentFieldDescriptor Descriptor { get; init; }
        public required Func<EffectTryoutInput?> BuildInput { get; init; }
        public Func<object?>? ReadStaticValue { get; init; }
    }

    private sealed record TryoutPortLink(string Key, View CardView, Color PortColor);

    private IEffectProvider? _tryoutSourceNodeProvider;
    private IEffectProvider? _tryoutProvider;
    private List<ClipInfoBuilder.EffectProviderCardItem> _tryoutCatalogCards = [];
    private EffectStage[] _tryoutStages = [];
    private EffectImplementType[] _tryoutImplementTypes = [];
    private readonly List<TryoutInputControlBinding> _tryoutInputBindings = [];
    private readonly List<TryoutPortLink> _tryoutInputPortLinks = [];
    private readonly List<TryoutPortLink> _tryoutOutputPortLinks = [];
    private readonly List<Action> _tryoutOutputCleanups = [];
    private readonly Dictionary<string, View> _tryoutNodeInputPortViews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, View> _tryoutNodeOutputPortViews = new(StringComparer.Ordinal);
    private List<(string Key, EffectArgumentFieldDescriptor Desc)> _tryoutCurrentInputs = [];
    private List<(string Key, EffectArgumentFieldDescriptor Desc)> _tryoutCurrentOutputs = [];
    private Entry? _tryoutWidthEntry;
    private Entry? _tryoutHeightEntry;
    private Entry? _tryoutFrameEntry;
    private Slider? _tryoutProgressSlider;
    private Entry? _tryoutProgressEntry;
    private CancellationTokenSource? _tryoutCts;
    private bool _tryoutLoading;
    private bool _tryoutEventsHooked;
    private bool _tryoutContextExpanded;
    private bool _tryoutProviderExpanded = true;
    private bool _tryoutNodeScoped;
    private readonly Dictionary<string, EffectBindingPreviewValue> _tryoutUpstreamInputs = new(StringComparer.Ordinal);
    private int _tryoutUpstreamVersion;
    private int _tryoutRunVersion;
#if WINDOWS
    private Microsoft.UI.Xaml.UIElement? _tryoutOverlayElement;
    private Microsoft.UI.Xaml.Input.PointerEventHandler? _tryoutOutsidePointerHandler;
    private Microsoft.UI.Xaml.RoutedEventHandler? _tryoutOutsideFocusHandler;
#endif

    // ── Public API for external/GUI callers ──────────────────────────────

    /// <summary>
    /// Opens the interactive Effect Tryout overlay for the given provider (or the currently selected node,
    /// or the first available effect provider in the catalog).
    /// When <paramref name="nodeScoped"/> is <c>true</c> for a live clip node, the provider selector and
    /// runtime context expanders are hidden, and bound input ports default to real upstream pipeline values
    /// while remaining individually replaceable.
    /// </summary>
    public void OpenEffectTryout(IEffectProvider? provider = null, bool nodeScoped = false)
    {
        if (_closing) return;
        if (_stepDebugEnabled) StopStepDebug();
        EndPortConnection();
        StaticInputTooltip.IsVisible = false;
        _tryoutSourceNodeProvider = provider is not null && _clip?.EffectProviders?.ContainsKey(provider.Id) == true
            ? provider : null;
        _tryoutNodeScoped = nodeScoped && _tryoutSourceNodeProvider is not null;
        _tryoutUpstreamVersion++;
        _tryoutUpstreamInputs.Clear();

        ConfigureOverlayForTryoutMode(nodeScoped: _tryoutNodeScoped);
        EnsureTryoutEventsHooked();
        if (!_tryoutNodeScoped)
            EnsureTryoutCatalog();
        _tryoutLoading = true;
        try
        {
            var initial = provider ?? (_selectedNode?.Provider is { } selected
                && selected is not (Render.Compose.MixtureSourceProvider or Render.Compose.AudioMixtureSourceProvider
                    or ClipArgumentProvider or RenderOutputProvider or AudioOutputProvider)
                ? selected : null);
            if (initial is not null && _tryoutSourceNodeProvider is null && _clip?.EffectProviders?.ContainsKey(initial.Id) == true)
                _tryoutSourceNodeProvider = initial;

            string? initialTypeName = initial?.TypeName ?? _tryoutCatalogCards.FirstOrDefault()?.ProviderTypeName;
            if (!_tryoutNodeScoped)
                BuildTryoutProviderSelectorUI(initialTypeName);

            if (initial is not null)
            {
                LoadTryoutProvider(initial, fromNode: _tryoutSourceNodeProvider is not null);
            }
            else if (initialTypeName is not null)
            {
                LoadTryoutProviderByType(initialTypeName);
            }
            SetTryoutExpanders(contextExpanded: false, providerExpanded: !_tryoutNodeScoped);
            EffectTryoutOverlay.IsVisible = true;
            if (!_tryoutNodeScoped)
                AttachTryoutOutsidePointerHandler();
            ScheduleTryoutConnectionsRefresh();
        }
        finally
        {
            _tryoutLoading = false;
        }

        if (_tryoutNodeScoped && _tryoutSourceNodeProvider is { } sourceNode)
            _ = LoadTryoutUpstreamInputsAsync(sourceNode);
    }

    /// <summary>
    /// Opens the interactive Effect Tryout overlay for a specific effect provider type name.
    /// </summary>
    public void OpenEffectTryout(string providerTypeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerTypeName);
        if (!EffectServices.GetAvailableEffectProviders().TryGetValue(providerTypeName, out var factory))
            throw new KeyNotFoundException($"Effect provider type '{providerTypeName}' was not found.");
        OpenEffectTryout(factory());
    }

    private void ConfigureOverlayForTryoutMode(bool nodeScoped = false)
    {
        EffectTryoutStepListColumn.Width = new GridLength(0);
        EffectTryoutStepListContainer.IsVisible = false;
        EffectTryoutContextExpanderCard.IsVisible = !nodeScoped;
        EffectTryoutProviderExpanderCard.IsVisible = !nodeScoped;
        EffectTryoutRunButton.IsVisible = true;
        StepDebugOverlayBar.IsVisible = false;
        EffectTryoutInputsHeaderLabel.Text = Localized.Effect_Tryout_Inputs;
        EffectTryoutHintLabel.Text = Localized.Effect_Tryout_Hint;
    }

    /// <summary>Closes the interactive Effect Tryout overlay and cancels any in-flight tryout render.</summary>
    public void CloseEffectTryout()
    {
        _tryoutRunVersion++;
        _tryoutUpstreamVersion++;
        _tryoutCts?.Cancel();
        _tryoutCts = null;
        _tryoutSourceNodeProvider = null;
        _tryoutProvider = null;
        _tryoutNodeScoped = false;
        _tryoutUpstreamInputs.Clear();
        DisposeTryoutOutputResources();
        _tryoutInputBindings.Clear();
        _tryoutInputPortLinks.Clear();
        _tryoutOutputPortLinks.Clear();
        _tryoutNodeInputPortViews.Clear();
        _tryoutNodeOutputPortViews.Clear();
        _tryoutCurrentInputs.Clear();
        _tryoutCurrentOutputs.Clear();
        DetachTryoutOutsidePointerHandler();
        SetTryoutExpanders(contextExpanded: false, providerExpanded: true);
        EffectTryoutStepListColumn.Width = new GridLength(0);
        EffectTryoutStepListContainer.IsVisible = false;
        StepDebugOverlayBar.IsVisible = false;
        EffectTryoutNodeHost.Children.Clear();
        EffectTryoutInputsPanel.Children.Clear();
        EffectTryoutOutputsPanel.Children.Clear();
        EffectTryoutProviderPickerHost.Content = null;
        EffectTryoutConnectionsLayer.Invalidate();
        EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = false;
        EffectTryoutOverlay.IsVisible = false;
    }

    /// <summary>
    /// Executes a single-provider Effect Tryout request against the Render RPC backend.
    /// </summary>
    public async Task<EffectTryoutResponse> RunEffectTryoutAsync(EffectTryoutRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_page?.previewer is { } previewer)
            return await previewer.RenderEffectTryoutAsync(request, token).ConfigureAwait(false);
        return await RenderRpcBootstrap.Client.RenderEffectTryoutAsync(request, token).ConfigureAwait(false);
    }

    // ── Event handlers ───────────────────────────────────────────────────

    private void OnEffectTryoutClicked(object? sender, EventArgs e)
    {
        try { OpenEffectTryout(); }
        catch (Exception ex) { Log(ex, "Open effect tryout", this); SetStatusText(ex.Message); }
    }

    private void OnEffectTryoutCloseClicked(object? sender, EventArgs e)
    {
        if (_stepDebugEnabled) StopStepDebug();
        else CloseEffectTryout();
    }

    private void OnTryoutProviderCardSelected(string typeName)
    {
        if (_tryoutLoading || string.IsNullOrWhiteSpace(typeName)) return;
        if (string.Equals(_tryoutProvider?.TypeName, typeName, StringComparison.Ordinal)) return;
        _tryoutSourceNodeProvider = null;
        LoadTryoutProviderByType(typeName);
    }

    private void OnEffectTryoutContextHeaderTapped(object? sender, TappedEventArgs e)
    {
        if (_tryoutContextExpanded) SetTryoutExpanders(contextExpanded: false, providerExpanded: _tryoutProviderExpanded);
        else SetTryoutExpanders(contextExpanded: true, providerExpanded: false);
    }

    private void OnEffectTryoutProviderHeaderTapped(object? sender, TappedEventArgs e)
    {
        if (_tryoutProviderExpanded) SetTryoutExpanders(contextExpanded: _tryoutContextExpanded, providerExpanded: false);
        else SetTryoutExpanders(contextExpanded: false, providerExpanded: true);
    }

    private void OnEffectTryoutImplChanged(object? sender, EventArgs e) => UpdateTryoutContextSummary();

    private void OnEffectTryoutStageChanged(object? sender, EventArgs e)
    {
        if (_tryoutLoading || _tryoutProvider is null) return;
        int idx = EffectTryoutStagePicker.SelectedIndex;
        if (idx < 0 || idx >= _tryoutStages.Length) return;
        try
        {
            _tryoutProvider.Stage = _tryoutStages[idx];
            UpdateTryoutContextSummary();
            BuildTryoutInputsUI();
            BuildTryoutNodeCard();
            ResetTryoutOutputsUI();
            ScheduleTryoutConnectionsRefresh();
        }
        catch (Exception ex)
        {
            Log(ex, "Change effect tryout stage", this);
            ShowTryoutError(ex.Message);
        }
    }

    private void OnEffectTryoutRunClicked(object? sender, EventArgs e) => _ = ExecuteCurrentTryoutAsync();

    private void OnEffectTryoutApplyClicked(object? sender, EventArgs e)
    {
        if (_tryoutSourceNodeProvider is null || _tryoutProvider is null) return;
        try
        {
            var updated = new Dictionary<string, IEffectArgumentField>(_tryoutSourceNodeProvider.Fields);
            foreach (var binding in _tryoutInputBindings)
            {
                if (binding.ReadStaticValue is null || !updated.TryGetValue(binding.Key, out var existing)) continue;
                if (existing.FieldType.IsContent()
                    || existing.FieldType.BaseType() is EffectArgumentFieldType.AudioSample or EffectArgumentFieldType.SpeedVariance)
                    continue;
                var val = binding.ReadStaticValue();
                if (val is null) continue;
                updated[binding.Key] = new StaticEffectArgumentField
                {
                    Id = existing.Id,
                    FieldType = existing.FieldType,
                    TypeContract = existing.TypeContract,
                    DataFormat = existing.DataFormat,
                    Value = val,
                    DefaultValue = existing.DefaultValue,
                    MinValue = existing.MinValue,
                    MaxValue = existing.MaxValue,
                    PresetOptions = existing.PresetOptions,
                    Remarks = existing.Remarks,
                };
                _tryoutSourceNodeProvider.ClearFieldBinding(binding.Key);
            }
            _tryoutSourceNodeProvider.Fields = updated;
            if (EffectTryoutImplPicker.SelectedIndex > 0 && EffectTryoutImplPicker.SelectedIndex - 1 < _tryoutImplementTypes.Length)
            {
                _tryoutSourceNodeProvider.MetaData ??= new Dictionary<string, object>();
                _tryoutSourceNodeProvider.MetaData[EffectProviderBase.ImplementTypeParameterKey] =
                    _tryoutImplementTypes[EffectTryoutImplPicker.SelectedIndex - 1];
            }
            if (_nodes.TryGetValue(_tryoutSourceNodeProvider.Id, out var node))
            {
                RefreshNodeParams(node);
                if (ReferenceEquals(_selectedNode, node)) RefreshSelectedNode();
            }
            OnBindingConfigurationChanged();
            RebuildConnections();
            ConnectionsLayer.Invalidate();
            SetStatusText(Localized._Done);
        }
        catch (Exception ex)
        {
            Log(ex, "Apply tryout parameters to node", this);
            ShowTryoutError(ex.Message);
        }
    }

    // ── Provider setup & input editors ───────────────────────────────────

    private void EnsureTryoutCatalog()
    {
        var list = new List<ClipInfoBuilder.EffectProviderCardItem>();
        foreach (var (typeName, factory) in EffectServices.GetAvailableEffectProviders())
        {
            if (typeName is "ClipValueInput" or "ClipValueOutput" or "EffectVariableRead" or "EffectVariableWrite"
                or RenderOutputProvider.ProviderTypeName or AudioOutputProvider.ProviderTypeName
                or MixtureSourceProvider.SelfTypeName or MixtureSourceProvider.UnderTypeName
                or AudioMixtureSourceProvider.SelfTypeName or AudioMixtureSourceProvider.UnderTypeName) continue;
            try
            {
                var sample = factory();
                try
                {
                    if (sample.Target.HasFlag(EffectTarget.InternalUse)) continue;
                    var uiProvider = EffectServices.GetUIProvider(sample);
                    var displayItem = uiProvider.GetDisplayItem(sample);
                    var name = uiProvider.GetLocalizedEffectName(sample, PluginManager.CurrentLocale);
                    var title = string.Equals(name, typeName, StringComparison.OrdinalIgnoreCase)
                        ? typeName : $"{name}{Environment.NewLine}({typeName})";
                    list.Add(new ClipInfoBuilder.EffectProviderCardItem
                    {
                        ProviderTypeName = typeName,
                        Title = title,
                        Description = uiProvider.GetLocalizedEffectDescription(sample, PluginManager.CurrentLocale),
                        Thumbnail = displayItem.Thumbnail,
                        VideoThumbnail = displayItem.VideoThumbnail,
                        EffectTypeName = ClipInfoBuilder.GetEffectTypeName(sample),
                    });
                }
                finally { (sample as IDisposable)?.Dispose(); }
            }
            catch { }
        }
        _tryoutCatalogCards = list.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void BuildTryoutProviderSelectorUI(string? selectedTypeName)
    {
        var hostPage = (Page?)_page ?? Application.Current?.Windows.FirstOrDefault()?.Page;
        if (hostPage is null)
        {
            EffectTryoutProviderPickerHost.Content = null;
            return;
        }
        EffectTryoutProviderPickerHost.Content = ClipInfoBuilder.BuildProviderPickerPanel(
            _tryoutCatalogCards,
            hostPage,
            onSelected: OnTryoutProviderCardSelected,
            onAdd: OnTryoutProviderCardSelected,
            initialSelectedTypeName: selectedTypeName,
            horizontal: true,
            cardWidth: 160,
            cardHeight: 96,
            showHeader: false);
    }

    private void LoadTryoutProviderByType(string typeName)
    {
        if (!EffectServices.GetAvailableEffectProviders().TryGetValue(typeName, out var factory)) return;
        LoadTryoutProvider(factory(), fromNode: false);
    }

    private void LoadTryoutProvider(IEffectProvider provider, bool fromNode)
    {
        _tryoutLoading = true;
        try
        {
            // Clone via JSON when coming from an active node so editing in Tryout never mutates the live node until Apply.
            if (fromNode)
            {
                var dto = EffectBindingHelper.SerializeProvider(provider);
                var restored = EffectBindingHelper.MigrateToEffectProviders([dto], null, out _, normalizeBindings: false);
                _tryoutProvider = restored.Values.FirstOrDefault() ?? provider;
            }
            else
            {
                _tryoutProvider = provider;
            }

            EffectTryoutApplyButton.IsVisible = fromNode && _tryoutSourceNodeProvider is not null;

            _tryoutStages = _tryoutProvider.SupportedStages.ToArray();
            EffectTryoutStagePicker.ItemsSource = _tryoutStages.Select(EffectStageUI.Name).ToArray();
            int stageIdx = Array.IndexOf(_tryoutStages, _tryoutProvider.Stage);
            EffectTryoutStagePicker.SelectedIndex = stageIdx >= 0 ? stageIdx : 0;

            _tryoutImplementTypes = _tryoutProvider.SupportsImplementTypes ?? [];
            EffectTryoutImplPicker.ItemsSource = new[] { "Auto" }.Concat(_tryoutImplementTypes.Select(t => t.ToString())).ToArray();
            int implIdx = 0;
            if (_tryoutProvider.MetaData.TryGetValue(EffectProviderBase.ImplementTypeParameterKey, out var rawImpl)
                && Enum.TryParse<EffectImplementType>(rawImpl?.ToString(), out var parsedImpl))
            {
                int found = Array.IndexOf(_tryoutImplementTypes, parsedImpl);
                if (found >= 0) implIdx = found + 1;
            }
            EffectTryoutImplPicker.SelectedIndex = implIdx;

            BuildTryoutContextUI();
            UpdateTryoutContextSummary();
            UpdateTryoutProviderSummary();
            BuildTryoutInputsUI();
            _tryoutCurrentOutputs = CollectTryoutUiOutputs(_tryoutProvider);
            BuildTryoutNodeCard();
            ResetTryoutOutputsUI();
            ScheduleTryoutConnectionsRefresh();
        }
        finally
        {
            _tryoutLoading = false;
        }
    }

    private void BuildTryoutContextUI()
    {
        EffectTryoutContextPanel.Children.Clear();
        int defaultW = Math.Clamp(_page?.previewWidth ?? 512, 64, 4096);
        int defaultH = Math.Clamp(_page?.previewHeight ?? 512, 64, 4096);
        uint defaultFrame = (uint)Math.Max(0, _page?.CurrentFrame ?? 0);

        _tryoutWidthEntry = new Entry { Text = defaultW.ToString(CultureInfo.InvariantCulture), Keyboard = Keyboard.Numeric, WidthRequest = 68, FontSize = 12 };
        _tryoutHeightEntry = new Entry { Text = defaultH.ToString(CultureInfo.InvariantCulture), Keyboard = Keyboard.Numeric, WidthRequest = 68, FontSize = 12 };
        _tryoutFrameEntry = new Entry { Text = defaultFrame.ToString(CultureInfo.InvariantCulture), Keyboard = Keyboard.Numeric, WidthRequest = 68, FontSize = 12 };
        _tryoutWidthEntry.TextChanged += (_, _) => UpdateTryoutContextSummary();
        _tryoutHeightEntry.TextChanged += (_, _) => UpdateTryoutContextSummary();
        _tryoutFrameEntry.TextChanged += (_, _) => UpdateTryoutContextSummary();

        var sizeRow = new HorizontalStackLayout { Spacing = 6 };
        sizeRow.Add(new Label { Text = "W", VerticalOptions = LayoutOptions.Center, TextColor = Colors.LightGray, FontSize = 11 });
        sizeRow.Add(_tryoutWidthEntry);
        sizeRow.Add(new Label { Text = "H", VerticalOptions = LayoutOptions.Center, TextColor = Colors.LightGray, FontSize = 11 });
        sizeRow.Add(_tryoutHeightEntry);
        sizeRow.Add(new Label { Text = "Frame", VerticalOptions = LayoutOptions.Center, TextColor = Colors.LightGray, FontSize = 11 });
        sizeRow.Add(_tryoutFrameEntry);
        EffectTryoutContextPanel.Children.Add(sizeRow);

        double defaultProgress = 0.5;
        if (_tryoutNodeScoped && _clip is not null)
        {
            defaultProgress = Math.Clamp(
                ((double)defaultFrame - (_clip.TimelineStartFrame ?? 0u)) / Math.Max(1u, _clip.TimelineDuration),
                0.0, 1.0);
        }
        string defaultProgressText = defaultProgress.ToString("0.###", CultureInfo.InvariantCulture);

        _tryoutProgressSlider = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Value = defaultProgress,
            HorizontalOptions = LayoutOptions.Fill,
            ThumbColor = Color.FromArgb("#f2c94c"),
            MinimumTrackColor = Color.FromArgb("#f2c94c"),
        };
        _tryoutProgressEntry = new Entry { Text = defaultProgressText, Keyboard = Keyboard.Numeric, WidthRequest = 64, FontSize = 12 };
        bool syncing = false;
        _tryoutProgressSlider.ValueChanged += (_, args) =>
        {
            if (syncing) return;
            syncing = true;
            _tryoutProgressEntry.Text = args.NewValue.ToString("0.###", CultureInfo.InvariantCulture);
            UpdateTryoutContextSummary();
            syncing = false;
        };
        _tryoutProgressEntry.TextChanged += (_, args) =>
        {
            if (syncing) return;
            if (double.TryParse(args.NewTextValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                syncing = true;
                _tryoutProgressSlider.Value = Math.Clamp(v, 0, 1);
                syncing = false;
            }
            UpdateTryoutContextSummary();
        };
        var progressGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
            ColumnSpacing = 8,
        };
        progressGrid.Add(new Label { Text = "Progress", VerticalOptions = LayoutOptions.Center, TextColor = Colors.LightGray }, 0);
        progressGrid.Add(_tryoutProgressSlider, 1);
        progressGrid.Add(_tryoutProgressEntry, 2);
        EffectTryoutContextPanel.Children.Add(progressGrid);
    }

    private void BuildTryoutInputsUI()
    {
        EffectTryoutInputsPanel.Children.Clear();
        _tryoutInputBindings.Clear();
        _tryoutInputPortLinks.Clear();
        _tryoutCurrentInputs.Clear();
        if (_tryoutProvider is null) return;

        var fields = CollectTryoutUiInputs(_tryoutProvider);
        var paramGroup = new List<(string Key, EffectArgumentFieldDescriptor Desc)>();
        var anchorGroup = new List<(string Key, EffectArgumentFieldDescriptor Desc)>();
        foreach (var (key, desc) in fields)
        {
            if (desc.FieldType.HasFlag(EffectArgumentFieldType.NotVisibleInEffectPanel)
                || desc.FieldType.HasFlag(EffectArgumentFieldType.InternalUseOnly))
                continue;
            if (IsTryoutAnchorInput(_tryoutProvider, key))
                anchorGroup.Add((key, desc));
            else
                paramGroup.Add((key, desc));
        }
        // Keep parameter inputs before anchor inputs so the left list matches the node card's top-to-bottom port order (no crossing wires).
        _tryoutCurrentInputs.AddRange(paramGroup);
        _tryoutCurrentInputs.AddRange(anchorGroup);

        if (_tryoutCurrentInputs.Count == 0)
        {
            EffectTryoutInputsPanel.Children.Add(new Label
            {
                Text = "-",
                TextColor = Colors.Gray,
                FontSize = 12,
            });
            return;
        }

        foreach (var (key, desc) in _tryoutCurrentInputs)
        {
            var card = BuildTryoutInputCard(_tryoutProvider, key, desc);
            card.SizeChanged += (_, _) => InvalidateTryoutConnections();
            _tryoutInputPortLinks.Add(new TryoutPortLink(key, card, PortTypeHelper.GetTypeColor(desc.FieldType)));
            EffectTryoutInputsPanel.Children.Add(card);
        }
    }

    private static bool IsTryoutAnchorInput(IEffectProvider provider, string key)
    {
        if (IsNodeInput(provider, key)) return true;
        if (provider.TypeOfEffect == EffectType.Transform
            && key is EffectTryoutRunner.TransformLeftInputKey or EffectTryoutRunner.TransformRightInputKey)
            return true;
        if (provider.TypeOfEffect is EffectType.TextEffect or EffectType.ContinuousTextEffect
            && key == EffectProviderAnchorExtensions.InputKey)
            return true;
        return false;
    }

    private static List<(string Key, EffectArgumentFieldDescriptor Desc)> CollectTryoutUiOutputs(
        IEffectProvider provider, EffectTryoutResponse? response = null)
    {
        var result = new List<(string Key, EffectArgumentFieldDescriptor Desc)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (provider.TypeOfEffect == EffectType.Transform)
        {
            result.Add((EffectProviderAnchorExtensions.OutputKey, new EffectArgumentFieldDescriptor
            {
                Id = EffectProviderAnchorExtensions.OutputKey,
                DisplayName = "Output",
                FieldType = EffectArgumentFieldType.IPicture,
            }));
            seen.Add(EffectProviderAnchorExtensions.OutputKey);
        }
        else if (provider.TypeOfEffect is EffectType.TextEffect or EffectType.ContinuousTextEffect)
        {
            result.Add((EffectProviderAnchorExtensions.OutputKey, new EffectArgumentFieldDescriptor
            {
                Id = EffectProviderAnchorExtensions.OutputKey,
                DisplayName = "Text Entries",
                FieldType = EffectArgumentFieldType.String,
            }));
            seen.Add(EffectProviderAnchorExtensions.OutputKey);
        }
        else
        {
            foreach (var (key, desc) in provider.GetOutputFields())
            {
                result.Add((key, desc with { Id = key }));
                seen.Add(key);
            }
        }

        if (response is not null)
        {
            foreach (var (key, output) in response.Outputs)
            {
                if (!seen.Add(key)) continue;
                result.Add((key, new EffectArgumentFieldDescriptor
                {
                    Id = key,
                    DisplayName = string.IsNullOrWhiteSpace(output.DisplayName) ? key : output.DisplayName,
                    FieldType = ParseOutputFieldType(output.FieldType, output.ValueKind),
                }));
            }
        }

        return result;
    }

    private void BuildTryoutNodeCard()
    {
        if (_tryoutProvider is null)
        {
            EffectTryoutNodeHost.Children.Clear();
            _tryoutNodeInputPortViews.Clear();
            _tryoutNodeOutputPortViews.Clear();
            return;
        }

        var provider = _tryoutProvider;
        var paramInputs = _tryoutCurrentInputs
            .Where(x => !IsTryoutAnchorInput(provider, x.Key))
            .Select(x => (x.Key,
                EffectProviderUIHelper.FieldName(provider, x.Key, true, x.Desc.DisplayName ?? HumanizePortName(x.Key)),
                PortTypeHelper.GetTypeColor(x.Desc.FieldType)))
            .ToList();
        var anchorInputs = _tryoutCurrentInputs
            .Where(x => IsTryoutAnchorInput(provider, x.Key))
            .Select(x => (x.Key,
                EffectProviderUIHelper.FieldName(provider, x.Key, true, x.Desc.DisplayName ?? HumanizePortName(x.Key)),
                PortTypeHelper.GetTypeColor(x.Desc.FieldType)))
            .ToList();
        var outputs = _tryoutCurrentOutputs
            .Select(x => (x.Key,
                EffectProviderUIHelper.FieldName(provider, x.Key, false, x.Desc.DisplayName ?? HumanizePortName(x.Key)),
                PortTypeHelper.GetTypeColor(x.Desc.FieldType)))
            .ToList();

        BuildOverlayNodeCard(ProviderNodeName(provider), null, paramInputs, anchorInputs, outputs);
    }

    private void BuildOverlayNodeCard(
        string title,
        string? subtitle,
        IReadOnlyList<(string Key, string DisplayName, Color Color)> paramInputs,
        IReadOnlyList<(string Key, string DisplayName, Color Color)> anchorInputs,
        IReadOnlyList<(string Key, string DisplayName, Color Color)> outputs,
        Color? frameStroke = null,
        double frameStrokeThickness = 2)
    {
        EffectTryoutNodeHost.Children.Clear();
        _tryoutNodeInputPortViews.Clear();
        _tryoutNodeOutputPortViews.Clear();

        var container = new VerticalStackLayout
        {
            Spacing = 2,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        };

        // Top parameter port strip (matches main node graph ParamPorts above the frame)
        if (paramInputs.Count > 0)
        {
            var paramStack = new VerticalStackLayout
            {
                Spacing = 2,
                Padding = new Thickness(4, 2),
                MinimumWidthRequest = NodeDefaultWidth,
                HorizontalOptions = LayoutOptions.Start,
            };
            foreach (var (key, displayName, color) in paramInputs)
            {
                var dot = new BoxView
                {
                    Color = color,
                    WidthRequest = 9,
                    HeightRequest = 9,
                    VerticalOptions = LayoutOptions.Center,
                };
                dot.SizeChanged += (_, _) => InvalidateTryoutConnections();
                _tryoutNodeInputPortViews[key] = dot;

                var row = new HorizontalStackLayout
                {
                    Spacing = 4,
                    HeightRequest = 20,
                    VerticalOptions = LayoutOptions.Center,
                };
                row.Add(dot);
                row.Add(new Label
                {
                    Text = displayName,
                    TextColor = Colors.LightGray,
                    FontSize = 10,
                    VerticalOptions = LayoutOptions.Center,
                    LineBreakMode = LineBreakMode.TailTruncation,
                    MaximumWidthRequest = 140,
                });
                paramStack.Add(row);
            }
            container.Add(paramStack);
        }

        // Main node frame
        int maxAnchorCount = Math.Max(1, Math.Max(anchorInputs.Count, outputs.Count));
        double bodyHeight = Math.Max(FrameHeight, maxAnchorCount * 28 + 16);

        var inputPortsStack = new VerticalStackLayout
        {
            Spacing = 4,
            VerticalOptions = LayoutOptions.Center,
            MinimumWidthRequest = anchorInputs.Count > 0 ? PortSize : 0,
        };
        foreach (var (key, displayName, color) in anchorInputs)
        {
            var box = new BoxView
            {
                Color = color,
                WidthRequest = PortSize,
                HeightRequest = PortSize,
                VerticalOptions = LayoutOptions.Center,
            };
            box.SizeChanged += (_, _) => InvalidateTryoutConnections();
            _tryoutNodeInputPortViews[key] = box;

            var row = new HorizontalStackLayout { Spacing = 4, HeightRequest = 24, VerticalOptions = LayoutOptions.Center };
            row.Add(box);
            row.Add(new Label
            {
                Text = displayName,
                FontSize = 10,
                TextColor = Colors.LightGray,
                MaximumWidthRequest = 80,
                VerticalOptions = LayoutOptions.Center,
                LineBreakMode = LineBreakMode.TailTruncation,
            });
            inputPortsStack.Add(row);
        }

        var outputPortsStack = new VerticalStackLayout
        {
            Spacing = 4,
            VerticalOptions = LayoutOptions.Center,
            MinimumWidthRequest = outputs.Count > 0 ? PortSize : 0,
        };
        foreach (var (key, displayName, color) in outputs)
        {
            var box = new BoxView
            {
                Color = color,
                WidthRequest = PortSize,
                HeightRequest = PortSize,
                VerticalOptions = LayoutOptions.Center,
            };
            box.SizeChanged += (_, _) => InvalidateTryoutConnections();
            _tryoutNodeOutputPortViews[key] = box;

            var row = new HorizontalStackLayout { Spacing = 4, HeightRequest = 24, HorizontalOptions = LayoutOptions.End, VerticalOptions = LayoutOptions.Center };
            if (outputs.Count > 1)
            {
                row.Add(new Label
                {
                    Text = displayName,
                    FontSize = 10,
                    TextColor = Colors.LightGray,
                    MaximumWidthRequest = 80,
                    VerticalOptions = LayoutOptions.Center,
                    LineBreakMode = LineBreakMode.TailTruncation,
                });
            }
            row.Add(box);
            outputPortsStack.Add(row);
        }

        var titleLabel = new Label
        {
            Text = title,
            TextColor = Colors.White,
            FontSize = 14,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(8, 0),
            LineBreakMode = LineBreakMode.NoWrap,
        };

        var bodyLayout = new Grid
        {
            ColumnSpacing = 6,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        bodyLayout.Add(inputPortsStack, 0, 0);
        bodyLayout.Add(titleLabel, 1, 0);
        bodyLayout.Add(outputPortsStack, 2, 0);

        var frame = new Border
        {
            Stroke = frameStroke ?? Colors.Gray,
            StrokeThickness = frameStrokeThickness,
            StrokeShape = new RoundRectangle { CornerRadius = 5 },
            BackgroundColor = Color.FromArgb("#2d2d2d"),
            Padding = 5,
            MinimumWidthRequest = NodeDefaultWidth,
            HeightRequest = bodyHeight,
            Content = bodyLayout,
        };
        frame.SizeChanged += (_, _) => InvalidateTryoutConnections();

        container.Add(frame);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            container.Add(new Label
            {
                Text = subtitle,
                TextColor = Colors.Gray,
                FontSize = 10,
                HorizontalOptions = LayoutOptions.Center,
                LineBreakMode = LineBreakMode.TailTruncation,
                MaximumWidthRequest = 240,
            });
        }
        EffectTryoutNodeHost.Children.Add(container);
    }

    private static Dictionary<string, EffectArgumentFieldDescriptor> CollectTryoutUiInputs(IEffectProvider provider)
    {
        var result = new Dictionary<string, EffectArgumentFieldDescriptor>(StringComparer.Ordinal);
        foreach (var (key, field) in DynamicEffectBindings.InputFields(provider))
        {
            result[key] = field is EffectArgumentFieldDescriptor d ? d with { Id = key } : new EffectArgumentFieldDescriptor
            {
                Id = key,
                TypeName = field.TypeName,
                FromPlugin = field.FromPlugin,
                IsDynamic = field.IsDynamic,
                FieldType = field.FieldType,
                TypeContract = field.TypeContract,
                DataFormat = field.DataFormat,
                DefaultValue = field.DefaultValue,
                MinValue = field.MinValue,
                MaxValue = field.MaxValue,
                PresetOptions = field.PresetOptions,
                Remarks = field.Remarks,
            };
        }
        if (provider.TypeOfEffect == EffectType.Transform)
        {
            result.TryAdd(EffectTryoutRunner.TransformLeftInputKey, new EffectArgumentFieldDescriptor
            {
                Id = EffectTryoutRunner.TransformLeftInputKey,
                DisplayName = "Left Picture",
                FieldType = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Mandatory,
            });
            result.TryAdd(EffectTryoutRunner.TransformRightInputKey, new EffectArgumentFieldDescriptor
            {
                Id = EffectTryoutRunner.TransformRightInputKey,
                DisplayName = "Right Picture",
                FieldType = EffectArgumentFieldType.IPicture,
            });
            result.TryAdd(EffectTryoutRunner.TransformSideInputKey, new EffectArgumentFieldDescriptor
            {
                Id = EffectTryoutRunner.TransformSideInputKey,
                DisplayName = "Side",
                FieldType = EffectArgumentFieldType.String,
                DefaultValue = nameof(TransformSide.Left),
                PresetOptions = [nameof(TransformSide.Left), nameof(TransformSide.Right)],
            });
        }
        else if (provider.TypeOfEffect is EffectType.TextEffect or EffectType.ContinuousTextEffect
            && !result.ContainsKey(EffectProviderAnchorExtensions.InputKey))
        {
            result[EffectProviderAnchorExtensions.InputKey] = new EffectArgumentFieldDescriptor
            {
                Id = EffectProviderAnchorExtensions.InputKey,
                DisplayName = "Text Input",
                FieldType = EffectArgumentFieldType.String,
                DefaultValue = "Sample Text",
            };
        }
        return result;
    }

    private Border BuildTryoutInputCard(IEffectProvider provider, string key, EffectArgumentFieldDescriptor desc)
    {
        var displayName = EffectProviderUIHelper.FieldName(provider, key, true, desc.DisplayName ?? HumanizePortName(key));
        var typeText = PortTypeHelper.HumanizeTypeName(desc.FieldType, desc.TypeContract);
        var stack = new VerticalStackLayout { Spacing = 6 };
        var header = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
        };
        header.Add(new Label { Text = displayName, TextColor = Colors.White, FontAttributes = FontAttributes.Bold, FontSize = 12 }, 0);
        header.Add(new Label { Text = $"{key} · {typeText}", TextColor = Colors.Gray, FontSize = 10, VerticalOptions = LayoutOptions.Center }, 1);
        stack.Add(header);

        string initialText = ReadInitialFieldText(provider, key, desc);
        var baseType = desc.FieldType.BaseType();

        // Check whether this port is bound to a real upstream source in node-scoped Tryout mode.
        var sourceProvider = _tryoutNodeScoped ? _tryoutSourceNodeProvider : null;
        bool isBound = sourceProvider is not null && TryGetPortBindingSource(sourceProvider, key, out _);
        EffectBindingPreviewValue? upstreamVal = null;
        bool hasUpstream = _tryoutNodeScoped
            && isBound
            && _tryoutUpstreamInputs.TryGetValue(key, out upstreamVal)
            && !(desc.FieldType.IsVector() && upstreamVal.IsVector && upstreamVal.Png is { Length: > 0 });

        var editorHost = new VerticalStackLayout { Spacing = 6 };
        int bindingCountBefore = _tryoutInputBindings.Count;

        if (desc.FieldType.IsPicture())
        {
            BuildPictureInputEditor(editorHost, key, desc);
        }
        else if (desc.FieldType.IsVector())
        {
            BuildVectorInputEditor(editorHost, key, desc);
        }
        else if (baseType == EffectArgumentFieldType.AudioSample)
        {
            BuildAudioInputEditor(editorHost, key, desc);
        }
        else if (baseType == EffectArgumentFieldType.SpeedVariance)
        {
            var ratioEntry = new Entry { Text = "1.0", Keyboard = Keyboard.Numeric, Placeholder = "Ratio (e.g. 1.0, 2.0)" };
            editorHost.Add(ratioEntry);
            _tryoutInputBindings.Add(new TryoutInputControlBinding
            {
                Key = key,
                Descriptor = desc,
                BuildInput = () => new EffectTryoutInput { Kind = EffectTryoutInputKind.SpeedLinear, TextValue = ratioEntry.Text ?? "1.0" },
            });
        }
        else if (baseType is EffectArgumentFieldType.Size or EffectArgumentFieldType.Position or EffectArgumentFieldType.SizeAndPosition)
        {
            BuildPositionInputEditor(editorHost, key, desc);
        }
        else if (desc.FieldType.HasFlag(EffectArgumentFieldType.Any))
        {
            BuildAnyInputEditor(editorHost, key, desc, initialText);
        }
        else if (desc.PresetOptions is { Length: > 0 })
        {
            var picker = new Picker { ItemsSource = desc.PresetOptions };
            int sel = Array.IndexOf(desc.PresetOptions, initialText);
            picker.SelectedIndex = sel >= 0 ? sel : 0;
            editorHost.Add(picker);
            _tryoutInputBindings.Add(new TryoutInputControlBinding
            {
                Key = key,
                Descriptor = desc,
                BuildInput = () =>
                {
                    var chosen = picker.SelectedIndex >= 0 && picker.SelectedIndex < desc.PresetOptions.Length
                        ? desc.PresetOptions[picker.SelectedIndex] : desc.PresetOptions[0];
                    return new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = chosen };
                },
                ReadStaticValue = () => picker.SelectedIndex >= 0 && picker.SelectedIndex < desc.PresetOptions.Length
                    ? desc.PresetOptions[picker.SelectedIndex] : desc.PresetOptions[0],
            });
        }
        else if (baseType == EffectArgumentFieldType.Boolean)
        {
            bool initialBool = EffectParamConvert.TryConvertToBool(initialText, out var parsed) && parsed;
            var check = new CheckBox { IsChecked = initialBool };
            var row = new HorizontalStackLayout { Spacing = 6 };
            row.Add(check);
            row.Add(new Label { Text = displayName, VerticalOptions = LayoutOptions.Center, TextColor = Colors.LightGray, FontSize = 12 });
            editorHost.Add(row);
            _tryoutInputBindings.Add(new TryoutInputControlBinding
            {
                Key = key,
                Descriptor = desc,
                BuildInput = () => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, JsonValue = check.IsChecked ? "true" : "false" },
                ReadStaticValue = () => check.IsChecked,
            });
        }
        else if (baseType == EffectArgumentFieldType.Color)
        {
            var hexEntry = new Entry { Text = string.IsNullOrWhiteSpace(initialText) ? "#FFFFFFFF" : initialText, Placeholder = "#AARRGGBB" };
            var swatch = new BoxView { WidthRequest = 26, HeightRequest = 26, CornerRadius = 4, Color = TryParseMauiColor(hexEntry.Text) };
            hexEntry.TextChanged += (_, args) => swatch.Color = TryParseMauiColor(args.NewTextValue);
            var row = new Grid { ColumnDefinitions = { new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star) }, ColumnSpacing = 8 };
            row.Add(swatch, 0);
            row.Add(hexEntry, 1);
            editorHost.Add(row);
            _tryoutInputBindings.Add(new TryoutInputControlBinding
            {
                Key = key,
                Descriptor = desc,
                BuildInput = () => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = hexEntry.Text ?? "#FFFFFFFF" },
                ReadStaticValue = () => hexEntry.Text ?? "#FFFFFFFF",
            });
        }
        else if (desc.TypeContract is not null)
        {
            var editor = new Editor
            {
                Text = string.IsNullOrWhiteSpace(initialText) ? "{}" : initialText,
                FontFamily = "Font_CodeBlock",
                FontSize = 11,
                HeightRequest = 70,
                BackgroundColor = Color.FromArgb("#151515"),
                TextColor = Colors.White,
            };
            editorHost.Add(editor);
            _tryoutInputBindings.Add(new TryoutInputControlBinding
            {
                Key = key,
                Descriptor = desc,
                BuildInput = () => new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Value,
                    JsonValue = editor.Text ?? "{}",
                    CustomContractId = desc.TypeContract.Id,
                },
            });
        }
        else
        {
            bool isNumeric = baseType is EffectArgumentFieldType.Integer or EffectArgumentFieldType.UnsignedInteger
                or EffectArgumentFieldType.Long or EffectArgumentFieldType.UnsignedLong or EffectArgumentFieldType.Numeric;
            var entry = new Entry
            {
                Text = initialText,
                Keyboard = isNumeric ? Keyboard.Numeric : Keyboard.Default,
                Placeholder = desc.DefaultValue,
            };
            editorHost.Add(entry);
            _tryoutInputBindings.Add(new TryoutInputControlBinding
            {
                Key = key,
                Descriptor = desc,
                BuildInput = () => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = entry.Text ?? "" },
                ReadStaticValue = () => ConvertStaticFieldValue(baseType, entry.Text ?? ""),
            });
        }

        if (hasUpstream && upstreamVal is not null && _tryoutInputBindings.Count > bindingCountBefore)
        {
            var replaceBinding = _tryoutInputBindings[^1];
            string? sourceName = null;
            if (sourceProvider is not null)
            {
                if (TryGetPortBindingSource(sourceProvider, key, out var srcId))
                    sourceName = GetBoundSourceDisplayName(sourceProvider, srcId);
                else if (!string.IsNullOrWhiteSpace(upstreamVal.SourceId))
                    sourceName = GetBoundSourceDisplayName(sourceProvider, upstreamVal.SourceId);
            }
            string upstreamLabel = string.IsNullOrWhiteSpace(sourceName) ? "上游管线" : $"上游管线 · {sourceName}";
            var sourcePicker = new Picker
            {
                ItemsSource = new[] { upstreamLabel, "替换输入" },
                SelectedIndex = 0,
                FontSize = 11,
            };
            var upstreamPreview = BuildTryoutUpstreamPreview(upstreamVal);

            void SyncSourceMode()
            {
                bool useUpstream = sourcePicker.SelectedIndex == 0;
                upstreamPreview.IsVisible = useUpstream;
                editorHost.IsVisible = !useUpstream;
                InvalidateTryoutConnections();
            }
            sourcePicker.SelectedIndexChanged += (_, _) => SyncSourceMode();
            SyncSourceMode();

            stack.Add(sourcePicker);
            stack.Add(upstreamPreview);
            stack.Add(editorHost);

            var capturedUpstream = upstreamVal;
            _tryoutInputBindings[^1] = new TryoutInputControlBinding
            {
                Key = key,
                Descriptor = desc,
                BuildInput = () => sourcePicker.SelectedIndex == 0
                    ? ConvertUpstreamValueToTryoutInput(capturedUpstream, desc)
                    : replaceBinding.BuildInput(),
                ReadStaticValue = () => sourcePicker.SelectedIndex == 0
                    ? null
                    : replaceBinding.ReadStaticValue?.Invoke(),
            };
        }
        else
        {
            if (_tryoutNodeScoped && isBound && upstreamVal is null)
            {
                stack.Add(new Label
                {
                    Text = $"{Localized.Effect_EndpointSource}: {(sourceProvider is not null && TryGetPortBindingSource(sourceProvider, key, out var pendingSrc) ? GetBoundSourceDisplayName(sourceProvider, pendingSrc) : "")}",
                    TextColor = Color.FromArgb("#9CDCFE"),
                    FontSize = 10,
                    LineBreakMode = LineBreakMode.TailTruncation,
                });
            }
            stack.Add(editorHost);
        }

        return new Border
        {
            BackgroundColor = Color.FromArgb("#2d2d31"),
            Stroke = hasUpstream ? Color.FromArgb("#3a6073") : Color.FromArgb("#404046"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            Padding = new Thickness(10, 8),
            Content = stack,
        };
    }

    private View BuildTryoutUpstreamPreview(EffectBindingPreviewValue value)
    {
        var panel = new VerticalStackLayout { Spacing = 4 };
        if (value.Png is { Length: > 0 })
        {
            var bytes = value.Png;
            var previewGrid = new Grid { IsClippedToBounds = true };
            previewGrid.Add(new GraphicsView
            {
                Drawable = TryoutCheckerboardDrawable.Instance,
                InputTransparent = true,
            });
            var img = new Image
            {
                Source = ImageSource.FromStream(() => new MemoryStream(bytes, writable: false)),
                Aspect = Aspect.AspectFit,
            };
            img.SizeChanged += (_, _) => InvalidateTryoutConnections();
            previewGrid.Add(img);
            panel.Add(new Border
            {
                BackgroundColor = Colors.Black,
                Stroke = Color.FromArgb("#444"),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 4 },
                HeightRequest = 120,
                Content = previewGrid,
            });
        }
        var labelText = value.Inactive
            ? Localized.Effect_StepDebug_Inactive
            : string.IsNullOrWhiteSpace(value.Text) ? "-" : value.Text;
        panel.Add(new Label
        {
            Text = labelText,
            TextColor = value.Inactive ? Colors.Orange : Color.FromArgb("#f2c94c"),
            FontSize = 11,
            LineBreakMode = LineBreakMode.WordWrap,
        });
        return panel;
    }

    private static EffectTryoutInput ConvertUpstreamValueToTryoutInput(
        EffectBindingPreviewValue value, EffectArgumentFieldDescriptor desc)
    {
        if (value.Inactive)
            return new EffectTryoutInput { Kind = EffectTryoutInputKind.Inactive };

        if (value.Png is { Length: > 0 } && !value.IsVector)
        {
            return new EffectTryoutInput
            {
                Kind = EffectTryoutInputKind.PicturePng,
                BinaryData = value.Png,
            };
        }

        if (value.AudioWav is { Length: > 44 })
        {
            return new EffectTryoutInput
            {
                Kind = EffectTryoutInputKind.AudioWav,
                BinaryData = value.AudioWav,
            };
        }

        if (value.ValueKind == "Position" && !string.IsNullOrWhiteSpace(value.JsonValue))
        {
            return new EffectTryoutInput
            {
                Kind = EffectTryoutInputKind.Value,
                JsonValue = value.JsonValue,
                FieldTypeHint = (int)EffectArgumentFieldType.SizeAndPosition,
            };
        }

        if (value.ValueKind == "Color" && !string.IsNullOrWhiteSpace(value.JsonValue))
        {
            return new EffectTryoutInput
            {
                Kind = EffectTryoutInputKind.Value,
                JsonValue = value.JsonValue,
                FieldTypeHint = (int)EffectArgumentFieldType.Color,
            };
        }

        if (value.ValueKind == "Custom" && !string.IsNullOrWhiteSpace(value.JsonValue))
        {
            return new EffectTryoutInput
            {
                Kind = EffectTryoutInputKind.Value,
                JsonValue = value.JsonValue,
                FieldTypeHint = (int)EffectArgumentFieldType.CustomType,
                CustomContractId = desc.TypeContract?.Id,
            };
        }

        if (value.ValueKind == "SpeedVariance")
        {
            return new EffectTryoutInput { Kind = EffectTryoutInputKind.SpeedLinear, TextValue = "1.0" };
        }

        bool isAny = desc.FieldType.HasFlag(EffectArgumentFieldType.Any);
        return new EffectTryoutInput
        {
            Kind = EffectTryoutInputKind.Value,
            JsonValue = value.JsonValue ?? "",
            TextValue = value.Text ?? "",
            FieldTypeHint = isAny ? 0 : (int)desc.FieldType.BaseType(),
            CustomContractId = desc.TypeContract?.Id,
        };
    }

    private async Task LoadTryoutUpstreamInputsAsync(IEffectProvider targetProvider)
    {
        if (_clip is null || _page is null) return;
        var clip = _clip;
        var stage = _stage;
        int version = ++_tryoutUpstreamVersion;
        EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = true;
        try
        {
            var draft = DraftImportAndExportHelper.ExportFromDraftPage(_page, includeUiOnlyClips: false, rebuildEffects: false);
            draft.Clips = [.. draft.Clips, .. _page.Clips.Values
                .Where(c => c.ClipType == ClipMode.AudioClip && !draft.Clips.Any(d => d.Id == c.Id))
                .Select(c => DraftImportAndExportHelper.ExportClipElementFromDraftPage(_page, c, rebuildEffects: false))];
            int previewMax = Math.Clamp(Math.Max(_page.previewWidth, _page.previewHeight), 512, 1024);
            var response = await _page.previewer.RenderEffectBindingPreviewAsync(new()
            {
                ClipId = clip.Id,
                TimelineJson = JsonSerializer.Serialize(draft),
                FrameIndex = (uint)Math.Max(0, _page.CurrentFrame),
                Width = _page.previewWidth,
                Height = _page.previewHeight,
                ProjectWidth = Math.Max(1, _page.ProjectInfo.RelativeWidth),
                ProjectHeight = Math.Max(1, _page.ProjectInfo.RelativeHeight),
                Stage = (int)stage,
                RecordSteps = true,
                MaxPreviewDimension = previewMax,
                Terminals = _nodes.Values.Where(n => n.TerminalField is not null && n.Provider is not null)
                    .Select(n => new EffectBindingPreviewTerminal
                    {
                        NodeId = n.Id, ProviderId = n.Provider!.Id, Fields = n.TerminalFields.ToList(),
                    }).ToList(),
                BuiltInSources = BuiltInSources.Where(s => _nodes.ContainsKey(s.Id)).Select(s => s.Source).ToList(),
            }, CancellationToken.None);

            if (_closing || version != _tryoutUpstreamVersion || !_tryoutNodeScoped || !EffectTryoutOverlay.IsVisible) return;
            if (!ReferenceEquals(_clip, clip) || !ReferenceEquals(_tryoutSourceNodeProvider, targetProvider)) return;

            _tryoutUpstreamInputs.Clear();
            var matchedStep = response.Steps.FirstOrDefault(s => s.ProviderId == targetProvider.Id);
            if (matchedStep is not null)
            {
                foreach (var (k, v) in matchedStep.Inputs)
                    _tryoutUpstreamInputs[k] = v;
            }
            if (!string.IsNullOrWhiteSpace(response.Error) && matchedStep is null)
                ShowTryoutError(response.Error);

            BuildTryoutInputsUI();
            ScheduleTryoutConnectionsRefresh();
        }
        catch (Exception ex)
        {
            if (version == _tryoutUpstreamVersion && !_closing && _tryoutNodeScoped && EffectTryoutOverlay.IsVisible)
            {
                Log(ex, "Capture upstream inputs for node tryout", this);
                ShowTryoutError(ex.Message);
            }
        }
        finally
        {
            if (version == _tryoutUpstreamVersion && _tryoutCts is null)
                EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = false;
        }
    }

    private void BuildPictureInputEditor(VerticalStackLayout stack, string key, EffectArgumentFieldDescriptor desc)
    {
        bool canUseClipFrame = _clip is not null && _clip.ClipType is not (ClipMode.AudioClip or ClipMode.MarkingClip);
        var modes = new List<string>();
        if (canUseClipFrame) modes.Add("ClipFrame");
        modes.AddRange(["Checkerboard", "Gradient", "ColorBars", "SolidColor", "Transparent", "ImageFile", "Inactive"]);

        var modePicker = new Picker { ItemsSource = modes };
        modePicker.SelectedIndex = key is ClassicOverlayMixtureProvider.UpperInputKey or EffectTryoutRunner.TransformRightInputKey
            ? Math.Max(0, modes.IndexOf("Gradient"))
            : 0;

        var extraEntry = new Entry { Placeholder = "#FF4080FF or file path", IsVisible = false };
        var browseButton = new Button { Text = Localized.TemplateCreatePage_SelectFile, IsVisible = false, FontSize = 11 };
        browseButton.Clicked += async (_, _) =>
        {
            try
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = desc.DisplayName ?? key,
                    FileTypes = FilePickerFileType.Images,
                });
                if (file is not null) extraEntry.Text = file.FullPath;
            }
            catch (Exception ex) { Log(ex, "Pick tryout image", this); }
        };

        void SyncVisibility()
        {
            var mode = modePicker.SelectedIndex >= 0 && modePicker.SelectedIndex < modes.Count ? modes[modePicker.SelectedIndex] : modes[0];
            extraEntry.IsVisible = mode is "SolidColor" or "ImageFile";
            browseButton.IsVisible = mode == "ImageFile";
            if (mode == "SolidColor" && string.IsNullOrWhiteSpace(extraEntry.Text)) extraEntry.Text = "#FF4080FF";
        }
        modePicker.SelectedIndexChanged += (_, _) => SyncVisibility();
        SyncVisibility();

        stack.Add(modePicker);
        var fileRow = new Grid { ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) }, ColumnSpacing = 6 };
        fileRow.Add(extraEntry, 0);
        fileRow.Add(browseButton, 1);
        stack.Add(fileRow);

        _tryoutInputBindings.Add(new TryoutInputControlBinding
        {
            Key = key,
            Descriptor = desc,
            BuildInput = () =>
            {
                var mode = modePicker.SelectedIndex >= 0 && modePicker.SelectedIndex < modes.Count ? modes[modePicker.SelectedIndex] : modes[0];
                return mode switch
                {
                    "ClipFrame" => new EffectTryoutInput
                    {
                        Kind = EffectTryoutInputKind.ClipFrame,
                        ClipId = _clip!.Id,
                        FrameIndex = ReadTryoutFrameIndex(),
                    },
                    "SolidColor" => new EffectTryoutInput
                    {
                        Kind = EffectTryoutInputKind.PictureSolidColor,
                        TextValue = string.IsNullOrWhiteSpace(extraEntry.Text) ? "#FF4080FF" : extraEntry.Text.Trim(),
                    },
                    "ImageFile" => new EffectTryoutInput
                    {
                        Kind = EffectTryoutInputKind.PictureFile,
                        TextValue = extraEntry.Text?.Trim() ?? "",
                    },
                    "Inactive" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Inactive },
                    _ => new EffectTryoutInput
                    {
                        Kind = EffectTryoutInputKind.PicturePattern,
                        TextValue = mode.ToLowerInvariant(),
                    },
                };
            },
        });
    }

    private void BuildVectorInputEditor(VerticalStackLayout stack, string key, EffectArgumentFieldDescriptor desc)
    {
        string[] modes = ["SampleSvg", "SvgFile", "SvgText", "Inactive"];
        var modePicker = new Picker { ItemsSource = modes, SelectedIndex = 0 };
        var editor = new Editor { Placeholder = "<svg ...> or file path", IsVisible = false, HeightRequest = 70, FontSize = 11 };
        var browse = new Button { Text = Localized.TemplateCreatePage_SelectFile, IsVisible = false, FontSize = 11 };
        browse.Clicked += async (_, _) =>
        {
            try
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = desc.DisplayName ?? key });
                if (file is not null) editor.Text = file.FullPath;
            }
            catch (Exception ex) { Log(ex, "Pick tryout svg", this); }
        };
        modePicker.SelectedIndexChanged += (_, _) =>
        {
            var mode = modePicker.SelectedIndex >= 0 ? modes[modePicker.SelectedIndex] : modes[0];
            editor.IsVisible = mode is "SvgFile" or "SvgText";
            browse.IsVisible = mode == "SvgFile";
        };
        stack.Add(modePicker);
        stack.Add(browse);
        stack.Add(editor);
        _tryoutInputBindings.Add(new TryoutInputControlBinding
        {
            Key = key,
            Descriptor = desc,
            BuildInput = () =>
            {
                var mode = modePicker.SelectedIndex >= 0 ? modes[modePicker.SelectedIndex] : modes[0];
                return mode switch
                {
                    "Inactive" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Inactive },
                    "SampleSvg" => new EffectTryoutInput { Kind = EffectTryoutInputKind.VectorSvg },
                    _ => new EffectTryoutInput { Kind = EffectTryoutInputKind.VectorSvg, TextValue = editor.Text ?? "" },
                };
            },
        });
    }

    private void BuildAudioInputEditor(VerticalStackLayout stack, string key, EffectArgumentFieldDescriptor desc)
    {
        string[] modes = ["SineTone", "Silence", "Inactive"];
        var modePicker = new Picker { ItemsSource = modes, SelectedIndex = 0 };
        var freqEntry = new Entry { Text = "440", Keyboard = Keyboard.Numeric, WidthRequest = 90, Placeholder = "Hz" };
        var ampEntry = new Entry { Text = "0.5", Keyboard = Keyboard.Numeric, WidthRequest = 80, Placeholder = "Amp" };
        var row = new HorizontalStackLayout { Spacing = 8 };
        row.Add(new Label { Text = "Hz", VerticalOptions = LayoutOptions.Center, TextColor = Colors.LightGray, FontSize = 11 });
        row.Add(freqEntry);
        row.Add(new Label { Text = "Amp", VerticalOptions = LayoutOptions.Center, TextColor = Colors.LightGray, FontSize = 11 });
        row.Add(ampEntry);
        modePicker.SelectedIndexChanged += (_, _) => row.IsVisible = modePicker.SelectedIndex == 0;
        stack.Add(modePicker);
        stack.Add(row);
        _tryoutInputBindings.Add(new TryoutInputControlBinding
        {
            Key = key,
            Descriptor = desc,
            BuildInput = () =>
            {
                var mode = modePicker.SelectedIndex >= 0 ? modes[modePicker.SelectedIndex] : modes[0];
                if (mode == "Inactive") return new EffectTryoutInput { Kind = EffectTryoutInputKind.Inactive };
                if (mode == "Silence") return new EffectTryoutInput { Kind = EffectTryoutInputKind.AudioSilence };
                double freq = double.TryParse(freqEntry.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 440;
                float amp = float.TryParse(ampEntry.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : 0.5f;
                return new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.AudioTone,
                    JsonValue = JsonSerializer.Serialize(new { Frequency = freq, Amplitude = amp }),
                };
            },
        });
    }

    private void BuildPositionInputEditor(VerticalStackLayout stack, string key, EffectArgumentFieldDescriptor desc)
    {
        var xEntry = new Entry { Text = "0", Keyboard = Keyboard.Numeric, WidthRequest = 64 };
        var yEntry = new Entry { Text = "0", Keyboard = Keyboard.Numeric, WidthRequest = 64 };
        var wEntry = new Entry { Text = _tryoutWidthEntry?.Text ?? "512", Keyboard = Keyboard.Numeric, WidthRequest = 72 };
        var hEntry = new Entry { Text = _tryoutHeightEntry?.Text ?? "512", Keyboard = Keyboard.Numeric, WidthRequest = 72 };
        var rotEntry = new Entry { Text = "0", Keyboard = Keyboard.Numeric, WidthRequest = 64 };
        var opaEntry = new Entry { Text = "1", Keyboard = Keyboard.Numeric, WidthRequest = 64 };

        var row1 = new HorizontalStackLayout { Spacing = 6 };
        row1.Add(new Label { Text = "X", VerticalOptions = LayoutOptions.Center, FontSize = 11, TextColor = Colors.LightGray });
        row1.Add(xEntry);
        row1.Add(new Label { Text = "Y", VerticalOptions = LayoutOptions.Center, FontSize = 11, TextColor = Colors.LightGray });
        row1.Add(yEntry);
        row1.Add(new Label { Text = "W", VerticalOptions = LayoutOptions.Center, FontSize = 11, TextColor = Colors.LightGray });
        row1.Add(wEntry);
        row1.Add(new Label { Text = "H", VerticalOptions = LayoutOptions.Center, FontSize = 11, TextColor = Colors.LightGray });
        row1.Add(hEntry);
        var row2 = new HorizontalStackLayout { Spacing = 6 };
        row2.Add(new Label { Text = "Rot", VerticalOptions = LayoutOptions.Center, FontSize = 11, TextColor = Colors.LightGray });
        row2.Add(rotEntry);
        row2.Add(new Label { Text = "Opacity", VerticalOptions = LayoutOptions.Center, FontSize = 11, TextColor = Colors.LightGray });
        row2.Add(opaEntry);
        stack.Add(row1);
        stack.Add(row2);

        _tryoutInputBindings.Add(new TryoutInputControlBinding
        {
            Key = key,
            Descriptor = desc,
            BuildInput = () => new EffectTryoutInput
            {
                Kind = EffectTryoutInputKind.Value,
                JsonValue = JsonSerializer.Serialize(new
                {
                    TargetX = ParseIntOr(xEntry.Text, 0),
                    TargetY = ParseIntOr(yEntry.Text, 0),
                    TargetWidth = ParseIntOr(wEntry.Text, 512),
                    TargetHeight = ParseIntOr(hEntry.Text, 512),
                    Rotation = ParseFloatOr(rotEntry.Text, 0f),
                    Opacity = ParseFloatOr(opaEntry.Text, 1f),
                }),
            },
        });
    }

    private void BuildAnyInputEditor(VerticalStackLayout stack, string key, EffectArgumentFieldDescriptor desc, string initialText)
    {
        bool canUseClipFrame = _clip is not null && _clip.ClipType is not (ClipMode.AudioClip or ClipMode.MarkingClip);
        var kinds = new List<string> { "Auto", "Integer", "Numeric", "Boolean", "String", "Color", "Picture (Checkerboard)", "Picture (Gradient)" };
        if (canUseClipFrame) kinds.Add("Picture (ClipFrame)");
        kinds.Add("Inactive");

        var kindPicker = new Picker { ItemsSource = kinds, SelectedIndex = 0 };
        var valueEntry = new Entry { Text = initialText, Placeholder = "Value (number, true/false, text, #RRGGBB)" };
        kindPicker.SelectedIndexChanged += (_, _) =>
        {
            var mode = kindPicker.SelectedIndex >= 0 ? kinds[kindPicker.SelectedIndex] : kinds[0];
            valueEntry.IsVisible = !mode.StartsWith("Picture", StringComparison.Ordinal) && mode != "Inactive";
        };
        stack.Add(kindPicker);
        stack.Add(valueEntry);

        _tryoutInputBindings.Add(new TryoutInputControlBinding
        {
            Key = key,
            Descriptor = desc,
            BuildInput = () =>
            {
                var mode = kindPicker.SelectedIndex >= 0 ? kinds[kindPicker.SelectedIndex] : kinds[0];
                string text = valueEntry.Text ?? "";
                return mode switch
                {
                    "Inactive" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Inactive },
                    "Picture (Checkerboard)" => new EffectTryoutInput { Kind = EffectTryoutInputKind.PicturePattern, TextValue = "checkerboard" },
                    "Picture (Gradient)" => new EffectTryoutInput { Kind = EffectTryoutInputKind.PicturePattern, TextValue = "gradient" },
                    "Picture (ClipFrame)" => new EffectTryoutInput { Kind = EffectTryoutInputKind.ClipFrame, ClipId = _clip!.Id, FrameIndex = ReadTryoutFrameIndex() },
                    "Integer" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = text, FieldTypeHint = (int)EffectArgumentFieldType.Integer },
                    "Numeric" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = text, FieldTypeHint = (int)EffectArgumentFieldType.Numeric },
                    "Boolean" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = text, FieldTypeHint = (int)EffectArgumentFieldType.Boolean },
                    "String" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = text, FieldTypeHint = (int)EffectArgumentFieldType.String },
                    "Color" => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = text, FieldTypeHint = (int)EffectArgumentFieldType.Color },
                    _ => new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, TextValue = text },
                };
            },
        });
    }

    // ── Execution & Output Display ───────────────────────────────────────

    private async Task ExecuteCurrentTryoutAsync()
    {
        if (_tryoutProvider is null) return;
        _tryoutCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _tryoutCts = cts;
        int version = ++_tryoutRunVersion;

        EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = true;
        EffectTryoutRunButton.IsEnabled = false;
        EffectTryoutErrorLabel.IsVisible = false;

        try
        {
            int width = Math.Clamp(ParseIntOr(_tryoutWidthEntry?.Text, 512), 1, 16384);
            int height = Math.Clamp(ParseIntOr(_tryoutHeightEntry?.Text, 512), 1, 16384);
            uint frameIndex = ReadTryoutFrameIndex();
            float progress = Math.Clamp(ParseFloatOr(_tryoutProgressEntry?.Text, 0.5f), 0f, 1f);

            var inputs = new Dictionary<string, EffectTryoutInput>(StringComparer.Ordinal);
            bool needsTimeline = false;
            foreach (var binding in _tryoutInputBindings)
            {
                if (binding.BuildInput() is { } input)
                {
                    inputs[binding.Key] = input;
                    if (input.Kind == EffectTryoutInputKind.ClipFrame) needsTimeline = true;
                }
            }

            string timelineJson = "";
            if (needsTimeline && _page is not null)
            {
                var draft = DraftImportAndExportHelper.ExportFromDraftPage(_page, includeUiOnlyClips: false, rebuildEffects: false);
                timelineJson = JsonSerializer.Serialize(draft);
            }

            var providerDto = EffectBindingHelper.SerializeProvider(_tryoutProvider);
            int? stage = EffectTryoutStagePicker.SelectedIndex >= 0 && EffectTryoutStagePicker.SelectedIndex < _tryoutStages.Length
                ? (int)_tryoutStages[EffectTryoutStagePicker.SelectedIndex] : (int)_tryoutProvider.Stage;
            int? impl = EffectTryoutImplPicker.SelectedIndex > 0 && EffectTryoutImplPicker.SelectedIndex - 1 < _tryoutImplementTypes.Length
                ? (int)_tryoutImplementTypes[EffectTryoutImplPicker.SelectedIndex - 1] : null;

            var request = new EffectTryoutRequest
            {
                TypeName = _tryoutProvider.TypeName,
                ProviderJson = JsonSerializer.Serialize(providerDto),
                Stage = stage,
                ImplementType = impl,
                Inputs = inputs,
                FrameIndex = frameIndex,
                Progress = progress,
                Width = width,
                Height = height,
                ProjectWidth = Math.Max(1, _page?.ProjectInfo.RelativeWidth ?? width),
                ProjectHeight = Math.Max(1, _page?.ProjectInfo.RelativeHeight ?? height),
                ClipDuration = Math.Max(1u, _clip?.TimelineDuration ?? 300u),
                TimelineJson = timelineJson,
            };

            var response = await RunEffectTryoutAsync(request, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (_closing || version != _tryoutRunVersion || !EffectTryoutOverlay.IsVisible) return;
            RenderTryoutResponse(response);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (version == _tryoutRunVersion && !_closing)
            {
                Log(ex, "Execute effect tryout", this);
                ShowTryoutError(ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_tryoutCts, cts)) _tryoutCts = null;
            if (version == _tryoutRunVersion)
            {
                EffectTryoutBusyIndicator.IsVisible = EffectTryoutBusyIndicator.IsRunning = false;
                EffectTryoutRunButton.IsEnabled = true;
            }
        }
    }

    private void DisposeTryoutOutputResources()
    {
        foreach (var cleanup in _tryoutOutputCleanups)
        {
            try { cleanup(); }
            catch { }
        }
        _tryoutOutputCleanups.Clear();
    }

    private void ResetTryoutOutputsUI()
    {
        DisposeTryoutOutputResources();
        EffectTryoutSummaryLabel.Text = Localized.Effect_Tryout_Outputs;
        ToolTipProperties.SetText(EffectTryoutSummaryLabel, "");
        ShowTryoutError("");
        EffectTryoutOutputsPanel.Children.Clear();
        _tryoutOutputPortLinks.Clear();

        if (_tryoutProvider is null || _tryoutCurrentOutputs.Count == 0)
        {
            EffectTryoutOutputsPanel.Children.Add(new Label
            {
                Text = Localized.Effect_Tryout_NoOutputs,
                TextColor = Colors.Gray,
                FontSize = 12,
            });
            return;
        }

        foreach (var (key, desc) in _tryoutCurrentOutputs)
        {
            var portTitle = EffectProviderUIHelper.FieldName(_tryoutProvider, key, false, desc.DisplayName ?? HumanizePortName(key));
            var typeText = PortTypeHelper.HumanizeTypeName(desc.FieldType, desc.TypeContract);
            var stack = new VerticalStackLayout { Spacing = 6 };
            var header = new Grid
            {
                ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
            };
            header.Add(new Label
            {
                Text = string.IsNullOrWhiteSpace(portTitle) ? key : portTitle,
                TextColor = Colors.White,
                FontAttributes = FontAttributes.Bold,
                FontSize = 12,
            }, 0);
            header.Add(new Label
            {
                Text = $"{key} · {typeText}",
                TextColor = Colors.Gray,
                FontSize = 10,
                VerticalOptions = LayoutOptions.Center,
            }, 1);
            stack.Add(header);
            stack.Add(new Label
            {
                Text = Localized.Effect_Tryout_NoOutputs,
                TextColor = Colors.Gray,
                FontSize = 11,
                LineBreakMode = LineBreakMode.WordWrap,
            });

            var border = new Border
            {
                BackgroundColor = Color.FromArgb("#2d2d31"),
                Stroke = Color.FromArgb("#404046"),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 6 },
                Padding = new Thickness(10, 8),
                Content = stack,
            };
            border.SizeChanged += (_, _) => InvalidateTryoutConnections();
            _tryoutOutputPortLinks.Add(new TryoutPortLink(key, border, PortTypeHelper.GetTypeColor(desc.FieldType)));
            EffectTryoutOutputsPanel.Children.Add(border);
        }

        ScheduleTryoutConnectionsRefresh();
    }

    private void ShowTryoutError(string message)
    {
        bool visible = !string.IsNullOrWhiteSpace(message);
        EffectTryoutErrorLabel.Text = message;
        EffectTryoutErrorLabel.IsVisible = visible;
        EffectTryoutErrorBorder.IsVisible = visible;
    }

    private void RenderTryoutResponse(EffectTryoutResponse response)
    {
        EffectTryoutSummaryLabel.Text =
            $"{Localized.Effect_Tryout_Outputs} · {response.ElapsedMilliseconds:0.0} ms";
        ToolTipProperties.SetText(EffectTryoutSummaryLabel,
            $"{response.TypeName} · {response.Stage} · {response.ImplementType} · {response.ElapsedMilliseconds:0.0} ms");

        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(response.Error)) errors.Add(response.Error);
        foreach (var d in response.Diagnostics)
            if (!string.IsNullOrWhiteSpace(d.Message) && !errors.Contains(d.Message))
                errors.Add(string.IsNullOrWhiteSpace(d.FieldId) ? d.Message : $"[{d.FieldId}] {d.Message}");
        ShowTryoutError(string.Join(Environment.NewLine, errors));

        if (_tryoutProvider is not null)
        {
            var mergedOutputs = CollectTryoutUiOutputs(_tryoutProvider, response);
            bool outputsChanged = mergedOutputs.Count != _tryoutCurrentOutputs.Count
                || mergedOutputs.Where((o, i) => o.Key != _tryoutCurrentOutputs[i].Key).Any();
            if (outputsChanged)
            {
                _tryoutCurrentOutputs = mergedOutputs;
                BuildTryoutNodeCard();
            }
        }

        DisposeTryoutOutputResources();
        EffectTryoutOutputsPanel.Children.Clear();
        _tryoutOutputPortLinks.Clear();
        if (response.Outputs.Count == 0)
        {
            EffectTryoutOutputsPanel.Children.Add(new Label { Text = "-", TextColor = Colors.Gray, FontSize = 12 });
            ScheduleTryoutConnectionsRefresh();
            return;
        }

        var orderedOutputs = _tryoutCurrentOutputs
            .Where(o => response.Outputs.ContainsKey(o.Key))
            .Select(o => (o.Key, Output: response.Outputs[o.Key]))
            .ToList();
        foreach (var (key, output) in response.Outputs)
            if (orderedOutputs.All(o => o.Key != key))
                orderedOutputs.Add((key, output));

        foreach (var (key, output) in orderedOutputs)
        {
            var portTitle = _tryoutProvider is not null
                ? EffectProviderUIHelper.FieldName(_tryoutProvider, key, false, output.DisplayName)
                : output.DisplayName;
            var border = BuildTryoutValueCard(key, string.IsNullOrWhiteSpace(portTitle) ? key : portTitle, output);
            var portColor = PortTypeHelper.GetTypeColor(ParseOutputFieldType(output.FieldType, output.ValueKind));
            _tryoutOutputPortLinks.Add(new TryoutPortLink(key, border, portColor));
            EffectTryoutOutputsPanel.Children.Add(border);
        }

        ScheduleTryoutConnectionsRefresh();
    }

    private Border BuildTryoutValueCard(
        string key,
        string portTitle,
        EffectTryoutOutputValue output,
        string? badgeText = null,
        string? typeLabelOverride = null,
        string? tooltip = null)
    {
        var card = new VerticalStackLayout { Spacing = 6 };
        var header = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
            ColumnSpacing = 6,
        };
        header.Add(new Label
        {
            Text = string.IsNullOrWhiteSpace(portTitle) ? key : portTitle,
            TextColor = output.Error is not null ? Color.FromArgb("#FF8A80") : output.Inactive ? Colors.Orange : Colors.White,
            FontAttributes = FontAttributes.Bold,
            FontSize = 12,
            LineBreakMode = LineBreakMode.TailTruncation,
        }, 0);
        string meta = !string.IsNullOrWhiteSpace(typeLabelOverride)
            ? typeLabelOverride
            : string.IsNullOrWhiteSpace(output.FieldType)
                ? $"{key} ({output.ValueKind})"
                : $"{key} · {output.FieldType} ({output.ValueKind})";
        header.Add(new Label
        {
            Text = meta,
            TextColor = Colors.Gray,
            FontSize = 10,
            VerticalOptions = LayoutOptions.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
        }, 1);
        card.Add(header);

        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            card.Add(new Label
            {
                Text = badgeText,
                TextColor = Color.FromArgb("#9CDCFE"),
                FontSize = 10,
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }

        if (output.Png is { Length: > 0 })
        {
            var bytes = output.Png;
            var previewGrid = new Grid { IsClippedToBounds = true };
            previewGrid.Add(new GraphicsView
            {
                Drawable = TryoutCheckerboardDrawable.Instance,
                InputTransparent = true,
            });
            var img = new Image
            {
                Source = ImageSource.FromStream(() => new MemoryStream(bytes, writable: false)),
                Aspect = Aspect.AspectFit,
            };
            img.SizeChanged += (_, _) => InvalidateTryoutConnections();
            previewGrid.Add(img);
            card.Add(new Border
            {
                BackgroundColor = Colors.Black,
                Stroke = Color.FromArgb("#444"),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 4 },
                HeightRequest = 200,
                Content = previewGrid,
            });
        }

        if (!string.IsNullOrWhiteSpace(output.Error))
        {
            card.Add(new Label
            {
                Text = output.Error,
                TextColor = Color.FromArgb("#FF8A80"),
                FontSize = 11,
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }
        else if (output.Inactive)
        {
            card.Add(new Label
            {
                Text = Localized.Effect_StepDebug_Inactive,
                TextColor = Colors.Orange,
                FontSize = 12,
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }
        else if (output.ValueKind == "AudioSample" && TryBuildTryoutAudioCardBody(card, output))
        {
        }
        else if (output.ValueKind == "Position" && TryBuildTryoutPositionCardBody(card, output))
        {
        }
        else if (output.ValueKind == "SpeedVariance" && TryBuildTryoutSpeedCardBody(card, output))
        {
        }
        else
        {
            card.Add(new Label
            {
                Text = output.Text,
                TextColor = Color.FromArgb("#f2c94c"),
                FontSize = 12,
                LineBreakMode = LineBreakMode.WordWrap,
            });
            if (!string.IsNullOrWhiteSpace(output.JsonValue)
                && !string.Equals(output.JsonValue, output.Text, StringComparison.Ordinal)
                && output.ValueKind is not ("Picture" or "Scalar" or "Inactive" or "Null"))
            {
                card.Add(new Label
                {
                    Text = output.JsonValue,
                    FontFamily = "Font_CodeBlock",
                    TextColor = Colors.LightGray,
                    FontSize = 10,
                    LineBreakMode = LineBreakMode.WordWrap,
                });
            }
        }

        var border = new Border
        {
            BackgroundColor = Color.FromArgb("#2d2d31"),
            Stroke = output.Error is not null ? Colors.OrangeRed : output.Inactive ? Colors.DarkOrange : Color.FromArgb("#404046"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            Padding = new Thickness(10, 8),
            Content = card,
        };
        if (!string.IsNullOrWhiteSpace(tooltip)) ToolTipProperties.SetText(border, tooltip);
        border.SizeChanged += (_, _) => InvalidateTryoutConnections();
        return border;
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private uint ReadTryoutFrameIndex() =>
        uint.TryParse(_tryoutFrameEntry?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0u;

    private static int ParseIntOr(string? text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static float ParseFloatOr(string? text, float fallback) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v) ? v : fallback;

    private static string ReadInitialFieldText(IEffectProvider provider, string key, EffectArgumentFieldDescriptor desc)
    {
        if (provider.Fields.TryGetValue(key, out var field))
        {
            object? val = field switch
            {
                StaticEffectArgumentField s => s.Value,
                DynamicEffectParamField d => d.StaticFallbackValue,
                _ => null,
            };
            if (val is not null)
            {
                if (val is CustomEffectPortValue custom) return JsonSerializer.Serialize(custom);
                return Convert.ToString(val, CultureInfo.InvariantCulture) ?? desc.DefaultValue;
            }
        }
        return desc.DefaultValue ?? "";
    }

    private static object? ConvertStaticFieldValue(EffectArgumentFieldType baseType, string text) => baseType switch
    {
        EffectArgumentFieldType.Integer => EffectParamConvert.TryConvertToInt(text, out var i) ? i : 0,
        EffectArgumentFieldType.UnsignedInteger => uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) ? u : 0u,
        EffectArgumentFieldType.Long => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0L,
        EffectArgumentFieldType.UnsignedLong => ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ul) ? ul : 0UL,
        EffectArgumentFieldType.Numeric => EffectParamConvert.TryConvertToFloat(text, out var f) ? f : 0f,
        EffectArgumentFieldType.Boolean => EffectParamConvert.TryConvertToBool(text, out var b) && b,
        _ => text,
    };

    private static Color TryParseMauiColor(string? text)
    {
        try { return string.IsNullOrWhiteSpace(text) ? Colors.Transparent : Color.FromArgb(text.Trim()); }
        catch { return Colors.Transparent; }
    }

    // ── Connections overlay & checkerboard rendering ─────────────────────

    private void EnsureTryoutEventsHooked()
    {
        if (_tryoutEventsHooked) return;
        _tryoutEventsHooked = true;
        EffectTryoutConnectionsLayer.Drawable = new TryoutConnectionsDrawable(this);
        EffectTryoutWorkspace.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutInputsContainer.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutOutputsContainer.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutInputsScroll.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutOutputsScroll.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutInputsScroll.Scrolled += (_, _) => InvalidateTryoutConnections();
        EffectTryoutOutputsScroll.Scrolled += (_, _) => InvalidateTryoutConnections();
        EffectTryoutInputsPanel.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutOutputsPanel.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutNodeHost.SizeChanged += (_, _) => InvalidateTryoutConnections();
        EffectTryoutOverlay.HandlerChanged += (_, _) =>
        {
            DetachTryoutOutsidePointerHandler();
            if (EffectTryoutOverlay.IsVisible) AttachTryoutOutsidePointerHandler();
        };
#if !WINDOWS
        void AttachBackdropCollapse(View target)
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => CollapseTryoutExpanders();
            target.GestureRecognizers.Add(tap);
        }
        AttachBackdropCollapse(EffectTryoutInputsContainer);
        AttachBackdropCollapse(EffectTryoutOutputsContainer);
        AttachBackdropCollapse(EffectTryoutNodeHost);
#endif
    }

    private void SetTryoutExpanders(bool contextExpanded, bool providerExpanded)
    {
        _tryoutContextExpanded = contextExpanded;
        _tryoutProviderExpanded = providerExpanded;
        EffectTryoutContextExpanderBody.IsVisible = contextExpanded;
        EffectTryoutContextChevron.Text = contextExpanded ? "▾" : "▸";
        EffectTryoutProviderExpanderBody.IsVisible = providerExpanded;
        EffectTryoutProviderChevron.Text = providerExpanded ? "▾" : "▸";
        ScheduleTryoutConnectionsRefresh();
    }

    private void CollapseTryoutExpanders()
    {
        if (!_tryoutContextExpanded && !_tryoutProviderExpanded) return;
        SetTryoutExpanders(contextExpanded: false, providerExpanded: false);
    }

    private void UpdateTryoutContextSummary()
    {
        string w = string.IsNullOrWhiteSpace(_tryoutWidthEntry?.Text) ? "?" : _tryoutWidthEntry.Text.Trim();
        string h = string.IsNullOrWhiteSpace(_tryoutHeightEntry?.Text) ? "?" : _tryoutHeightEntry.Text.Trim();
        string frame = string.IsNullOrWhiteSpace(_tryoutFrameEntry?.Text) ? "0" : _tryoutFrameEntry.Text.Trim();
        string progress = string.IsNullOrWhiteSpace(_tryoutProgressEntry?.Text) ? "0.5" : _tryoutProgressEntry.Text.Trim();
        string stage = EffectTryoutStagePicker.SelectedIndex >= 0 && EffectTryoutStagePicker.SelectedIndex < _tryoutStages.Length
            ? EffectStageUI.Name(_tryoutStages[EffectTryoutStagePicker.SelectedIndex]) : "";
        string impl = EffectTryoutImplPicker.SelectedItem?.ToString() ?? "Auto";
        var parts = new List<string> { $"{w}×{h}", $"F{frame}", progress };
        if (!string.IsNullOrWhiteSpace(stage)) parts.Add(stage);
        if (!string.IsNullOrWhiteSpace(impl)) parts.Add(impl);
        EffectTryoutContextSummaryLabel.Text = string.Join(" · ", parts);
    }

    private void UpdateTryoutProviderSummary()
    {
        EffectTryoutProviderSummaryLabel.Text = _tryoutProvider is null
            ? ""
            : ProviderNodeName(_tryoutProvider);
    }

    private void AttachTryoutOutsidePointerHandler()
    {
#if WINDOWS
        DetachTryoutOutsidePointerHandler();
        if (EffectTryoutOverlay.Handler?.PlatformView is not Microsoft.UI.Xaml.UIElement overlayEl) return;
        _tryoutOverlayElement = overlayEl;
        _tryoutOutsidePointerHandler = (_, e) =>
        {
            if (!EffectTryoutOverlay.IsVisible || (!_tryoutContextExpanded && !_tryoutProviderExpanded)) return;
            if (e.OriginalSource is not Microsoft.UI.Xaml.DependencyObject source) return;
            var contextEl = EffectTryoutContextExpanderCard.Handler?.PlatformView as Microsoft.UI.Xaml.DependencyObject;
            var providerEl = EffectTryoutProviderExpanderCard.Handler?.PlatformView as Microsoft.UI.Xaml.DependencyObject;
            if (IsInsideTryoutExpanderOrPopup(source, contextEl, providerEl)) return;
            CollapseTryoutExpanders();
        };
        _tryoutOutsideFocusHandler = (_, e) =>
        {
            if (!EffectTryoutOverlay.IsVisible || (!_tryoutContextExpanded && !_tryoutProviderExpanded)) return;
            if (e.OriginalSource is not Microsoft.UI.Xaml.DependencyObject source) return;
            var contextEl = EffectTryoutContextExpanderCard.Handler?.PlatformView as Microsoft.UI.Xaml.DependencyObject;
            var providerEl = EffectTryoutProviderExpanderCard.Handler?.PlatformView as Microsoft.UI.Xaml.DependencyObject;
            if (IsInsideTryoutExpanderOrPopup(source, contextEl, providerEl)) return;
            CollapseTryoutExpanders();
        };
        overlayEl.AddHandler(Microsoft.UI.Xaml.UIElement.PointerPressedEvent, _tryoutOutsidePointerHandler, handledEventsToo: true);
        overlayEl.GotFocus += _tryoutOutsideFocusHandler;
#endif
    }

    private void DetachTryoutOutsidePointerHandler()
    {
#if WINDOWS
        if (_tryoutOverlayElement is not null)
        {
            if (_tryoutOutsidePointerHandler is not null)
                _tryoutOverlayElement.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerPressedEvent, _tryoutOutsidePointerHandler);
            if (_tryoutOutsideFocusHandler is not null)
                _tryoutOverlayElement.GotFocus -= _tryoutOutsideFocusHandler;
        }
        _tryoutOverlayElement = null;
        _tryoutOutsidePointerHandler = null;
        _tryoutOutsideFocusHandler = null;
#endif
    }

#if WINDOWS
    private static bool IsInsideTryoutExpanderOrPopup(
        Microsoft.UI.Xaml.DependencyObject source,
        Microsoft.UI.Xaml.DependencyObject? contextEl,
        Microsoft.UI.Xaml.DependencyObject? providerEl)
    {
        for (Microsoft.UI.Xaml.DependencyObject? cur = source; cur is not null; cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur))
        {
            if (ReferenceEquals(cur, contextEl) || ReferenceEquals(cur, providerEl))
                return true;
            if (cur is Microsoft.UI.Xaml.Controls.ComboBoxItem
                or Microsoft.UI.Xaml.Controls.Primitives.Popup
                or Microsoft.UI.Xaml.Controls.FlyoutPresenter
                or Microsoft.UI.Xaml.Controls.ContentDialog)
                return true;
        }
        return false;
    }
#endif

    private void InvalidateTryoutConnections()
    {
        if (!EffectTryoutOverlay.IsVisible || _closing) return;
        EffectTryoutConnectionsLayer.Invalidate();
    }

    private void ScheduleTryoutConnectionsRefresh()
    {
        InvalidateTryoutConnections();
        Dispatcher.Dispatch(() =>
        {
            InvalidateTryoutConnections();
            Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(50), InvalidateTryoutConnections);
            Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(180), InvalidateTryoutConnections);
        });
    }

    private static EffectArgumentFieldType ParseOutputFieldType(string? fieldType, string? valueKind)
    {
        if (!string.IsNullOrWhiteSpace(fieldType))
        {
            var token = fieldType.Split(',')[0].Trim();
            if (Enum.TryParse<EffectArgumentFieldType>(token, ignoreCase: true, out var parsed))
                return parsed;
        }
        return valueKind switch
        {
            "Picture" => EffectArgumentFieldType.IPicture,
            "Vector" => EffectArgumentFieldType.VectorPicture,
            "Audio" => EffectArgumentFieldType.AudioSample,
            "Speed" => EffectArgumentFieldType.SpeedVariance,
            "Color" => EffectArgumentFieldType.Color,
            "Position" => EffectArgumentFieldType.SizeAndPosition,
            _ => EffectArgumentFieldType.Any,
        };
    }

    private static bool TryGetViewBoundsInWorkspace(View view, View workspace, out Rect bounds)
    {
        bounds = Rect.Zero;
        if (view.Width <= 0 || view.Height <= 0 || workspace.Width <= 0 || workspace.Height <= 0)
            return false;

#if WINDOWS
        if (view.Handler?.PlatformView is Microsoft.UI.Xaml.UIElement childEl
            && workspace.Handler?.PlatformView is Microsoft.UI.Xaml.UIElement rootEl)
        {
            try
            {
                var transform = childEl.TransformToVisual(rootEl);
                var origin = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                double w = view.Width;
                double h = view.Height;
                if (childEl is Microsoft.UI.Xaml.FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                {
                    w = fe.ActualWidth;
                    h = fe.ActualHeight;
                }
                bounds = new Rect(origin.X, origin.Y, w, h);
                return true;
            }
            catch { }
        }
#endif

        double x = 0, y = 0;
        View? cur = view;
        for (; cur is not null && !ReferenceEquals(cur, workspace); cur = cur.Parent as View)
        {
            x += cur.X + cur.TranslationX;
            y += cur.Y + cur.TranslationY;
            if (cur.Parent is ScrollView sv)
            {
                x -= sv.ScrollX;
                y -= sv.ScrollY;
            }
        }
        if (cur is null) return false;
        bounds = new Rect(x, y, view.Width, view.Height);
        return true;
    }

    private sealed class TryoutConnectionsDrawable(DraftEffectBindingView view) : IDrawable
    {
        private const float SocketSize = (float)PortSize;

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            if (!view.EffectTryoutOverlay.IsVisible) return;
            var workspace = view.EffectTryoutWorkspace;
            if (workspace.Width <= 0 || workspace.Height <= 0) return;

            canvas.SaveState();
            canvas.Antialias = true;
            canvas.StrokeLineCap = LineCap.Round;

            bool hasInputsContainer = TryGetViewBoundsInWorkspace(view.EffectTryoutInputsContainer, workspace, out var inputsPanelRect);
            bool hasInputsScroll = TryGetViewBoundsInWorkspace(view.EffectTryoutInputsScroll, workspace, out var inputsScrollRect);
            bool hasOutputsContainer = TryGetViewBoundsInWorkspace(view.EffectTryoutOutputsContainer, workspace, out var outputsPanelRect);
            bool hasOutputsScroll = TryGetViewBoundsInWorkspace(view.EffectTryoutOutputsScroll, workspace, out var outputsScrollRect);

            if (hasInputsContainer && hasInputsScroll)
            {
                double edgeX = inputsPanelRect.Right;
                foreach (var link in view._tryoutInputPortLinks)
                {
                    if (!view._tryoutNodeInputPortViews.TryGetValue(link.Key, out var nodePort)) continue;
                    if (!TryGetViewBoundsInWorkspace(link.CardView, workspace, out var cardRect)) continue;
                    double cardCenterY = cardRect.Center.Y;
                    if (cardCenterY < inputsScrollRect.Top + 2 || cardCenterY > inputsScrollRect.Bottom - 2) continue;
                    if (!TryGetViewBoundsInWorkspace(nodePort, workspace, out var portRect)) continue;

                    var start = new Point(edgeX, cardCenterY);
                    var end = portRect.Center;
                    DrawCurve(canvas, start, end, link.PortColor);
                    DrawSocket(canvas, start, link.PortColor);
                }
            }

            if (hasOutputsContainer && hasOutputsScroll)
            {
                double edgeX = outputsPanelRect.Left;
                foreach (var link in view._tryoutOutputPortLinks)
                {
                    if (!view._tryoutNodeOutputPortViews.TryGetValue(link.Key, out var nodePort)) continue;
                    if (!TryGetViewBoundsInWorkspace(link.CardView, workspace, out var cardRect)) continue;
                    double cardCenterY = cardRect.Center.Y;
                    if (cardCenterY < outputsScrollRect.Top + 2 || cardCenterY > outputsScrollRect.Bottom - 2) continue;
                    if (!TryGetViewBoundsInWorkspace(nodePort, workspace, out var portRect)) continue;

                    var start = portRect.Center;
                    var end = new Point(edgeX, cardCenterY);
                    DrawCurve(canvas, start, end, link.PortColor);
                    DrawSocket(canvas, end, link.PortColor);
                }
            }

            canvas.RestoreState();
        }

        private static void DrawCurve(ICanvas canvas, Point start, Point end, Color color)
        {
            float dx = (float)Math.Max(36, Math.Abs(end.X - start.X) * 0.45);
            var path = new PathF();
            path.MoveTo((float)start.X, (float)start.Y);
            path.CurveTo(
                (float)start.X + dx, (float)start.Y,
                (float)end.X - dx, (float)end.Y,
                (float)end.X, (float)end.Y);
            canvas.StrokeColor = color;
            canvas.StrokeSize = 2.2f;
            canvas.DrawPath(path);
        }

        private static void DrawSocket(ICanvas canvas, Point center, Color color)
        {
            float half = SocketSize * 0.5f;
            float x = (float)center.X - half;
            float y = (float)center.Y - half;
            canvas.FillColor = color;
            canvas.FillRectangle(x, y, SocketSize, SocketSize);
            canvas.StrokeColor = Color.FromArgb("#1f1f22");
            canvas.StrokeSize = 1f;
            canvas.DrawRectangle(x, y, SocketSize, SocketSize);
        }
    }

    private sealed class TryoutCheckerboardDrawable : IDrawable
    {
        public static readonly TryoutCheckerboardDrawable Instance = new();
        private static readonly Color LightCell = Color.FromArgb("#dcdce0");
        private static readonly Color DarkCell = Color.FromArgb("#52525a");
        private const float CellSize = 12f;

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.SaveState();
            canvas.FillColor = DarkCell;
            canvas.FillRectangle(dirtyRect);
            canvas.FillColor = LightCell;

            int cols = (int)Math.Ceiling(dirtyRect.Width / CellSize);
            int rows = (int)Math.Ceiling(dirtyRect.Height / CellSize);
            for (int r = 0; r < rows; r++)
            {
                for (int c = (r & 1); c < cols; c += 2)
                {
                    canvas.FillRectangle(dirtyRect.X + c * CellSize, dirtyRect.Y + r * CellSize, CellSize, CellSize);
                }
            }
            canvas.RestoreState();
        }
    }

    // ── Specialized output cards: Audio, Position, SpeedVariance ─────────

    private bool TryBuildTryoutAudioCardBody(VerticalStackLayout card, EffectTryoutOutputValue output)
    {
        int sampleCount = 0, sampleRate = 48000, channels = 2;
        if (!string.IsNullOrWhiteSpace(output.JsonValue))
        {
            try
            {
                using var doc = JsonDocument.Parse(output.JsonValue);
                var root = doc.RootElement;
                if (root.TryGetProperty("SampleCount", out var sc)) sampleCount = sc.GetInt32();
                if (root.TryGetProperty("SampleRate", out var sr)) sampleRate = sr.GetInt32();
                if (root.TryGetProperty("Channels", out var ch)) channels = ch.GetInt32();
            }
            catch { }
        }
        double durationSec = sampleRate > 0 && sampleCount > 0 ? sampleCount / (double)sampleRate : 0;
        if (output.AudioWav is { Length: > 44 } wav && durationSec <= 0)
        {
            int byteRate = BitConverter.ToInt32(wav, 28);
            int dataBytes = wav.Length - 44;
            if (byteRate > 0) durationSec = dataBytes / (double)byteRate;
        }
        if (durationSec <= 0 && output.AudioWav is not { Length: > 44 })
            return false;

        string FormatTime(double seconds)
        {
            if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
            var ts = TimeSpan.FromSeconds(seconds);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes}:{ts.Seconds:D2}";
        }

        var playBtn = new Button
        {
            Text = "▶",
            FontSize = 13,
            TextColor = Color.FromArgb("#1f1f22"),
            BackgroundColor = Colors.Transparent,
            BorderWidth = 0,
            Padding = 0,
            WidthRequest = 28,
            HeightRequest = 28,
            CornerRadius = 14,
            VerticalOptions = LayoutOptions.Center,
        };
        var timeLabel = new Label
        {
            Text = $"{FormatTime(0)} / {FormatTime(durationSec)}",
            FontSize = 12,
            TextColor = Color.FromArgb("#222226"),
            VerticalOptions = LayoutOptions.Center,
            LineBreakMode = LineBreakMode.NoWrap,
        };
        var slider = new Slider
        {
            Minimum = 0,
            Maximum = Math.Max(0.01, durationSec),
            Value = 0,
            MinimumTrackColor = Color.FromArgb("#5f5f66"),
            MaximumTrackColor = Color.FromArgb("#c8c8ce"),
            ThumbColor = Color.FromArgb("#5f5f66"),
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Center,
        };
        var muteBtn = new Button
        {
            Text = "🔊",
            FontSize = 13,
            TextColor = Color.FromArgb("#1f1f22"),
            BackgroundColor = Colors.Transparent,
            BorderWidth = 0,
            Padding = 0,
            WidthRequest = 28,
            HeightRequest = 28,
            CornerRadius = 14,
            VerticalOptions = LayoutOptions.Center,
        };

        var playerGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
            ColumnSpacing = 10,
            VerticalOptions = LayoutOptions.Center,
        };
        playerGrid.Add(playBtn, 0, 0);
        playerGrid.Add(timeLabel, 1, 0);
        playerGrid.Add(slider, 2, 0);
        playerGrid.Add(muteBtn, 3, 0);

        var pill = new Border
        {
            BackgroundColor = Colors.White,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 22 },
            HeightRequest = 44,
            Padding = new Thickness(12, 0),
            Content = playerGrid,
        };
        card.Add(pill);

#if WINDOWS
        if (output.AudioWav is { Length: > 44 } wavBytes)
        {
            var stream = new MemoryStream(wavBytes, writable: false);
            var ras = stream.AsRandomAccessStream();
            var mediaSource = global::Windows.Media.Core.MediaSource.CreateFromStream(ras, "audio/wav");
            var player = new global::Windows.Media.Playback.MediaPlayer
            {
                Source = mediaSource,
                AutoPlay = false,
            };
            bool isPlaying = false;
            bool isMuted = false;
            bool isDragging = false;
            bool updatingSlider = false;
            bool disposed = false;

            var timer = Dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += (_, _) =>
            {
                if (disposed || !isPlaying) return;
                double dur = player.PlaybackSession.NaturalDuration.TotalSeconds;
                if (dur <= 0 || !double.IsFinite(dur)) dur = durationSec;
                double pos = Math.Clamp(player.PlaybackSession.Position.TotalSeconds, 0, Math.Max(0.01, dur));
                if (Math.Abs(slider.Maximum - Math.Max(0.01, dur)) > 0.05) slider.Maximum = Math.Max(0.01, dur);
                timeLabel.Text = $"{FormatTime(pos)} / {FormatTime(dur)}";
                if (!isDragging)
                {
                    updatingSlider = true;
                    slider.Value = pos;
                    updatingSlider = false;
                }
            };

            player.MediaEnded += (_, _) => Dispatcher.Dispatch(() =>
            {
                if (disposed) return;
                isPlaying = false;
                timer.Stop();
                playBtn.Text = "▶";
                try { player.PlaybackSession.Position = TimeSpan.Zero; } catch { }
                updatingSlider = true;
                slider.Value = 0;
                updatingSlider = false;
                timeLabel.Text = $"{FormatTime(0)} / {FormatTime(durationSec)}";
            });

            playBtn.Clicked += (_, _) =>
            {
                if (disposed) return;
                if (isPlaying)
                {
                    player.Pause();
                    isPlaying = false;
                    timer.Stop();
                    playBtn.Text = "▶";
                }
                else
                {
                    player.Play();
                    isPlaying = true;
                    timer.Start();
                    playBtn.Text = "❚❚";
                }
            };

            muteBtn.Clicked += (_, _) =>
            {
                if (disposed) return;
                isMuted = !isMuted;
                player.IsMuted = isMuted;
                muteBtn.Text = isMuted ? "🔇" : "🔊";
            };

            slider.DragStarted += (_, _) => isDragging = true;
            slider.DragCompleted += (_, _) =>
            {
                isDragging = false;
                if (disposed) return;
                try { player.PlaybackSession.Position = TimeSpan.FromSeconds(slider.Value); } catch { }
                timeLabel.Text = $"{FormatTime(slider.Value)} / {FormatTime(durationSec)}";
            };
            slider.ValueChanged += (_, args) =>
            {
                if (disposed || updatingSlider || isDragging) return;
                try { player.PlaybackSession.Position = TimeSpan.FromSeconds(args.NewValue); } catch { }
                timeLabel.Text = $"{FormatTime(args.NewValue)} / {FormatTime(durationSec)}";
            };

            _tryoutOutputCleanups.Add(() =>
            {
                disposed = true;
                timer.Stop();
                try { player.Pause(); } catch { }
                try { player.Source = null; } catch { }
                try { player.Dispose(); } catch { }
                try { mediaSource.Dispose(); } catch { }
                try { ras.Dispose(); } catch { }
                try { stream.Dispose(); } catch { }
            });
        }
        else
        {
            playBtn.IsEnabled = false;
            slider.IsEnabled = false;
            muteBtn.IsEnabled = false;
        }
#else
        playBtn.IsEnabled = false;
        slider.IsEnabled = false;
        muteBtn.IsEnabled = false;
#endif

        if (!string.IsNullOrWhiteSpace(output.Text))
        {
            ToolTipProperties.SetText(pill, output.Text);
            card.Add(new Label
            {
                Text = output.Text,
                TextColor = Colors.Gray,
                FontSize = 10,
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }
        return true;
    }

    private bool TryBuildTryoutPositionCardBody(VerticalStackLayout card, EffectTryoutOutputValue output)
    {
        if (string.IsNullOrWhiteSpace(output.JsonValue)) return false;
        int x = 0, y = 0, w = 0, h = 0;
        bool isDelta = false;
        float rotation = 0f, opacity = 1f;
        try
        {
            using var doc = JsonDocument.Parse(output.JsonValue);
            var root = doc.RootElement;
            if (root.TryGetProperty("TargetX", out var px)) x = px.GetInt32();
            if (root.TryGetProperty("TargetY", out var py)) y = py.GetInt32();
            if (root.TryGetProperty("TargetWidth", out var pw)) w = pw.GetInt32();
            if (root.TryGetProperty("TargetHeight", out var ph)) h = ph.GetInt32();
            if (root.TryGetProperty("IsDelta", out var pd)) isDelta = pd.GetBoolean();
            if (root.TryGetProperty("Rotation", out var pr)) rotation = pr.GetSingle();
            if (root.TryGetProperty("Opacity", out var po)) opacity = po.GetSingle();
        }
        catch { return false; }

        int projW = Math.Max(1, _page?.ProjectInfo.RelativeWidth ?? ParseIntOr(_tryoutWidthEntry?.Text, 1920));
        int projH = Math.Max(1, _page?.ProjectInfo.RelativeHeight ?? ParseIntOr(_tryoutHeightEntry?.Text, 1080));
        int opacityPct = (int)Math.Round(Math.Clamp(opacity, 0f, 1f) * 100f);

        var summaryRow = new Microsoft.Maui.Controls.FlexLayout
        {
            Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
            AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Center,
        };
        summaryRow.Children.Add(new Label
        {
            Text = $"({x},{y},{w},{h}) @ {projW}×{projH}  旋转: {rotation:0.##}°  透明度: {opacityPct}%  增量: ",
            TextColor = Color.FromArgb("#f2c94c"),
            FontSize = 12,
            VerticalOptions = LayoutOptions.Center,
        });
        summaryRow.Children.Add(new Border
        {
            WidthRequest = 14,
            HeightRequest = 14,
            StrokeShape = new RoundRectangle { CornerRadius = 3 },
            BackgroundColor = isDelta ? Color.FromArgb("#4CAF50") : Colors.Transparent,
            Stroke = isDelta ? Color.FromArgb("#4CAF50") : Color.FromArgb("#707078"),
            StrokeThickness = 1,
            Padding = 0,
            VerticalOptions = LayoutOptions.Center,
            Content = isDelta
                ? new Label
                {
                    Text = "✓",
                    TextColor = Colors.White,
                    FontSize = 10,
                    FontAttributes = FontAttributes.Bold,
                    HorizontalTextAlignment = TextAlignment.Center,
                    VerticalTextAlignment = TextAlignment.Center,
                }
                : null,
        });
        card.Add(summaryRow);

        card.Add(new Border
        {
            BackgroundColor = Colors.Black,
            Stroke = Color.FromArgb("#444"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 4 },
            HeightRequest = 170,
            Content = new GraphicsView
            {
                Drawable = new TryoutPositionPreviewDrawable(x, y, w, h, projW, projH, rotation, opacity, isDelta),
                InputTransparent = true,
            },
        });
        return true;
    }

    private sealed class TryoutPositionPreviewDrawable(
        int targetX, int targetY, int targetW, int targetH,
        int projW, int projH, float rotationDeg, float opacity, bool isDelta) : IDrawable
    {
        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.SaveState();
            canvas.Antialias = true;
            canvas.FillColor = Colors.Black;
            canvas.FillRectangle(dirtyRect);

            const float pad = 8f;
            float availW = Math.Max(1f, dirtyRect.Width - pad * 2f);
            float availH = Math.Max(1f, dirtyRect.Height - pad * 2f);
            float scale = Math.Min(availW / projW, availH / projH);
            float frameW = projW * scale;
            float frameH = projH * scale;
            float frameX = dirtyRect.X + (dirtyRect.Width - frameW) * 0.5f;
            float frameY = dirtyRect.Y + (dirtyRect.Height - frameH) * 0.5f;

            // Project canvas boundary
            canvas.StrokeColor = Color.FromArgb("#2e2e36");
            canvas.StrokeSize = 1f;
            canvas.DrawRectangle(frameX, frameY, frameW, frameH);

            float drawW = targetW > 0 ? targetW * scale : (isDelta ? frameW * 0.22f : 0f);
            float drawH = targetH > 0 ? targetH * scale : (isDelta ? frameH * 0.22f : 0f);
            if (targetW > 0 && drawW < 8f) drawW = 8f;
            if (targetH > 0 && drawH < 8f) drawH = 8f;

            float cx = isDelta
                ? frameX + frameW * 0.5f + targetX * scale
                : frameX + (targetX + targetW * 0.5f) * scale;
            float cy = isDelta
                ? frameY + frameH * 0.5f + targetY * scale
                : frameY + (targetY + targetH * 0.5f) * scale;

            canvas.Translate(cx, cy);
            canvas.Rotate(rotationDeg);

            float clampedAlpha = Math.Clamp(opacity, 0f, 1f);
            var fill = Color.FromArgb("#E040FB").WithAlpha(clampedAlpha);
            canvas.FillColor = fill;
            canvas.FillRectangle(-drawW * 0.5f, -drawH * 0.5f, drawW, drawH);

            if (clampedAlpha < 0.2f || drawW <= 10f || drawH <= 10f)
            {
                canvas.StrokeColor = Color.FromArgb("#E040FB");
                canvas.StrokeSize = 1f;
                canvas.DrawRectangle(-drawW * 0.5f, -drawH * 0.5f, drawW, drawH);
            }

            canvas.RestoreState();
        }
    }

    private bool TryBuildTryoutSpeedCardBody(VerticalStackLayout card, EffectTryoutOutputValue output)
    {
        if (string.IsNullOrWhiteSpace(output.JsonValue)) return false;
        string name = "";
        uint inputLength = 0, outputLength = 0, queryFrame = 0;
        uint[]? frameMap = null;
        var samples = new List<(uint OutputFrame, uint SourceFrame)>();
        try
        {
            using var doc = JsonDocument.Parse(output.JsonValue);
            var root = doc.RootElement;
            if (root.TryGetProperty("Name", out var pn)) name = pn.GetString() ?? "";
            if (root.TryGetProperty("InputLength", out var pi)) inputLength = pi.GetUInt32();
            if (root.TryGetProperty("OutputLength", out var po)) outputLength = po.GetUInt32();
            if (root.TryGetProperty("QueryFrame", out var pq)) queryFrame = pq.GetUInt32();
            if (root.TryGetProperty("FrameMap", out var pf) && pf.ValueKind == JsonValueKind.Array)
            {
                frameMap = new uint[pf.GetArrayLength()];
                int idx = 0;
                foreach (var el in pf.EnumerateArray())
                    frameMap[idx++] = el.GetUInt32();
            }
            if (root.TryGetProperty("Samples", out var ps) && ps.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in ps.EnumerateArray())
                {
                    uint of = el.TryGetProperty("OutputFrame", out var oEl) ? oEl.GetUInt32() : 0;
                    uint sf = el.TryGetProperty("SourceFrame", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetUInt32() : 0;
                    samples.Add((of, sf));
                }
            }
        }
        catch { return false; }

        uint? EvaluateTargetFrame(uint sourceFrame)
        {
            if (frameMap is { Length: > 0 })
            {
                uint clamped = (uint)Math.Min(sourceFrame, (uint)(frameMap.Length - 1));
                return frameMap[clamped];
            }
            if (samples.Count == 0) return null;
            if (samples.Count == 1) return samples[0].SourceFrame;
            if (sourceFrame <= samples[0].OutputFrame) return samples[0].SourceFrame;
            for (int i = 1; i < samples.Count; i++)
            {
                var prev = samples[i - 1];
                var next = samples[i];
                if (sourceFrame <= next.OutputFrame)
                {
                    double span = Math.Max(1, next.OutputFrame - (double)prev.OutputFrame);
                    double t = (sourceFrame - prev.OutputFrame) / span;
                    return (uint)Math.Round(prev.SourceFrame + (next.SourceFrame - (double)prev.SourceFrame) * t);
                }
            }
            return samples[^1].SourceFrame;
        }

        card.Add(new Label
        {
            Text = $"{name}: 长度 {inputLength} → {outputLength} 帧",
            TextColor = Color.FromArgb("#f2c94c"),
            FontSize = 12,
            LineBreakMode = LineBreakMode.WordWrap,
        });

        var curveDrawable = new TryoutSpeedCurveDrawable(frameMap, samples, inputLength, outputLength, queryFrame, EvaluateTargetFrame(queryFrame));
        var curveView = new GraphicsView
        {
            Drawable = curveDrawable,
            InputTransparent = true,
        };
        card.Add(new Border
        {
            BackgroundColor = Color.FromArgb("#151518"),
            Stroke = Color.FromArgb("#444"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 4 },
            HeightRequest = 120,
            Content = curveView,
        });

        var sourceEntry = new Entry
        {
            Text = queryFrame.ToString(CultureInfo.InvariantCulture),
            Keyboard = Keyboard.Numeric,
            WidthRequest = 84,
            FontSize = 12,
            VerticalOptions = LayoutOptions.Center,
        };
        var resultLabel = new Label
        {
            Text = EvaluateTargetFrame(queryFrame)?.ToString(CultureInfo.InvariantCulture) ?? "-",
            TextColor = Color.FromArgb("#f2c94c"),
            FontAttributes = FontAttributes.Bold,
            FontSize = 13,
            VerticalOptions = LayoutOptions.Center,
        };
        uint maxFrame = outputLength > 0 ? outputLength - 1 : 0;
        var rangeLabel = new Label
        {
            Text = $"(0–{maxFrame})",
            TextColor = Colors.Gray,
            FontSize = 10,
            VerticalOptions = LayoutOptions.Center,
        };

        sourceEntry.TextChanged += (_, args) =>
        {
            if (uint.TryParse(args.NewTextValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f))
            {
                var mapped = EvaluateTargetFrame(f);
                resultLabel.Text = mapped?.ToString(CultureInfo.InvariantCulture) ?? "-";
                curveDrawable.SetQuery(outputLength > 0 ? Math.Min(f, outputLength - 1) : 0, mapped);
                curveView.Invalidate();
            }
            else
            {
                resultLabel.Text = "-";
            }
        };

        var queryRow = new HorizontalStackLayout { Spacing = 8, VerticalOptions = LayoutOptions.Center };
        queryRow.Add(new Label { Text = "源帧", TextColor = Colors.LightGray, FontSize = 12, VerticalOptions = LayoutOptions.Center });
        queryRow.Add(sourceEntry);
        queryRow.Add(rangeLabel);
        queryRow.Add(new Label { Text = "→ 目标帧:", TextColor = Colors.LightGray, FontSize = 12, VerticalOptions = LayoutOptions.Center });
        queryRow.Add(resultLabel);
        card.Add(queryRow);

        return true;
    }

    private sealed class TryoutSpeedCurveDrawable(
        uint[]? frameMap,
        List<(uint OutputFrame, uint SourceFrame)> samples,
        uint inputLength,
        uint outputLength,
        uint queryFrame,
        uint? mappedFrame) : IDrawable
    {
        private uint _queryFrame = queryFrame;
        private uint? _mappedFrame = mappedFrame;

        public void SetQuery(uint queryFrame, uint? mappedFrame)
        {
            _queryFrame = queryFrame;
            _mappedFrame = mappedFrame;
        }

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.SaveState();
            canvas.Antialias = true;
            canvas.FillColor = Color.FromArgb("#151518");
            canvas.FillRectangle(dirtyRect);

            const float padL = 12f, padR = 12f, padT = 10f, padB = 12f;
            float w = Math.Max(1f, dirtyRect.Width - padL - padR);
            float h = Math.Max(1f, dirtyRect.Height - padT - padB);
            float left = dirtyRect.X + padL;
            float top = dirtyRect.Y + padT;

            // Subtle grid
            canvas.StrokeColor = Color.FromArgb("#26262d");
            canvas.StrokeSize = 1f;
            for (int i = 0; i <= 4; i++)
            {
                float y = top + h * (i / 4f);
                canvas.DrawLine(left, y, left + w, y);
                float x = left + w * (i / 4f);
                canvas.DrawLine(x, top, x, top + h);
            }

            float maxX = Math.Max(1f, outputLength > 1 ? outputLength - 1 : 1);
            float maxY = Math.Max(1f, inputLength > 1 ? inputLength - 1 : 1);
            if (frameMap is { Length: > 0 })
            {
                foreach (var v in frameMap)
                    if (v > maxY) maxY = v;
            }
            else
            {
                foreach (var s in samples)
                    if (s.SourceFrame > maxY) maxY = s.SourceFrame;
            }

            PointF ToPoint(double fx, double fy) => new(
                left + (float)(Math.Clamp(fx / maxX, 0, 1) * w),
                top + h - (float)(Math.Clamp(fy / maxY, 0, 1) * h));

            var path = new PathF();
            bool started = false;
            if (frameMap is { Length: > 0 })
            {
                int step = Math.Max(1, frameMap.Length / 160);
                for (int i = 0; i < frameMap.Length; i += step)
                {
                    var p = ToPoint(i, frameMap[i]);
                    if (!started) { path.MoveTo(p); started = true; }
                    else path.LineTo(p);
                }
                var last = ToPoint(frameMap.Length - 1, frameMap[^1]);
                if (started) path.LineTo(last);
            }
            else if (samples.Count > 0)
            {
                foreach (var s in samples)
                {
                    var p = ToPoint(s.OutputFrame, s.SourceFrame);
                    if (!started) { path.MoveTo(p); started = true; }
                    else path.LineTo(p);
                }
            }

            if (started)
            {
                canvas.StrokeColor = Color.FromArgb("#26A69A");
                canvas.StrokeSize = 2f;
                canvas.DrawPath(path);
            }

            if (_mappedFrame is { } mf)
            {
                var pt = ToPoint(_queryFrame, mf);
                canvas.StrokeColor = Color.FromArgb("#66f2c94c");
                canvas.StrokeSize = 1f;
                canvas.StrokeDashPattern = [3, 3];
                canvas.DrawLine(pt.X, top, pt.X, top + h);
                canvas.DrawLine(left, pt.Y, left + w, pt.Y);
                canvas.StrokeDashPattern = null;

                canvas.FillColor = Color.FromArgb("#f2c94c");
                canvas.FillCircle(pt.X, pt.Y, 4.5f);
            }

            canvas.RestoreState();
        }
    }
}
