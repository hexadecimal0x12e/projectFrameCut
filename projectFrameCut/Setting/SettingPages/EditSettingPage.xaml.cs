namespace projectFrameCut.Setting.SettingPages;

using CommunityToolkit.Maui.Extensions;
using CommunityToolkit.Maui.Views;
using projectFrameCut.DraftStuff;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.ViewModels;
using System.Globalization;
using static SettingManager.SettingsManager;
using projectFrameCut.Shared;
using projectFrameCut.Services;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Effect;
using projectFrameCut.LivePreview;
using projectFrameCut.InteractableEditor;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using RoundRectangle = Microsoft.Maui.Controls.Shapes.RoundRectangle;

public partial class EditSettingPage : ContentPage
{
    public PropertyPanelBuilder rootPPB;

    public readonly Dictionary<string, string> ProxyStringMapping = new Dictionary<string, string>
    {
        { SettingLocalizedResources.Edit_ProxyOption_Ask, "ask" },
        { SettingLocalizedResources.Edit_ProxyOption_Always, "always" },
        { SettingLocalizedResources.Edit_ProxyOption_Never, "never" },

    };
    public readonly Dictionary<string, string> OrderOptionStringMapping = new Dictionary<string, string>
    {
        { Localized.AssetPage_OrderBy_AddDate, "date" },
        { Localized.AssetPage_OrderBy_Name, "name" },

    };

    public readonly Dictionary<string, string> TransformOrderStringMapping = new()
    {
        [Localized.Transform_AfterEffects] = nameof(TransformRenderOrder.AfterEffects),
        [Localized.Transform_BeforeEffects] = nameof(TransformRenderOrder.BeforeEffects)
    };

    readonly Dictionary<string, long> DynamicPreviewResolutionOptions = DynamicPreviewSettings.TargetResolutionOptions;

    public EditSettingPage()
    {
        Title = Localized.MainSettingsPage_Tab_Edit;
        BuildPPB();
    }

    private readonly Dictionary<string, bool> _expanderStates = new(StringComparer.Ordinal)
    {
        ["tabs"] = false,
        ["preview_playback"] = true,
        ["preview_resolution"] = false,
        ["preview_warmup"] = false,
        ["misc"] = false,
    };

    private Expander BuildExpander(string key, string title, string? subtitle, PropertyPanelBuilder contentBuilder)
    {
        var expanded = _expanderStates.GetValueOrDefault(key, false);
        var chevron = new Label
        {
            Text = expanded ? "▾" : "▸",
            FontSize = 14,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        var headerText = new VerticalStackLayout
        {
            Spacing = 2,
            VerticalOptions = LayoutOptions.Center,
        };
        headerText.Children.Add(new Label
        {
            Text = title,
            FontSize = 18,
            FontAttributes = FontAttributes.Bold,
            VerticalOptions = LayoutOptions.Center,
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            headerText.Children.Add(new Label
            {
                Text = subtitle,
                FontSize = 12,
                TextColor = Colors.Gray,
            });
        }
        var headerGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
            },
            Padding = new Thickness(4, 6),
        };
        headerGrid.Add(chevron, 0, 0);
        headerGrid.Add(headerText, 1, 0);

        var expander = new Expander
        {
            IsExpanded = expanded,
            Header = headerGrid,
            Content = new Border
            {
                Padding = new Thickness(16, 4, 4, 8),
                StrokeThickness = 0,
                BackgroundColor = Colors.Transparent,
                Content = contentBuilder.ListenToChanges(SettingInvoker).Build(),
            },
        };
        expander.ExpandedChanged += (_, e) =>
        {
            _expanderStates[key] = e.IsExpanded;
            chevron.Text = e.IsExpanded ? "▾" : "▸";
        };
        return expander;
    }

    async void BuildPPB()
    {
        var playbackMode = DynamicPreviewSettings.PlaybackMode;
        var playbackModeOptions = DynamicPreviewSettings.PlaybackModeOptions;
        var diskCacheOptions = DynamicPreviewSettings.DiskCacheOptions;
        var warmupEnabled = IsBoolSettingTrueOrDefault("Edit_PreviewWarmupEnabled", true);

        var editorPPB = new PropertyPanelBuilder()
            .AppendWhen(DeviceInfo.Idiom != DeviceIdiom.Desktop, c => c.AddCheckbox("Edit_EnableMultiWindow", SettingLocalizedResources.Edit_EnableMultiWindow, IsBoolSettingTrueOrDefault("Edit_EnableMultiWindow", true)))
            .AppendWhen(IsBoolSettingTrueOrDefault("Edit_EnableMultiWindow", true), c => c.AddCheckbox("Edit_RememberWindowLayout", SettingLocalizedResources.Edit_RememberWindowLayout, IsBoolSettingTrueOrDefault("Edit_RememberWindowLayout", true)))
            .AddCheckbox(HistoryGraphView.PreferToWindowSettingKey, SettingLocalizedResources.Edit_HistoryPreferToWindow, HistoryGraphView.PreferToWindow)
            .AddCheckbox("Edit_EnableQuickCommandShortcuts", SettingLocalizedResources.Edit_EnableQuickCommandShortcuts, IsBoolSettingTrue("Edit_EnableQuickCommandShortcuts"))
            .AddEntry("Edit_DefaultInfLengthClipLength", SettingLocalizedResources.Edit_DefaultInfLengthClipLength, GetSettingAs("Edit_DefaultInfLengthClipLength", 300, 300).ToString(), "300")
            .AddPicker("Edit_DefaultTransformRenderOrder", SettingLocalizedResources.Edit_DefaultTransformRenderOrder,
                TransformOrderStringMapping.Keys.ToArray(), TransformOrderStringMapping.First(p => p.Value == TransformServices.DefaultRenderOrder.ToString()).Key);

        var tabsPPB = new PropertyPanelBuilder()
            .AddCustomChild(BuildClipInfoTabOrder())
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Edit_AddViewTabOrder, SettingLocalizedResources.Edit_ClipInfoTabOrder_Subtitle))
            .AddCustomChild(BuildProjectAddClipTabOrder());

        var previewPlaybackPPB = new PropertyPanelBuilder()
            .AddPicker(DynamicPreviewSettings.PlaybackModeSettingKey, SettingLocalizedResources.Edit_PreviewPlaybackMode, playbackModeOptions.Keys.ToArray(), playbackModeOptions.FirstOrDefault(p => p.Value == playbackMode.ToString()).Key ?? playbackModeOptions.Keys.First())
            .AppendWhen(playbackMode == DynamicPreviewPlaybackMode.RealtimeFirst, c => c.AddEntry(DynamicPreviewSettings.RealtimeFallbackSecondsSettingKey, SettingLocalizedResources.Edit_RealtimeFallbackSeconds, DynamicPreviewSettings.RealtimeFallbackSeconds.ToString(CultureInfo.InvariantCulture), "5"))
            .AppendWhen(playbackMode != DynamicPreviewPlaybackMode.RealtimeOnly, c => c
                .AddPicker(DynamicPreviewSettings.DiskCacheSettingKey, SettingLocalizedResources.Edit_CacheDecodedPreviewFrames, diskCacheOptions.Keys.ToArray(), diskCacheOptions.FirstOrDefault(p => p.Value == DynamicPreviewSettings.DiskCacheMode).Key ?? diskCacheOptions.Keys.First())
                .AddEntry(DynamicPreviewSettings.BufferSecondsSettingKey, SettingLocalizedResources.Edit_DynamicPreviewBufferSeconds, DynamicPreviewSettings.BufferSeconds.ToString(CultureInfo.InvariantCulture), "5")
                .AddEntry("Edit_DynamicPreviewClipPoolMiB", SettingLocalizedResources.Edit_DynamicPreviewClipPoolMiB, GetSetting("Edit_DynamicPreviewClipPoolMiB", "64"), "64"));

        var previewResolutionAndHostPPB = new PropertyPanelBuilder()
            .AddPicker(DynamicPreviewSettings.TargetPixelsSettingKey, SettingLocalizedResources.Edit_DynamicPreviewTargetResolution, DynamicPreviewResolutionOptions.Keys.ToArray(), DynamicPreviewResolutionOptions.FirstOrDefault(p => p.Value == DynamicPreview.TargetResolutionPixels).Key ?? DynamicPreviewResolutionOptions.Keys.First())
            .AddEntry("Edit_DynamicPreviewTimeout", SettingLocalizedResources.Edit_DynamicPreviewTimeout, GetSetting("Edit_DynamicPreviewTimeout", "5000"), "5000")
            .AddCheckbox("Edit_UseNativeLightweightView", SettingLocalizedResources.Edit_UseNativeLightweightView, IsBoolSettingTrueOrDefault("Edit_UseNativeLightweightView", true));

        var previewWarmupPPB = new PropertyPanelBuilder()
            .AddCheckbox("Edit_PreviewWarmupEnabled", SettingLocalizedResources.Edit_PreviewWarmupEnabled, warmupEnabled)
            .AppendWhen(warmupEnabled, c => c.AddEntry("Edit_PreviewWarmupSeconds", SettingLocalizedResources.Edit_PreviewWarmupSeconds, GetSetting("Edit_PreviewWarmupSeconds", "5"), "5"));

        var miscPPB = new PropertyPanelBuilder()
            .AddCheckbox("Edit_AccelerateControlUpdates", SettingLocalizedResources.Edit_AccelerateControlUpdates, IsBoolSettingTrue("Edit_AccelerateControlUpdates"))
            .AddCheckbox("Edit_Denoise", SettingLocalizedResources.Edit_Denoise, IsBoolSettingTrue("Edit_Denoise"))
            .AddCheckbox("Edit_LockScrollViewAfterSelection", SettingLocalizedResources.Edit_LockScrollViewAfterSelection, IsBoolSettingTrueOrDefault("Edit_LockScrollViewAfterSelection", true))
            .AddCheckbox("Edit_AllowColorAdjustAppearInEffectEditor", SettingLocalizedResources.Edit_AllowColorAdjustAppearInEffectEditor, IsBoolSettingTrue("Edit_AllowColorAdjustAppearInEffectEditor"))
            .AddPicker("Edit_ProxyOption", SettingLocalizedResources.Edit_ProxyOption, ProxyStringMapping.Keys.ToArray(), ProxyStringMapping.FirstOrDefault(k => k.Value == GetSetting("Edit_ProxyOption", "ask"), new KeyValuePair<string, string>(SettingLocalizedResources.Edit_ProxyOption_Ask, "ask")).Key)
            .AddButton(SettingLocalizedResources.Edit_ResetQuickCommands, ResetQuickCommands);

        rootPPB = new();
        rootPPB
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Edit_EditorPreference, SettingLocalizedResources.Edit_EditorPreference_Subtitle))
            .AddFromAnother(editorPPB)
            .AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Edit_ClipInfoTabOrder, SettingLocalizedResources.Edit_ClipInfoTabOrder_Subtitle))
            .AddFromAnother(tabsPPB)
            .AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Edit_PreviewOption, SettingLocalizedResources.Edit_PreviewOption_Subtitle))
            .AddCustomChild(BuildExpander("preview_playback", SettingLocalizedResources.Edit_PreviewGroup_PlaybackAndCache, null, previewPlaybackPPB))
            .AddCustomChild(BuildExpander("preview_resolution", SettingLocalizedResources.Edit_PreviewGroup_ResolutionAndHost, null, previewResolutionAndHostPPB))
            .AddCustomChild(BuildExpander("preview_warmup", SettingLocalizedResources.Edit_PreviewWarmupEnabled, null, previewWarmupPPB))
            .AddSeparator()
            .AddText(new SingleLineLabel(SettingLocalizedResources.Edit_MiscOption, 25))
            .AddFromAnother(miscPPB);

        Dispatcher.Dispatch(() =>
        {
            Content = rootPPB.ListenToChanges(SettingInvoker).BuildWithScrollView();
        });
    }

    private View BuildClipInfoTabOrder()
    {
        var order = ClipInfoBuilder.GetTabOrder().ToList();
        var titles = ClipInfoBuilder.GetTabOrderOptions().ToDictionary(t => t.Tag, t => t.Header);
        var list = new HorizontalStackLayout { Spacing = 2, Padding = new Thickness(5, 5, 5, 0) };
        var rows = new Dictionary<string, Border>();
        foreach (var tag in order)
        {
            var row = new Border
            {
                Stroke = Colors.Gray,
                StrokeThickness = 0.5,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(6, 6, 0, 0) },
                BackgroundColor = Colors.Gray,
                Margin = new Thickness(0, 2, 2, 0),
                Padding = new Thickness(10, 6),
                Content = new Label
                {
                    Text = titles[tag],
                    VerticalOptions = LayoutOptions.Center,
                    HorizontalOptions = LayoutOptions.Center,
                    Margin = new Thickness(8, 4),
                    TextColor = Colors.Black
                }
            };
            var drag = new DragGestureRecognizer { CanDrag = true };
            drag.DragStarting += (_, e) =>
            {
                e.Data.Properties[ClipInfoBuilder.TabOrderSettingKey] = tag;
                e.Data.Text = titles[tag];
            };
            row.GestureRecognizers.Add(drag);

            var drop = new DropGestureRecognizer { AllowDrop = true };
            drop.DragOver += (_, e) =>
            {
                var allowed = e.Data.Properties.TryGetValue(ClipInfoBuilder.TabOrderSettingKey, out var source)
                    && source is string t && t != tag && rows.ContainsKey(t);
                e.AcceptedOperation = allowed ? DataPackageOperation.Copy : DataPackageOperation.None;
                row.Stroke = allowed ? Colors.CornflowerBlue : Colors.Gray;
                row.StrokeThickness = allowed ? 2 : 0.5;
            };
            drop.DragLeave += (_, _) =>
            {
                row.Stroke = Colors.Gray;
                row.StrokeThickness = 0.5;
            };
            drop.Drop += (_, e) =>
            {
                row.Stroke = Colors.Gray;
                row.StrokeThickness = 0.5;
                if (!e.Data.Properties.TryGetValue(ClipInfoBuilder.TabOrderSettingKey, out var source)
                    || source is not string t || t == tag || !rows.ContainsKey(t)) return;
                e.Handled = true;
                var from = order.IndexOf(t);
                var to = order.IndexOf(tag);
                if (e.GetPosition(row) is { } p && p.X >= row.Width / 2) to++;
                if (from < to) to--;
                if (from == to) return;
                order.RemoveAt(from);
                order.Insert(to, t);
                WriteSetting(ClipInfoBuilder.TabOrderSettingKey, string.Join(",", order));
                list.Children.Remove(rows[t]);
                list.Children.Insert(to, rows[t]);
                LogDiagnostic($"Clip info tab order changed to {string.Join(",", order)}.");
            };
            row.GestureRecognizers.Add(drop);
            rows.Add(tag, row);
            list.Children.Add(row);
        }
        var reset = new Button { Text = SettingLocalizedResources.Edit_ClipInfoTabOrder_Reset, HorizontalOptions = LayoutOptions.Start };
        reset.Clicked += (_, _) =>
        {
            WriteSetting(ClipInfoBuilder.TabOrderSettingKey, "");
            LogDiagnostic("Clip info tab order reset to default.");
            BuildPPB();
        };
        return new VerticalStackLayout
        {
            Spacing = 8,
            Margin = new Thickness(12, 0),
            Children =
            {
                new Border
                {
                    StrokeThickness = 0,
                    BackgroundColor = Color.FromArgb("#80404040"),
                    Content = new ScrollView
                    {
                        Orientation = ScrollOrientation.Horizontal,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Default,
                        Content = list
                    }
                },
                reset
            }
        };
    }

    private View BuildProjectAddClipTabOrder()
    {
        var order = ProjectAddClipView.GetTabOrder().ToList();
        var titles = ProjectAddClipView.GetTabOrderOptions().ToDictionary(t => t.Tag, t => t.Header);
        var list = new HorizontalStackLayout { Spacing = 2, Padding = new Thickness(5, 5, 5, 0) };
        var rows = new Dictionary<string, Border>();
        foreach (var tag in order)
        {
            var row = new Border
            {
                Stroke = Colors.Gray,
                StrokeThickness = 0.5,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(6, 6, 0, 0) },
                BackgroundColor = Colors.Gray,
                Margin = new Thickness(0, 2, 2, 0),
                Padding = new Thickness(10, 6),
                Content = new Label
                {
                    Text = titles[tag],
                    VerticalOptions = LayoutOptions.Center,
                    HorizontalOptions = LayoutOptions.Center,
                    Margin = new Thickness(8, 4),
                    TextColor = Colors.Black
                }
            };
            var drag = new DragGestureRecognizer { CanDrag = true };
            drag.DragStarting += (_, e) =>
            {
                e.Data.Properties[ProjectAddClipView.TabOrderSettingKey] = tag;
                e.Data.Text = titles[tag];
            };
            row.GestureRecognizers.Add(drag);

            var drop = new DropGestureRecognizer { AllowDrop = true };
            drop.DragOver += (_, e) =>
            {
                var allowed = e.Data.Properties.TryGetValue(ProjectAddClipView.TabOrderSettingKey, out var source)
                    && source is string t && t != tag && rows.ContainsKey(t);
                e.AcceptedOperation = allowed ? DataPackageOperation.Copy : DataPackageOperation.None;
                row.Stroke = allowed ? Colors.CornflowerBlue : Colors.Gray;
                row.StrokeThickness = allowed ? 2 : 0.5;
            };
            drop.DragLeave += (_, _) =>
            {
                row.Stroke = Colors.Gray;
                row.StrokeThickness = 0.5;
            };
            drop.Drop += (_, e) =>
            {
                row.Stroke = Colors.Gray;
                row.StrokeThickness = 0.5;
                if (!e.Data.Properties.TryGetValue(ProjectAddClipView.TabOrderSettingKey, out var source)
                    || source is not string t || t == tag || !rows.ContainsKey(t)) return;
                e.Handled = true;
                var from = order.IndexOf(t);
                var to = order.IndexOf(tag);
                if (e.GetPosition(row) is { } p && p.X >= row.Width / 2) to++;
                if (from < to) to--;
                if (from == to) return;
                order.RemoveAt(from);
                order.Insert(to, t);
                WriteSetting(ProjectAddClipView.TabOrderSettingKey, string.Join(",", order));
                list.Children.Remove(rows[t]);
                list.Children.Insert(to, rows[t]);
                LogDiagnostic($"Add clip tab order changed to {string.Join(",", order)}.");
            };
            row.GestureRecognizers.Add(drop);
            rows.Add(tag, row);
            list.Children.Add(row);
        }
        var reset = new Button { Text = SettingLocalizedResources.Edit_ClipInfoTabOrder_Reset, HorizontalOptions = LayoutOptions.Start };
        reset.Clicked += (_, _) =>
        {
            WriteSetting(ProjectAddClipView.TabOrderSettingKey, "");
            LogDiagnostic("Add clip tab order reset to default.");
            BuildPPB();
        };
        return new VerticalStackLayout
        {
            Spacing = 8,
            Margin = new Thickness(12, 0),
            Children =
            {
                new Border
                {
                    StrokeThickness = 0,
                    BackgroundColor = Color.FromArgb("#80404040"),
                    Content = new ScrollView
                    {
                        Orientation = ScrollOrientation.Horizontal,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Default,
                        Content = list
                    }
                },
                reset
            }
        };
    }

    private async void ResetQuickCommands(object? sender, EventArgs e)
    {
        if (await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.Advanced_AreYouSure, Localized._OK, Localized._Cancel))
        {
            WriteSetting("Edit_QuickCommands", DraftPage.DefaultQuickCommandOption);
            await DisplayAlertAsync(Localized._Info, Localized._Done, Localized._OK);
        }
    }

    private async void SettingInvoker(PropertyPanelPropertyChangedEventArgs args)
    {
        try
        {
            switch (args.Id)
            {
                case "Edit_AllowColorAdjustAppearInEffectEditor":
                    if (args.Value is bool enabled)
                    {
                        WriteSetting(args.Id, enabled.ToString());
                        MainSettingsPage.SyncSettingToModules();
                    }
                    return;
                case "Edit_DefaultTransformRenderOrder":
                    var order = TransformOrderStringMapping.GetValueOrDefault(args.Value?.ToString() ?? "", nameof(TransformRenderOrder.AfterEffects));
                    WriteSetting(args.Id, order);
                    return;
                case "Edit_ProxyOption":
                    {
                        var mode = ProxyStringMapping.FirstOrDefault(k => k.Key == args.Value as string,
                                                 new KeyValuePair<string, string>("ask", "ask")).Value;
                        WriteSetting("Edit_ProxyOption", mode);
                        return;
                    }

                case DynamicPreviewSettings.PlaybackModeSettingKey:
                    if (args.Value is string modeSelection
                        && DynamicPreviewSettings.PlaybackModeOptions.TryGetValue(modeSelection, out var modeName)
                        && Enum.TryParse<DynamicPreviewPlaybackMode>(modeName, out var selectedMode))
                    {
                        DynamicPreviewSettings.SetPlaybackMode(selectedMode);
                        BuildPPB();
                    }
                    return;
                case DynamicPreviewSettings.RealtimeFallbackSecondsSettingKey:
                    if (int.TryParse(args.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fallbackSeconds)
                        && fallbackSeconds > 0)
                    {
                        WriteSetting(args.Id, fallbackSeconds.ToString(CultureInfo.InvariantCulture));
                        LogDiagnostic($"Realtime preview fallback delay changed to {fallbackSeconds} seconds.");
                    }
                    return;
                case DynamicPreviewSettings.TargetPixelsSettingKey:
                    if (args.Value is string resolution && DynamicPreviewResolutionOptions.TryGetValue(resolution, out var pixels))
                        DynamicPreviewSettings.SetTargetResolution(pixels);
                    return;
                case DynamicPreviewSettings.DiskCacheSettingKey:
                    if (args.Value is string selection && DynamicPreviewSettings.DiskCacheOptions.TryGetValue(selection, out var cacheMode))
                    {
                        WriteSetting(args.Id, cacheMode);
                        LogDiagnostic($"Preview disk cache: {cacheMode}.");
                        BuildPPB();
                    }
                    return;
                case DynamicPreviewSettings.BufferSecondsSettingKey:
                    if (int.TryParse(args.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bufferSeconds)
                        && bufferSeconds > 0)
                    {
                        WriteSetting(args.Id, bufferSeconds.ToString(CultureInfo.InvariantCulture));
                        LogDiagnostic($"Dynamic preview buffer duration changed to {bufferSeconds} seconds.");
                    }
                    return;
                case "Edit_DynamicPreviewClipPoolMiB":
                    if (int.TryParse(args.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var poolMiB)
                        && poolMiB is >= 1 and <= 4096)
                    {
                        WriteSetting(args.Id, poolMiB.ToString(CultureInfo.InvariantCulture));
                        LogDiagnostic($"Dynamic preview clip pool limit changed to {poolMiB} MiB.");
                    }
                    return;
                case "Edit_PreviewWarmupSeconds":
                    if (int.TryParse(args.Value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                        && seconds is >= 1 and <= 60)
                        WriteSetting(args.Id, seconds.ToString(CultureInfo.InvariantCulture));
                    return;
                case "Edit_UpperContentHeight_AutoSave":
                case "Edit_PreviewWarmupEnabled":
                case "Edit_EnableMultiWindow":
                    if (args.Value != null)
                    {
                        WriteSetting(args.Id, args.Value?.ToString() ?? "");
                    }
                    BuildPPB();
                    break;
                default:
                    {
                        if (args.Value != null)
                        {
                            WriteSetting(args.Id, args.Value?.ToString() ?? "");
                        }
                        return;
                    }
            }

        }
        catch (Exception ex)
        {
            await DisplayAlertAsync(Localized._Warn, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }
}
