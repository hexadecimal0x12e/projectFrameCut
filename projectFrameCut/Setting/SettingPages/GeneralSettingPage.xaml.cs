using Microsoft.Maui.Storage;


using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Services;
using projectFrameCut.Asset;
using projectFrameCut.Shared;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace projectFrameCut.Setting.SettingPages;

using static SettingManager.SettingsManager;

public partial class GeneralSettingPage : ContentPage
{
    public ControllablePropertyPanelBuilder rootPPB;
    private readonly Dictionary<string, string> FFmpegProviderDisplayNameMapping;
    private Dictionary<string, string> themeOpts, orderOptionStringMapping, assetImportModeOpts;

    public GeneralSettingPage()
    {
        Title = Localized.MainSettingsPage_Tab_General;
        FFmpegProviderDisplayNameMapping =
            new Dictionary<string, string>
            {
                { SettingLocalizedResources.GeneralCodec_SelectProvider_Internal, "disable" },
                { SettingLocalizedResources.GeneralCodec_SelectProvider_ExternalManual, "external" }
            }
            .Concat(
                PluginManager.LoadedPlugins
                .Where(c => c.Value.Properties.TryGetValue("IsFFmpegLibraryProvider", out var value) && bool.TryParse(value, out var result) && result)
                .Select(p => new KeyValuePair<string, string>($"{Localized.DraftPage_MenuBar_Extensions}: {p.Value.Name}", p.Key))
            )
            .ToDictionary(c => c.Key, c => c.Value);
        BuildPPB();
    }

    public void BuildPPB()
    {
        Content = new VerticalStackLayout();
        Title = Localized.MainSettingsPage_Tab_General;
        var locates = new List<string>([$"{Localized._Default} / Default", "English (US)"]).Concat(ISimpleLocalizerBase.GetMapping().Where(c => c.Key != "en-US").Select(l => l.Value._LocateDisplayName).OrderDescending()).ToArray();

        themeOpts = new Dictionary<string, string>
        {
            { "default", SettingLocalizedResources.GeneralUI_DefaultTheme_OSDefault },
            { "dark", SettingLocalizedResources.GeneralUI_DefaultTheme_Dark },
            { "light",SettingLocalizedResources.GeneralUI_DefaultTheme_Bright }
        };

        orderOptionStringMapping = new Dictionary<string, string>
        {
            { Localized.AssetPage_OrderBy_AddDate, "date" },
            { Localized.AssetPage_OrderBy_Name, "name" },

        };
        assetImportModeOpts = new Dictionary<string, string>
        {
            { "ask", SettingLocalizedResources.General_AssetImportMode_Ask },
            { "copy", Localized.DraftPage_AssetPanel_ImportCopy },
            { "reference", Localized.DraftPage_AssetPanel_ImportReference }
        };
        if (!SettingsManager.IsSettingExists("render_EnableScreenSaver"))
        {
#if ANDROID || IOS //oled screen, avoid burn-in
            WriteSetting("render_EnableScreenSaver", "true");
#else
            WriteSetting("render_EnableScreenSaver", "false");
#endif
        }
        var currentLocate = GetSetting("locate", "default");
        var ppb = rootPPB = new();
        ppb
            .AddPicker(out var locateToken, SettingLocalizedResources.General_Language, locates, currentLocate != "default" ? Localized._LocateDisplayName : $"{Localized._Default} / Default")
            .AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.GeneralUI_Title, SettingLocalizedResources.GeneralUI_Subtitle))
            .AddPicker(out var themeToken, SettingLocalizedResources.GeneralUI_DefaultTheme, themeOpts.Values.ToArray(), themeOpts[GetSetting("ui_defaultTheme", "default")])
            .AddSlider(out var widthToken, SettingLocalizedResources.GeneralUI_DefaultWidthOfContent, -10, 10, PropertyPanelBuilder.DefaultWidthOfContent)
            .AddPicker(out var orderToken, SettingLocalizedResources.Edit_AddView_DefaultOrderOption, orderOptionStringMapping.Keys.ToArray(), orderOptionStringMapping.FirstOrDefault(k => k.Value == GetSetting("Edit_AddView_DefaultOrderOption", "date"), new KeyValuePair<string, string>(Localized.AssetPage_OrderBy_AddDate, "date")).Key)
            .AddPicker(out var assetImportModeToken, SettingLocalizedResources.General_AssetImportMode, assetImportModeOpts.Values.ToArray(), assetImportModeOpts.GetValueOrDefault(GetSetting(AssetImportUi.ImportModeSetting, "ask"), assetImportModeOpts["ask"]))
            .AddCheckbox(out var screenSaverToken, SettingLocalizedResources.Render_EnableScreenSaver, IsBoolSettingTrue("render_EnableScreenSaver"))
#if WINDOWS
            .AddCheckbox(out var noRebootToken, SettingLocalizedResources.General_NoRebootAfterCrash(), IsBoolSettingTrue("General_NoRebootAfterCrash"))
            .AddCheckbox(out var singleInstanceToken, SettingLocalizedResources.General_AllowOnlyOneInstance, IsBoolSettingTrueOrDefault("General_AllowOnlyOneInstance", true))
#endif
            .AddCheckbox(out var accessibilityToken, SettingLocalizedResources.Edit_BetterAccessibility, IsBoolSettingTrue("Edit_BetterAccessibility"))
            .AddButton(SettingLocalizedResources.GeneralUI_SetupSafeZone, (_, _) => SettingInvoker(OnSetupSafeZoneAsync))
            .AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.GeneralCodec_Title, SettingLocalizedResources.GeneralCodec_SubTitle, 20, 12))
            .AddPicker(out var ffmpegProviderToken, SettingLocalizedResources.GeneralCodec_SelectProvider, FFmpegProviderDisplayNameMapping.Keys.ToArray(), FFmpegProviderDisplayNameMapping.FirstOrDefault(c => c.Value == GetSetting("PluginProvidedFFmpeg_PluginID", "disable"), new(SettingLocalizedResources.GeneralCodec_SelectProvider_Internal, "disable")).Key)
            .AddCheckbox(out var hwDecodeToken, SettingLocalizedResources.GeneralCodec_PreferredHWAccelDecoding, IsBoolSettingTrue("codec_PreferredHWAccelDecoding"))
            .AddCheckbox(out var hwEncodeToken, SettingLocalizedResources.GeneralCodec_PreferredHWAccelEncoding, IsBoolSettingTrue("codec_PreferredHWAccelEncoding"))
            .AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.General_UserData, SettingLocalizedResources.General_UserData_Subtitle, 20, 12))
#if WINDOWS || LINUX || MACOS
            .AddButton(SettingLocalizedResources.General_UserData_SelectPath, (_, _) => SettingInvoker(OnSelectUserDataPathAsync))
#endif
            .AddButton(SettingLocalizedResources.General_UserData_Open(MauiProgram.DataPath), (_, _) => SettingInvoker(OnOpenUserDataAsync))
            .AddButton(SettingLocalizedResources.General_UserData_ManagePageOpen, (_, _) => SettingInvoker(OnOpenUserDataManagePageAsync))
            .AddSeparator()
            .AddText(new SingleLineLabel(SettingLocalizedResources.General_ProjectCache_Title, 20))
            .AddText(new Label { Text = $"{SettingLocalizedResources.General_ProjectCache_Path}: {(GetSetting(ProjectCachePaths.SettingKey, string.Empty) is { Length: > 0 } cacheRoot ? cacheRoot : SettingLocalizedResources.General_ProjectCache_Default)}", FontSize = 12 })
            .AddButton(SettingLocalizedResources.General_ProjectCache_Select, (_, _) => SettingInvoker(OnSelectProjectCacheAsync))
            .AddButton(SettingLocalizedResources.General_ProjectCache_Reset, (_, _) => SettingInvoker(OnResetProjectCacheAsync));

        locateToken.SetId("locate").ListenToChanges(e => SettingInvoker(() => OnLocateChangedAsync(e.NewValue)));
        themeToken.SetId("ui_defaultTheme").ListenToChanges(e => SettingInvoker(() => OnThemeChangedAsync(e.NewValue)));
        widthToken.SetId("ui_defaultWidthOfContent").ListenToChanges(e => SettingInvoker(() => OnDefaultWidthChangedAsync(e.NewValue)));
        orderToken.SetId("Edit_AddView_DefaultOrderOption").ListenToChanges(e => SettingInvoker(() => OnDefaultOrderChangedAsync(e.NewValue)));
        assetImportModeToken.SetId(AssetImportUi.ImportModeSetting).ListenToChanges(e => SettingInvoker(() => OnAssetImportModeChangedAsync(e.NewValue)));
        BindSettingWrite(screenSaverToken.SetId("render_EnableScreenSaver"));
#if WINDOWS
        BindSettingWrite(noRebootToken.SetId("General_NoRebootAfterCrash"));
        BindSettingWrite(singleInstanceToken.SetId("General_AllowOnlyOneInstance"));
#endif
        accessibilityToken.SetId("Edit_BetterAccessibility").ListenToChanges(e => SettingInvoker(() => OnAccessibilityChangedAsync(e.NewValue)));
        ffmpegProviderToken.SetId("codec_FFmpegProvider").ListenToChanges(e => SettingInvoker(() => OnFFmpegProviderChangedAsync(e.NewValue)));
        BindSettingWrite(hwDecodeToken.SetId("codec_PreferredHWAccelDecoding"), needReboot: true);
        BindSettingWrite(hwEncodeToken.SetId("codec_PreferredHWAccelEncoding"), needReboot: true);
        Content = ppb.BuildWithScrollView();
    }

    /// <summary>
    /// Runs a setting change handler on the UI thread and reports any exception to the user.
    /// </summary>
    private async void SettingInvoker(Func<Task> handler)
    {
        try
        {
            await handler();
        }
        catch (Exception ex)
        {
            Log(ex, "Update general settings", this);
            await DisplayAlertAsync(Localized._Warn, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

    /// <summary>
    /// Applies a boolean setting change and rebuilds the panel.
    /// </summary>
    private void BindSettingWrite(ControllablePropertyPanelBuilderControlToken<bool> token, bool needReboot = false)
    {
        token.ListenToChanges(e => SettingInvoker(async () =>
        {
            WriteSetting(token.Id!, e.NewValue.ToString());
            await FinishAsync(needReboot);
        }));
    }

    private async Task FinishAsync(bool needReboot = false)
    {
        if (needReboot)
            await MainSettingsPage.RebootApp(this);

        BuildPPB();
    }

    private async Task OnLocateChangedAsync(string? displayName)
    {
        var mapping = ISimpleLocalizerBase.GetMapping();
        var locate = mapping.FirstOrDefault(l => l.Value._LocateDisplayName == (displayName ?? "default")).Key;
        if (string.IsNullOrEmpty(locate)) locate = "default";
        WriteSetting("locate", locate);
        Localized = SimpleLocalizer.Init(locate);
        SettingLocalizedResources = ISimpleLocalizerBase_Settings.GetMapping().TryGetValue(Localized._LocaleId_, out var loc) ? loc : ISimpleLocalizerBase_Settings.GetMapping().First().Value;
        App.Current?.Windows?.First()?.Title = Localized.AppBrand;
        Log($"Localization is set to {Localized._LocaleId_}, {Localized.WelcomeMessage}");
        await Task.Delay(150);
        await FinishAsync(needReboot: true);
    }

    private async Task OnThemeChangedAsync(string? displayName)
    {
        var key = themeOpts.FirstOrDefault(c => c.Value == displayName, new KeyValuePair<string, string>("default", "default")).Key;
        WriteSetting("ui_defaultTheme", key);
        Application.Current?.UserAppTheme = key switch
        {
            "dark" => AppTheme.Dark,
            "light" => AppTheme.Light,
            _ => AppTheme.Unspecified
        };
        await FinishAsync();
    }

    private async Task OnDefaultWidthChangedAsync(double width)
    {
        PropertyPanelBuilder.DefaultWidthOfContent = width;
        WriteSetting("ui_defaultWidthOfContent", width.ToString());
        await FinishAsync();
    }

    private Task OnDefaultOrderChangedAsync(string? displayName)
    {
        var mode = orderOptionStringMapping.FirstOrDefault(k => k.Key == displayName,
                                             new KeyValuePair<string, string>(Localized.AssetPage_OrderBy_AddDate, "date")).Value;
        WriteSetting("Edit_AddView_DefaultOrderOption", mode);
        return Task.CompletedTask;
    }

    private Task OnAssetImportModeChangedAsync(string? displayName)
    {
        WriteSetting(AssetImportUi.ImportModeSetting, assetImportModeOpts.FirstOrDefault(x => x.Value == displayName).Key ?? "ask");
        return Task.CompletedTask;
    }

    private async Task OnAccessibilityChangedAsync(bool value)
    {
        if (value && !await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.Edit_BetterAccessibility_Warn, Localized._OK, Localized._Cancel))
        {
            await FinishAsync();
            return;
        }

        WriteSetting("Edit_BetterAccessibility", value.ToString());
        await FinishAsync();
    }

    private async Task OnSetupSafeZoneAsync()
    {
        var page = new SafeZoneSettingPage();
        await Dispatcher.DispatchAsync(async () =>
        {
            Shell.SetTabBarIsVisible(page, false); //ensure tab bar is hidden
            Shell.SetNavBarIsVisible(page, false);
            await Navigation.PushAsync(page);
        });
        await FinishAsync();
    }

    private async Task OnOpenUserDataManagePageAsync()
    {
        await Navigation.PushAsync(new UserDataManagePage());
    }

    private async Task OnSelectUserDataPathAsync()
    {
#if WINDOWS
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");

        var mauiWin = Application.Current?.Windows?.FirstOrDefault();
        if (mauiWin?.Handler?.PlatformView is Microsoft.UI.Xaml.Window window)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }
        picker.CommitButtonText = SettingLocalizedResources.General_UserData_SelectFolder_ConfirmButton;
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null)
        {
            var conf = await DisplayAlertAsync(Localized._Warn,
                SettingLocalizedResources.General_UserData_SelectFolder_ConfirmReset,
                Localized._Confirm,
                Localized._Cancel);
            if (conf)
            {
                var overridePath = Path.Combine(MauiProgram.BasicDataPath, "OverrideUserDataPath.txt");
                if (File.Exists(overridePath))
                {
                    File.Delete(overridePath);
                }
                await FinishAsync(needReboot: true);
            }
            else
            {
                await FinishAsync();
            }
            return;
        }
        var fullPath = folder.Path;
        if (fullPath == null)
        {
            await FinishAsync();
            return;
        }

        var conf1 = await DisplayAlertAsync(Localized._Info,
            SettingLocalizedResources.General_UserData_SelectFolder_Confirm(fullPath),
            Localized._Confirm,
             Localized._Cancel);
        if (!conf1) return;

        var conf2 = await DisplayAlertAsync(Localized._Info,
            SettingLocalizedResources.General_UserData_SelectFolder_ConfirmMigrateData,
            Localized._Confirm,
            Localized._Cancel);
        if (conf2)
        {
            var cont = Content;
            var files = Directory.GetFiles(MauiProgram.DataPath, "*", SearchOption.AllDirectories);
            uint finished = 0;
            int duplicated = 0;
            Stopwatch cd = Stopwatch.StartNew();
            var procLabel = new Label
            {
                Text = Localized._Processing,
                FontSize = 20,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
            };
            var mover = Task.Run(async () =>
            {
                try
                {
                    foreach (var f in files)
                    {
                        var destFile = Path.Combine(fullPath, Path.GetRelativePath(MauiProgram.DataPath, f));
                        LogDiagnostic($"Clone {f} to {destFile}...");
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destFile));
                            if (!File.Exists(destFile))
                            {
                                File.Copy(f, destFile);
                                await Task.Delay(1);
                                File.Delete(f);
                            }
                            else duplicated++;
                            finished++;
                            if (cd.Elapsed.Seconds > 2)
                            {
                                await Dispatcher.DispatchAsync(() =>
                                {
                                    procLabel.Text = Localized._ProcessingWithProg(finished / files.Length);
                                });
                                cd.Restart();
                            }
                        }
                        catch (Exception ex)
                        {
                            var skip = await Dispatcher.DispatchAsync(async () =>
                            {
                                var cont = await DisplayAlertAsync(Localized._Warn,
                                    SettingLocalizedResources.General_UserData_SelectFolder_MigrateError(Path.GetFileName(f), ex),
                                    SettingLocalizedResources.General_UserData_SelectFolder_MigrateError_Skip,
                                    Localized._Cancel);
                                return cont;
                            });
                            if (!skip)
                            {
                                await Dispatcher.DispatchAsync(async () =>
                                {
                                    Content = cont;
                                });
                                return;
                            }
                        }
                    }
                }
                catch { }
            });
            await Dispatcher.DispatchAsync(async () =>
            {

                Content = new VerticalStackLayout
                {
                    Children =
                    {
                        new ActivityIndicator
                        {
                            IsRunning = true,
                            VerticalOptions = LayoutOptions.Center,
                            HorizontalOptions = LayoutOptions.Center
                        },
                        procLabel,
                        new Label
                        {
                            Text = SettingLocalizedResources.Diag_MakingReport_Sub,
                            FontSize = 28,
                            TextColor = Colors.OrangeRed,
                            HorizontalOptions = LayoutOptions.Center,
                            VerticalOptions = LayoutOptions.Center
                        }

                    },
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center
                };

            });
            await mover;

            Dispatcher.Dispatch(() => Content = cont);
            if (duplicated > 0)
            {
                await DisplayAlertAsync(Localized._Info,
                    SettingLocalizedResources.General_UserData_SelectFolder_FinishedWithConflict(duplicated),
                    Localized._OK);
            }
            else
            {
                var del = await DisplayAlertAsync(Localized._Info,
                    SettingLocalizedResources.General_UserData_SelectFolder_FinishedNoConflict(),
                    Localized._OK,
                    Localized._Cancel);
                if (del)
                {
                    await Task.Run(() =>
                    {
                        try
                        {
                            Directory.Delete(MauiProgram.DataPath, true);
                        }
                        catch { }
                    });
                }
            }
        }
        File.WriteAllText(Path.Combine(MauiProgram.BasicDataPath, "OverrideUserDataPath.txt"), fullPath);
        await FinishAsync(needReboot: true);
#else
        await Task.CompletedTask;
#endif
    }

    private async Task OnOpenUserDataAsync()
    {
        await FileSystemService.OpenFolderAsync(MauiProgram.DataPath);
#if ANDROID
        await DisplayAlertAsync(Localized._Info, SettingLocalizedResources.General_UserData_Open_Android(projectFrameCut.Platforms.Android.MainApplication.MainContext?.PackageName ?? "com.hexadecimal0x12e.projectframecut"), Localized._OK);
#elif iDevices
        await DisplayAlertAsync(Localized._Info, SettingLocalizedResources.General_UserData_Open_iDevices(DeviceInfo.Idiom switch { var t when t == DeviceIdiom.Phone => "iPhone", var t when t == DeviceIdiom.Tablet => "iPad", _ => "Devices" }), Localized._OK);
#endif
        await FinishAsync();
    }

    private async Task OnFFmpegProviderChangedAsync(string? providerName)
    {
        var id = FFmpegProviderDisplayNameMapping.TryGetValue(providerName ?? "", out var pvdid) ? pvdid : "disable";
        if (id == "disable")
        {
            WriteSetting("PluginProvidedFFmpeg_Enable", false.ToString());
#if ANDROID
            try
            {
                var internalLibPath = Path.Combine(FileSystem.AppDataDirectory, "ffmpeg_plugin_libs");
                Directory.Delete(internalLibPath, true);
            }
            catch { }
#endif
            WriteSetting("PluginProvidedFFmpeg_PluginID", "disable");

        }
        else if (id == "external")
        {
            await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.Plugin_LoadWarn, Localized._OK);
#if WINDOWS
            var libsDir = await FileSystemService.PickFolderAsync();
            if (!string.IsNullOrWhiteSpace(libsDir))
            {
                WriteSetting("PluginProvidedFFmpeg_Enable", true.ToString());
                WriteSetting("PluginProvidedFFmpeg_PluginID", "external");
                WriteSetting("PluginProvidedFFmpeg_LibPath", libsDir);
            }
            else
            {
                WriteSetting("PluginProvidedFFmpeg_PluginID", "disable");
                WriteSetting("PluginProvidedFFmpeg_Enable", false.ToString());
            }
#else
            var internalLibPath = Path.Combine(FileSystem.AppDataDirectory, "ffmpeg_plugin_libs");
            Log($"Copying plugin FFmpeg libs to internal storage: {internalLibPath}");
            if (Directory.Exists(internalLibPath)) Directory.Delete(internalLibPath, true);
            Directory.CreateDirectory(internalLibPath);
            var ffmpegPath = Path.Combine(MauiProgram.DataPath, "FFmpeg");
            foreach (var file in Directory.GetFiles(ffmpegPath, "*.so*"))
            {
                File.Copy(file, Path.Combine(internalLibPath, Path.GetFileName(file)), true);
            }
#endif
        }
        else
        {
            WriteSetting("PluginProvidedFFmpeg_Enable", true.ToString());
#if ANDROID
            try
            {
                var internalLibPath = Path.Combine(FileSystem.AppDataDirectory, "ffmpeg_plugin_libs");
                Log($"Copying plugin FFmpeg libs to internal storage: {internalLibPath}");
                if (Directory.Exists(internalLibPath)) Directory.Delete(internalLibPath, true);
                Directory.CreateDirectory(internalLibPath);
                var ffmpegPath = Path.Combine(MauiProgram.BasicDataPath, "Plugins", id, "FFmpeg", "android");
                foreach (var file in Directory.GetFiles(ffmpegPath, "*.so*"))
                {
                    File.Copy(file, Path.Combine(internalLibPath, Path.GetFileName(file)), true);
                }
            }
            catch (Exception ex)
            {
                Log(ex, "copy ffmpeg libs to internal", this);
            }
#endif
            WriteSetting("PluginProvidedFFmpeg_PluginID", id);

        }
        await FinishAsync(needReboot: true);
    }

    private async Task OnSelectProjectCacheAsync()
    {
        var cachePath = await FileSystemService.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(cachePath)) return;
        cachePath = Path.GetFullPath(cachePath);
        await Task.Run(() => ProjectCachePaths.VerifyWritable(cachePath));
        WriteSetting(ProjectCachePaths.SettingKey, cachePath);
        await FinishAsync(needReboot: true);
    }

    private async Task OnResetProjectCacheAsync()
    {
        WriteSetting(ProjectCachePaths.SettingKey, string.Empty);
        await FinishAsync(needReboot: true);
    }
}
