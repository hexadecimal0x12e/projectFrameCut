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
        Content = ppb.Controls
            .AddPicker(SettingLocalizedResources.General_Language, locates, currentLocate != "default" ? Localized._LocateDisplayName : $"{Localized._Default} / Default")
                .SetId("locate")
                .ListenToChanges(e => SettingInvoker(() => OnLocateChangedAsync(e.NewValue)))
            .Controls.AddSeparator()
            .Controls.AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.GeneralUI_Title, SettingLocalizedResources.GeneralUI_Subtitle))
            .Controls.AddPicker(SettingLocalizedResources.GeneralUI_DefaultTheme, themeOpts.Values.ToArray(), themeOpts[GetSetting("ui_defaultTheme", "default")])
                .SetId("ui_defaultTheme")
                .ListenToChanges(e => SettingInvoker(() => OnThemeChangedAsync(e.NewValue)))
            .Controls.AddSlider(SettingLocalizedResources.GeneralUI_DefaultWidthOfContent, -10, 10, PropertyPanelBuilder.DefaultWidthOfContent)
                .SetId("ui_defaultWidthOfContent")
                .ListenToChanges(e => SettingInvoker(() => OnDefaultWidthChangedAsync(e.NewValue)))
            .Controls.AddPicker(SettingLocalizedResources.Edit_AddView_DefaultOrderOption, orderOptionStringMapping.Keys.ToArray(), orderOptionStringMapping.FirstOrDefault(k => k.Value == GetSetting("Edit_AddView_DefaultOrderOption", "date"), new KeyValuePair<string, string>(Localized.AssetPage_OrderBy_AddDate, "date")).Key)
                .SetId("Edit_AddView_DefaultOrderOption")
                .ListenToChanges(e => SettingInvoker(() => OnDefaultOrderChangedAsync(e.NewValue)))
            .Controls.AddPicker(SettingLocalizedResources.General_AssetImportMode, assetImportModeOpts.Values.ToArray(), assetImportModeOpts.GetValueOrDefault(GetSetting(AssetImportUi.ImportModeSetting, "ask"), assetImportModeOpts["ask"]))
                .SetId(AssetImportUi.ImportModeSetting)
                .ListenToChanges(e => SettingInvoker(() => OnAssetImportModeChangedAsync(e.NewValue)))
            .Controls.AddCheckbox(SettingLocalizedResources.Render_EnableScreenSaver, IsBoolSettingTrue("render_EnableScreenSaver"))
                .SetId("render_EnableScreenSaver")
                .ListenToChanges(e => SettingInvoker(() => OnBoolSettingChangedAsync(e.Token.Id!, e.NewValue)))
#if WINDOWS
            .Controls.AddCheckbox(SettingLocalizedResources.General_NoRebootAfterCrash(), IsBoolSettingTrue("General_NoRebootAfterCrash"))
                .SetId("General_NoRebootAfterCrash")
                .ListenToChanges(e => SettingInvoker(() => OnBoolSettingChangedAsync(e.Token.Id!, e.NewValue)))
            .Controls.AddCheckbox(SettingLocalizedResources.General_AllowOnlyOneInstance, IsBoolSettingTrueOrDefault("General_AllowOnlyOneInstance", true))
                .SetId("General_AllowOnlyOneInstance")
                .ListenToChanges(e => SettingInvoker(() => OnBoolSettingChangedAsync(e.Token.Id!, e.NewValue)))
#endif
            .Controls.AddCheckbox(SettingLocalizedResources.Edit_BetterAccessibility, IsBoolSettingTrue("Edit_BetterAccessibility"))
                .SetId("Edit_BetterAccessibility")
                .ListenToChanges(e => SettingInvoker(() => OnAccessibilityChangedAsync(e.NewValue)))
            .Controls.AddButton(SettingLocalizedResources.GeneralUI_SetupSafeZone)
                .ListenToChanges(() => SettingInvoker(OnSetupSafeZoneAsync))
            .Controls.AddSeparator()
            .Controls.AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.GeneralCodec_Title, SettingLocalizedResources.GeneralCodec_SubTitle, 20, 12))
            .Controls.AddPicker(SettingLocalizedResources.GeneralCodec_SelectProvider, FFmpegProviderDisplayNameMapping.Keys.ToArray(), FFmpegProviderDisplayNameMapping.FirstOrDefault(c => c.Value == GetSetting("PluginProvidedFFmpeg_PluginID", "disable"), new(SettingLocalizedResources.GeneralCodec_SelectProvider_Internal, "disable")).Key)
                .SetId("codec_FFmpegProvider")
                .ListenToChanges(e => SettingInvoker(() => OnFFmpegProviderChangedAsync(e.NewValue)))
            .Controls.AddCheckbox(SettingLocalizedResources.GeneralCodec_PreferredHWAccelDecoding, IsBoolSettingTrue("codec_PreferredHWAccelDecoding"))
                .SetId("codec_PreferredHWAccelDecoding")
                .ListenToChanges(e => SettingInvoker(() => OnBoolSettingChangedAsync(e.Token.Id!, e.NewValue, needReboot: true)))
            .Controls.AddCheckbox(SettingLocalizedResources.GeneralCodec_PreferredHWAccelEncoding, IsBoolSettingTrue("codec_PreferredHWAccelEncoding"))
                .SetId("codec_PreferredHWAccelEncoding")
                .ListenToChanges(e => SettingInvoker(() => OnBoolSettingChangedAsync(e.Token.Id!, e.NewValue, needReboot: true)))
            .Controls.BuildWithScrollView();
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
    private async Task OnBoolSettingChangedAsync(string settingKey, bool value, bool needReboot = false)
    {
        WriteSetting(settingKey, value.ToString());
        await FinishAsync(needReboot);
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

}
