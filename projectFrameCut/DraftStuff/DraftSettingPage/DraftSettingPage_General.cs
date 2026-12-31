using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using LocalizedResources;
using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Project;
using Path = System.IO.Path;
using Switch = Microsoft.Maui.Controls.Switch;
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace projectFrameCut.DraftStuff;

public partial class DraftSettingPage
{
    #region general
    public ScrollView BuildGeneralTab()
    {
        var enableHDR = parent.ProjectInfo.Properties.TryGetValue("EnableHDR", out var eh) && bool.TryParse(eh, out var result) ? result : false;
        var hasCover = !string.IsNullOrWhiteSpace(parent.ProjectInfo.ThumbPath);
        var writeCoverAsFirstFrame = parent.ProjectInfo.Properties.TryGetValue(WriteCoverAsFirstFrameProperty, out var wcaff) && bool.TryParse(wcaff, out var writeCover) && writeCover;
        PropertyPanelBuilder ppb = new();
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_General_TargetSize, Localized.DraftSettingPage_General_TargetSize_Description));
        ppb.AddEntry("targetFrameRate", Localized.DraftSettingPage_General_TargetFramerate, parent.ProjectInfo.TargetFrameRate.ToString(), "n/a", s => s.IsEnabled = false);
        ppb.AddPicker("relativeResolution", Localized.DraftSettingPage_General_RelativeResultion, [$"{parent.ProjectInfo.RelativeWidth}x{parent.ProjectInfo.RelativeHeight}"], $"{parent.ProjectInfo.RelativeWidth}x{parent.ProjectInfo.RelativeHeight}", s => s.IsEnabled = false);
        ppb.AddCustomChild(new Label { Text = Localized.DraftSettingPage_General_TargetSize_ReadonlyAtProjectMode, TextColor = Colors.Gray, FontSize = 12 });
        ppb.AddCheckbox("enableHDR", Localized.DraftSettingPage_General_EnableHDR, enableHDR, null);
        ppb.AppendWhen(enableHDR, c => c.AddEntry("HdrMaximumBrightness", Localized.DraftSettingPage_General_HDRLimit, parent.ProjectInfo.Properties.TryGetValue("HdrMaximumBrightness", out var hdrMaxiumBrightness) ? hdrMaxiumBrightness : "1000", null, null));
        ppb.AppendWhen(enableHDR, c => c.AddEntry("sdrClipBrightness", Localized.DraftSettingPage_General_SDRBrightness,
            parent.ProjectInfo.Properties.TryGetValue("SdrClipBrightness", out var sdrClipBrightness)
                ? sdrClipBrightness
                : (parent.ProjectInfo.Properties.TryGetValue("sdrClipBrightness", out var legacySdrClipBrightness)
                    ? legacySdrClipBrightness
                    : "203"),
            null, null));
        ppb.AddSeparator();
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_General_Cover, Localized.DraftSettingPage_General_Cover_Description));
        ppb.AddText(new PropertyPanelItemLabel(BuildCoverPicker()));
        ppb.AddCheckbox("writeCoverAsFirstFrame", Localized.DraftSettingPage_General_Cover_WriteAsFirstFrame, writeCoverAsFirstFrame, c => c.IsEnabled = hasCover);
        ppb.AppendWhen(!string.IsNullOrWhiteSpace(parent.ProjectInfo.ThumbPath), c =>
            c.AddButton(Localized.DraftSettingPage_General_Cover_Clear, async (_, _) =>
            {
                try
                {
                    await parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new { ClearCover = true }));
                    tabView.SelectedItem.Content = BuildGeneralTab();
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Clear project cover", this);
                    await ShowInfoAsync(ex.Message);
                }
            }));
        return ppb.ListenToChanges(OnPropertiesChanged).BuildWithScrollView(null);
    }

    private View BuildCoverPicker()
    {
        var placeholder = new Button
        {
            Text = $"＋\n{Localized.DraftSettingPage_General_Cover_Select}",
            HeightRequest = 180,
            HorizontalOptions = LayoutOptions.Fill,
            AutomationId = "ProjectCoverPlaceholder"
        };
        placeholder.IsEnabled = !parent.IsReadonly;
        var panel = new ContentView { Content = placeholder };
        var cancel = new Button { Text = Localized._Cancel, IsVisible = false };
        placeholder.Clicked += async (_, _) => await PickAsync();
        cancel.Clicked += (_, _) => _uploadCancellation?.Cancel();
        View container = parent.IsRemoteProject ? new VerticalStackLayout { Children = { panel, cancel } } : panel;
        if (!string.IsNullOrWhiteSpace(parent.ProjectInfo.ThumbPath)) panel.Loaded += LoadCover;
        return container;

        async void LoadCover(object? sender, EventArgs e)
        {
            panel.Loaded -= LoadCover;
            try
            {
                var cover = await MaintainAsync(ProjectMaintenanceOperation.ReadCover);
                if (cover.Content.Length == 0) return;
                var image = new ImageButton
                {
                    Source = ImageSource.FromStream(() => new MemoryStream(cover.Content, writable: false)),
                    Aspect = Aspect.AspectFit,
                    HeightRequest = 240,
                    Padding = 0,
                    AutomationId = "ProjectCover",
                    IsEnabled = !parent.IsReadonly
                };
                image.Clicked += async (_, _) => await PickAsync();
                panel.Content = image;
            }
            catch (Exception ex) { Logger.Log(ex, "Load project cover", this); }
        }

        async Task PickAsync()
        {
            cancel.IsVisible = parent.IsRemoteProject;
            try { await SelectCoverAsync(); }
            finally { cancel.IsVisible = false; }
        }
    }

    private async Task SelectCoverAsync()
    {
        try
        {
            var file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = Localized.DraftSettingPage_General_Cover_PickerTitle,
                FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                {
                    { DevicePlatform.WinUI, [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp"] },
                    { DevicePlatform.Android, ["image/*"] },
                    { DevicePlatform.iOS, ["public.image"] },
                    { DevicePlatform.MacCatalyst, ["public.image"] }
                })
            });
            if (file is null) return;
            if (parent.IsRemoteProject)
                await ApplyUploadedFileAsync(file, (id, ct) => parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new { }), id, ct));
            else
                await parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new { CoverFilePath = file.FullPath }));
            tabView.SelectedItem.Content = BuildGeneralTab();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Log(ex, "Select project cover", this);
            await parent.DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
    }

    public ScrollView BuildAdvancedTab()
    {
        if (IsStandaloneJsonMode)
        {
            return BuildStandaloneAdvancedTab();
        }

        PropertyPanelBuilder ppb = new();
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_Advanced_UserDefinedProperties, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Subtitle));
        foreach (var item in parent.ProjectInfo.UserDefinedProperties)
        {
            ppb.AddEntry($"CustomOption,{item.Key}", item.Key, item.Value, Localized.DraftSettingPage_Advanced_UserDefinedProperties_KeepBlankToRemove, null, default);
        }
        ppb.AddButton(Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add, async (s, e) =>
        {
            var key = await parent.DisplayPromptAsync(Localized._Info, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add_InputKey, Localized._Confirm, Localized._Cancel);
            if (string.IsNullOrWhiteSpace(key) || parent.ProjectInfo.UserDefinedProperties.ContainsKey(key)) return;
            await parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new
            { UserDefinedProperties = new Dictionary<string, string> { [key] = "" } }));
            tabView.SelectedItem.Content = BuildAdvancedTab();
        });
        ppb.AddButton("SaveCustomOption", Localized._Save);
        return ppb.ListenToChanges(OnPropertiesChanged).BuildWithScrollView(null);
    }

    private ScrollView BuildStandaloneAdvancedTab()
    {
        if (!TryLoadStandaloneProjectInfo(out var info, out var error))
        {
            var errorLayout = new VerticalStackLayout
            {
                Padding = new Thickness(10),
                Spacing = 10,
                Children =
                {
                    new Label
                    {
                        Text = error,
                        TextColor = Colors.IndianRed,
                        LineBreakMode = LineBreakMode.CharacterWrap
                    }
                }
            };
            return new ScrollView { Content = errorLayout };
        }

        var ppb = new PropertyPanelBuilder()
        .AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_General_TargetSize, Localized.DraftSettingPage_General_TargetSize_Description))
        .AddEntry("targetFrameRate", Localized.DraftSettingPage_General_TargetFramerate, info.TargetFrameRate.ToString(), "60", null, default)
        .AddPicker("relativeResolution", Localized.DraftSettingPage_General_RelativeResultion, resolutions, $"{info.RelativeWidth}x{info.RelativeHeight}", null)
        .AddSeparator();
        AddProjectMetadata(ppb, info);
        return ppb
        .AddSeparator()
        .AddText(new SingleLineLabel(SettingsManager.SettingLocalizedResources.Misc_DiagOptions, 25))
        .AddButton(Localized.DraftSettingPage_Advanced_ForceUpgrade, async (s, e) =>
        {
            if ((await (GetHostPage()?.DisplayPromptAsync(Localized._Warn, Localized.DraftSettingPage_Advanced_Warn, Localized._OK, Localized._Cancel) ?? Task.FromResult("")))?.Trim() == "yes")
            {
                info.LastOpenAPIBaseVersion = IPluginBase.CurrentPluginAPIVersion;
                info.LastOpenAppVersion = Assembly.GetExecutingAssembly()?.GetName()?.Version?.ToString() ?? "Unknown";
                info.LastOpenAppName = MauiProgram.AssemblyName;
                info.LastOpenAppIdentifier = MauiProgram.AppIdentifier;
                await MaintainAsync(ProjectMaintenanceOperation.UpdateVersionMetadata, JsonSerializer.Serialize(info, DraftPage.DraftJSONOption));
            }
        })
        .AddButton(Localized.DraftSettingPage_Advanced_ReloadHistory, async (s, e) =>
        {
            try
            {
                await MaintainAsync(ProjectMaintenanceOperation.RebuildHistory);
                tabView.SelectedItem.Content = BuildAdvancedTab();
                await ShowInfoAsync(Localized._Done);
            }
            catch (Exception ex)
            {
                Log(ex, "rebuild history map");
                await ShowInfoAsync($"Failed to rebuild SnapshotIDMapping: {ex.Message}");
            }
        })
        .AddSeparator()
        .AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_Advanced_UserDefinedProperties, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Subtitle))
        .Foreach(info.UserDefinedProperties, (p, item) => p.AddEntry($"CustomOption,{item.Key}", item.Key, item.Value, Localized.DraftSettingPage_Advanced_UserDefinedProperties_KeepBlankToRemove, null, default))
        .AddButton(Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add, async (s, e) =>
        {
            var key = await PromptAsync(Localized._Info, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add_InputKey, string.Empty);
            if (string.IsNullOrWhiteSpace(key)) return;

            if (!info.UserDefinedProperties.ContainsKey(key))
            {
                info.UserDefinedProperties[key] = string.Empty;
                await MaintainAsync(ProjectMaintenanceOperation.ApplySettings, JsonSerializer.Serialize(new { UserDefinedProperties = new Dictionary<string, string> { [key] = "" } }));
            }

            tabView.SelectedItem.Content = BuildAdvancedTab();
        })
        .AddButton("SaveCustomOption", Localized._Save)
        .AddSeparator()
        .AddText(new SingleLineLabel(SettingsManager.SettingLocalizedResources.Misc_Reset, 25, default))
        .AddButton(Localized.DraftSettingPage_Advanced_DiscardSystemOptions, async (s, e) =>
        {
            if ((await (GetHostPage()?.DisplayPromptAsync(Localized._Warn, Localized.DraftSettingPage_Advanced_Warn, Localized._OK, Localized._Cancel) ?? Task.FromResult("")))?.Trim() == "yes")
            {
                await MaintainAsync(ProjectMaintenanceOperation.ResetProperties);
                tabView.SelectedItem.Content = BuildAdvancedTab();
                await ShowInfoAsync(Localized._Done);
            }
        })
        .AddButton(Localized.DraftSettingPage_Advanced_DiscardSaveSlots, async (s, e) =>
        {
            if (await ConfirmAsync(Localized._Warn, Localized.DraftSettingPage_Tab_History_CleanupAll_Warn) && (await (GetHostPage()?.DisplayPromptAsync(Localized._Warn, Localized.DraftSettingPage_Advanced_Warn, Localized._OK, Localized._Cancel) ?? Task.FromResult("")))?.Trim() == "yes")
            {
                try
                {
                    await MaintainAsync(ProjectMaintenanceOperation.ClearHistory);
                    await ShowInfoAsync(Localized._Done);
                }
                catch (Exception ex) { await ShowInfoAsync(ex.Message); }
            }
        }, 
        (b) =>
        {
            b.BackgroundColor = Color.FromRgba("FF9999FF");
            b.TextColor = Colors.Black;
        })
        .ListenToChanges(OnStandaloneAdvancedPropertiesChanged)
        .BuildWithScrollView(null);


    }

    private static void AddProjectMetadata(PropertyPanelBuilder ppb, ProjectJSONStructure info)
    {
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_Advanced_ProjectInfo, Localized.DraftSettingPage_Advanced_ProjectInfo_Subtitle));
        AddReadOnlyMetadata(ppb, "ProjectInfo.Name", Localized.DraftSettingPage_Advanced_ProjectName, info.ProjectName);
        AddReadOnlyMetadata(ppb, "ProjectInfo.Id", Localized.DraftSettingPage_Advanced_ProjectId,
            info.ProjectUniqueId == Guid.Empty ? Localized.DraftSettingPage_Advanced_None : info.ProjectUniqueId.ToString("D"));
        AddReadOnlyMetadata(ppb, "ProjectInfo.OwnerUserID", Localized.DraftSettingPage_Advanced_ProjectInfo_OwnerUserID,
            info.Properties.TryGetValue("OwnerUserID", out var ownerUserId) && Guid.TryParse(ownerUserId, out var ownerGuid) ? ownerGuid.ToString("D") : Localized.DraftSettingPage_Advanced_None);
        AddReadOnlyMetadata(ppb, "ProjectInfo.DraftSettingPage_Advanced_ProjectInfo_Encrypted", Localized.DraftSettingPage_Advanced_ProjectInfo_Encrypted,
            info.Properties.TryGetValue("DraftSettingPage_Advanced_ProjectInfo_Encrypted", out var enc) && bool.TryParse(enc, out var isEncrypted) && isEncrypted ? Localized.DraftSettingPage_Advanced_Enabled : Localized.DraftSettingPage_Advanced_Disabled);
        AddReadOnlyMetadata(ppb, "ProjectInfo.LastChanged", Localized.DraftSettingPage_Advanced_LastChanged,
            info.LastChanged?.ToString("G") ?? Localized.DraftSettingPage_Advanced_None);
        AddReadOnlyMetadata(ppb, "ProjectInfo.LastClient", Localized.DraftSettingPage_Advanced_LastClient,
            $"{info.LastOpenAppName} {info.LastOpenAppVersion}{Environment.NewLine}{info.LastOpenAppIdentifier}{Environment.NewLine}API Base {info.LastOpenAPIBaseVersion}");

        AddReadOnlyMetadata(ppb, "ProjectInfo.PluginsUsed", Localized.DraftSettingPage_Advanced_PluginsUsed,
            JoinMetadata(info.PluginUsed?.Where(c => !string.IsNullOrWhiteSpace(c))));
        AddReadOnlyMetadata(ppb, "ProjectInfo.ProjectPlugins", Localized.DraftSettingPage_Advanced_ProjectPlugins,
            JoinMetadata(info.ProjectPlugins?.Where(c => !string.IsNullOrWhiteSpace(c.PluginId)).Select(c =>
                $"{c.PluginId} · {(c.Enabled ? Localized.DraftSettingPage_Advanced_Enabled : Localized.DraftSettingPage_Advanced_Disabled)} · {c.Capabilities}")));

        ppb.AddSeparator();

        foreach (var kv in info.Properties)
        {
            AddReadOnlyMetadata(ppb, $"DictProp_{kv.Key}", kv.Key, kv.Value);
        }

    }

    private static void AddReadOnlyMetadata(PropertyPanelBuilder ppb, string id, string title, string? value) =>
        ppb.AddText(new SingleLineLabel(title), new Label
        {
            Text = string.IsNullOrWhiteSpace(value) ? Localized.DraftSettingPage_Advanced_None : value,
            LineBreakMode = LineBreakMode.WordWrap,
            HorizontalOptions = LayoutOptions.Fill,
            StyleId = "SelectableLabel"
        }, id);

    private static string JoinMetadata(IEnumerable<string>? values)
    {
        var items = values?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        return items.Length == 0 ? Localized.DraftSettingPage_Advanced_None : string.Join(Environment.NewLine, items);
    }
    #endregion

    #region update



    static string[] resolutions = ["640x480", "1280x720", "1920x1080", "2560x1440", "3840x2160", Localized.DraftPage_PrevResultion_Custom];





    public async void OnPropertiesChanged(object? sender, PropertyPanelPropertyChangedEventArgs e)
    {
        try
        {
            if (await ReadProjectSettingsPatchAsync(sender, e) is not { } patch) return;
            await parent.ApplyProjectSettingsAsync(patch);
            if (e.Id == "SaveCustomOption") tabView.SelectedItem.Content = BuildAdvancedTab();
            parent.SetStateOK(Localized.DraftPage_ChangesApplied);
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Update project settings", this);
            await ShowInfoAsync(ex.Message);
        }
    }

    private async void OnStandaloneAdvancedPropertiesChanged(object? sender, PropertyPanelPropertyChangedEventArgs e)
    {
        try
        {
            if (await ReadProjectSettingsPatchAsync(sender, e) is not { } patch) return;
            await MaintainAsync(ProjectMaintenanceOperation.ApplySettings, patch.GetRawText());
            if (e.Id == "SaveCustomOption") tabView.SelectedItem.Content = BuildAdvancedTab();
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Update standalone project settings", this);
            await ShowInfoAsync(ex.Message);
        }
    }

    private async Task<JsonElement?> ReadProjectSettingsPatchAsync(object? sender, PropertyPanelPropertyChangedEventArgs e)
    {
        switch (e.Id)
        {
            case "targetFrameRate" when e.Value is string text && uint.TryParse(text, out uint fps):
                return JsonSerializer.SerializeToElement(new { FrameRate = fps });
            case "enableHDR" when e.Value is bool enable:
                return JsonSerializer.SerializeToElement(new { EnableHDR = enable });
            case "writeCoverAsFirstFrame" when e.Value is bool first:
                return JsonSerializer.SerializeToElement(new { WriteCoverAsFirstFrame = first });
            case "sdrClipBrightness":
            case "HdrMaximumBrightness":
                if (!uint.TryParse(e.Value?.ToString(), out uint brightness)) return null;
                return JsonSerializer.SerializeToElement(new Dictionary<string, uint>
                {
                    [e.Id == "sdrClipBrightness" ? "SdrClipBrightness" : e.Id] = brightness
                });
            case "relativeResolution" when e.Value is string resolution:
                {
                    string?[] parts;
                    if (resolution == Localized.DraftPage_PrevResultion_Custom)
                    {
                        var page = GetHostPage();
                        var width = await page.DisplayPromptAsync(Localized._Info, Localized.DraftPage_PrevResultion_Custom_InputWidth, initialValue: "1920");
                        var height = await page.DisplayPromptAsync(Localized._Info, Localized.DraftPage_PrevResultion_Custom_InputHeight, initialValue: "1080");
                        parts = [width, height];
                    }
                    else parts = resolution.Split('x');
                    if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return null;
                    return JsonSerializer.SerializeToElement(new { WidthPixels = w, HeightPixels = h });
                }
            case "SaveCustomOption" when sender is PropertyPanelBuilder panel:
                return JsonSerializer.SerializeToElement(new
                {
                    UserDefinedProperties = panel.Properties.Where(p => p.Key.StartsWith("CustomOption,", StringComparison.Ordinal) && p.Value is string)
                        .ToDictionary(p => p.Key["CustomOption,".Length..], p => string.IsNullOrWhiteSpace((string)p.Value) ? null : (string)p.Value)
                });
            default: return null;
        }
    }



    #endregion
}
