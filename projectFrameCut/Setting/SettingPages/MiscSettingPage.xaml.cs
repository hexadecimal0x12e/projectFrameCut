
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Diagnostics;

namespace projectFrameCut.Setting.SettingPages;

using static SettingManager.SettingsManager;
using IPicture = Drawing.Base.IPicture;

public partial class MiscSettingPage : ContentPage
{
    public MiscSettingPage()
    {
        Title = Localized.MainSettingsPage_Tab_Misc;
        BuildPPB();

    }
    public PropertyPanelBuilder rootPPB;

    public void BuildPPB()
    {
        Content = new VerticalStackLayout();
        rootPPB = new();
        rootPPB
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Misc_UserInfo, SettingLocalizedResources.Misc_UserInfo_Subtitle))
            .AddEntry("UserName", SettingLocalizedResources.Misc_UserDisplayName, GetSetting("UserName", Environment.UserName), Environment.UserName)
            .AddCustomChild(SettingLocalizedResources.Misc_UserID, new Label { Text = GetSetting("UserID") })
            .AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Misc_Remote, SettingLocalizedResources.Misc_Remote_Subtitle))
            .AddCheckbox(nameof(MauiProgram.ShowRemoteSources), SettingLocalizedResources.Misc_Remote_ShowRemoteSources, IsBoolSettingTrue(nameof(MauiProgram.ShowRemoteSources)))
            .AppendWhen(DeviceInfo.Idiom == DeviceIdiom.Desktop, 
            p => p.AddCheckbox("daemon_UseLocalDaemon", SettingLocalizedResources.Misc_Remote_UseLocalDaemon, IsBoolSettingTrueOrDefault("daemon_UseLocalDaemon", true))
                  .AddCustomChild(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Misc_Remote_UseLocalDaemon_AutoStart, SettingLocalizedResources.Misc_Remote_UseLocalDaemon_AutoStart_Desc, 14, 12), new Button { Text = SettingLocalizedResources.Misc_Remote_UseLocalDaemon_AutoStart_OpenSetting, VerticalOptions = LayoutOptions.End, Command = new Command(LaunchAutoBootOptions) }
            )
            .AddCheckbox("remote_EnableRemoteRPC", SettingLocalizedResources.Misc_Remote_EnableRemoteRPC, IsBoolSettingTrue("remote_EnableRemoteRPC")))
            .AddCheckbox("remote_EnableAssetDropServices", SettingLocalizedResources.Misc_Remote_EnableAssetDropServices, IsBoolSettingTrue("remote_EnableAssetDropServices"))
            .AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Misc_DiagOptions, SettingLocalizedResources.Misc_DiagOptions_Desc()))
            .AddCheckbox("LogDiagnostics", SettingLocalizedResources.Misc_LogDiagnostics, SettingsManager.IsBoolSettingTrue("LogDiagnostics"), null)
            .AddButton(Localized.BenchmarkPage_Title, async (s, e) => await Navigation.PushAsync(new BenchmarkPage()))
            .AddButton("makeDiagReport", SettingLocalizedResources.Misc_MakeDiagReport, null)
            .AddButton(Localized.MainSettingsPage_Tab_Advanced, async (s, e) => await Navigation.PushAsync(new SettingPages.AdvancedSettingPage()))
            .AddSeparator()
            .AddText(new SingleLineLabel(SettingLocalizedResources.Misc_Reset, 25, default))
            .AddButton("reset_ClearPluginSign", SettingLocalizedResources.Misc_ForgetPluginSign,
            (b) =>
            {
                b.BackgroundColor = Color.FromRgba("FF9999FF");
                b.TextColor = Colors.Black;
            })
            .AddButton("reset_SaveStors", SettingLocalizedResources.Misc_ClearSafeStor,
            (b) =>
            {
                b.BackgroundColor = Color.FromRgba("FF9999FF");
                b.TextColor = Colors.Black;
            })
            .AddButton("reset_Settings", SettingLocalizedResources.Misc_ResetSettings,
            (b) =>
            {
                b.BackgroundColor = Color.FromRgba("FF9999FF");
                b.TextColor = Colors.Black;
            })
            .ListenToChanges(SettingInvoker);
        Content = rootPPB.BuildWithScrollView();
    }

    private async void LaunchAutoBootOptions(object _)
    {
        if (OperatingSystem.IsWindows())
        {
            AppInfo.Current.ShowSettingsUI();
        }
        else if (OperatingSystem.IsLinux())
        {
            var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "";
            if (desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start("gnome-session-properties");
            }
            else if (desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase) || desktop.Contains("Plasma", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start("systemsettings");
            }
            else if (desktop.Contains("XFCE", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start("xfce4-session-settings");
            }
            else
            {
                var autostartDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "autostart");
                Directory.CreateDirectory(autostartDir);
                Process.Start("xdg-open", autostartDir);
            }
        }
    }

    private async void SettingInvoker(PropertyPanelPropertyChangedEventArgs args)
    {
        bool needReboot = false;
        try
        {
            switch (args.Id)
            {
                case "reset_ClearPluginSign":
                    {
                        await DisplayPromptAsync(Localized._Info,
                            SettingLocalizedResources.Misc_ForgetPluginSign_Hint,
                            Localized._Confirm,
                            Localized._Cancel,
                            "nobody.ExamplePlugin",
                            -1,
                            Keyboard.Default,
                            "").ContinueWith(async (t) =>
                            {
                                if (string.IsNullOrWhiteSpace(t.Result))
                                    return;
                                try
                                {
                                    SecureStorage.Remove($"plugin_pem_{t.Result}");
                                    await MainSettingsPage.instance.DisplayAlertAsync(Localized._Info,
                                        SettingLocalizedResources.Misc_ForgetPluginSign_Success(t.Result),
                                        Localized._OK);
                                    needReboot = true;
                                }
                                catch (Exception ex)
                                {
                                    await MainSettingsPage.instance.DisplayAlertAsync(Localized._Error,
                                        Localized._ExceptionTemplate(ex),
                                        Localized._OK);
                                }
                            });
                        break;
                    }

                case "reset_SaveStors":
                    {
                        await DisplayPromptAsync(Localized._Info,
                            SettingLocalizedResources.Misc_ClearSafeStor_Warn,
                            Localized._Confirm,
                            Localized._Cancel,
                            "no",
                            -1,
                            Keyboard.Default,
                            "").ContinueWith(async (t) =>
                            {
                                if (string.IsNullOrWhiteSpace(t.Result))
                                    return;
                                if (t.Result.Trim() == "yes")
                                {
                                    SecureStorage.RemoveAll();
                                    needReboot = true;

                                }
                            });
                        break;
                    }
                case "reset_Settings":
                    {
                        var warn1 = await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.Misc_ResetSettings_Warn2, Localized._Confirm, Localized._Cancel);
                        if (warn1)
                        {


                            await DisplayPromptAsync(Localized._Warn,
                                SettingLocalizedResources.Misc_ResetSettings_Warn,
                                Localized._Confirm,
                                Localized._Cancel,
                                "no",
                                -1,
                                null,
                                "").ContinueWith(async (t) =>
                                {
                                    if (string.IsNullOrWhiteSpace(t.Result))
                                        return;
                                    if (t.Result.Trim() == "yes")
                                    {
                                        SecureStorage.RemoveAll();
                                        try
                                        {
                                            Directory.Delete(MauiProgram.BasicDataPath, true);
                                        }
                                        catch
                                        {

                                        }
                                        Directory.CreateDirectory(MauiProgram.BasicDataPath);
                                        WriteSetting("reset_Settings", "true");

                                        Environment.Exit(0);
                                    }
                                });
                        }
                        break;
                    }
                case "makeDiagReport":
                    await Navigation.PushAsync(new DiagnosticSettingPage());
                    goto done;
                case "openSettingsButton":
                    var jsonPath = Path.Combine(MauiProgram.BasicDataPath, "settings.json");
                    await FileSystemService.OpenFileAsync(jsonPath);
                    goto done;
                case "render_SaveCheckpoint":
                    if (args.Value is bool b && b)
                    {
                        WriteSetting("render_SaveCheckpoint", "true");
                        Directory.CreateDirectory(Path.Combine(MauiProgram.DataPath, "RenderCheckpoint"));
                    }
                    else
                    {
                        WriteSetting("render_SaveCheckpoint", "false");
                    }
                    break;
                case "DeveloperMode":
                case "DisablePluginEngine":
                case nameof(MauiProgram.ShowRemoteSources):
                case "General_AllowOnlyOneInstance":
                    needReboot = true;
                    break;
                case "LogDiagnostics":
                    MyLoggerExtensions.LoggingDiagnosticInfo = args.Value is bool ? (bool)args.Value : false;
                    LogDiagnostic($"User toggled LogDiagnostics to {args.Value}");
                    break;

            }

            if (args.Value != null)
            {
                WriteSetting(args.Id, args.Value?.ToString() ?? "");
            }


            if (needReboot)
                await MainSettingsPage.RebootApp(this);

        done:
            { }
            //BuildPPB();
        }
        catch (Exception ex)
        {
            // �����쳣��֪ͨ�û�
            Log(ex, $"Change miscellaneous setting '{args.Id}'", this);
            await DisplayAlertAsync(Localized._Warn, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

}