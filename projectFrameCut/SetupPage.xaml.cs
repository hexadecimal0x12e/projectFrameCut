using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Setting.SettingPages;
using projectFrameCut.Shared;

namespace projectFrameCut;

public partial class SetupPage : ContentPage
{
    public SetupPage()
    {
#if WINDOWS
        App.HideNavBar();
#endif
        SettingsManager.WriteSetting("ui_ShowWelcomePage", "false");
        InitializeComponent();
        AppLogoIcon.Source = ImageHelper.LoadFromAsset("projectframecut");
        CreateShortcutLayout.IsVisible = false;
        SelectDataPathButton.IsVisible = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
        StorageStepTitle.Text = SettingsManager.SettingLocalizedResources.General_UserData_Subtitle;
        DataPathTitle.Text = SettingsManager.SettingLocalizedResources.General_UserData;
        SelectDataPathButton.Text = SettingsManager.SettingLocalizedResources.General_UserData_SelectPath;
        CachePathTitle.Text = SettingsManager.SettingLocalizedResources.General_ProjectCache_Title;
        SelectCachePathButton.Text = SettingsManager.SettingLocalizedResources.General_ProjectCache_Select;
        UpdateStoragePaths();
    }

    private string? selectedDataPath;
    private string? selectedCachePath;

    private void UpdateStoragePaths()
    {
        DataPathValue.Text = $"{SettingsManager.SettingLocalizedResources.General_UserData_Path}: {selectedDataPath ?? MauiProgram.DataPath}";
        var cachePath = selectedCachePath ?? SettingsManager.GetSetting(ProjectCachePaths.SettingKey, string.Empty);
        CachePathValue.Text = $"{SettingsManager.SettingLocalizedResources.General_ProjectCache_Path}: {(string.IsNullOrWhiteSpace(cachePath) ? SettingsManager.SettingLocalizedResources.General_ProjectCache_Default : cachePath)}";
    }

    private void NextStep_Clicked(object sender, EventArgs e)
    {
        WelcomeStep.IsVisible = false;
        StorageStep.IsVisible = true;
    }

    private void PreviousStep_Clicked(object sender, EventArgs e)
    {
        StorageStep.IsVisible = false;
        WelcomeStep.IsVisible = true;
    }

    private async void SelectDataPath_Clicked(object sender, EventArgs e)
    {
        try
        {
            var path = await FileSystemService.PickFolderAsync();
            if (string.IsNullOrWhiteSpace(path)) return;
            path = Path.GetFullPath(path);
            await Task.Run(() => ProjectCachePaths.VerifyWritable(path));
            selectedDataPath = path;
            UpdateStoragePaths();
        }
        catch (Exception ex)
        {
            Log(ex, "select setup user data directory", this);
            await DisplayAlertAsync(Localized._Warn, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

    private async void SelectCachePath_Clicked(object sender, EventArgs e)
    {
        try
        {
            var path = await FileSystemService.PickFolderAsync();
            if (string.IsNullOrWhiteSpace(path)) return;
            path = Path.GetFullPath(path);
            await Task.Run(() => ProjectCachePaths.VerifyWritable(path));
            selectedCachePath = path;
            UpdateStoragePaths();
        }
        catch (Exception ex)
        {
            Log(ex, "select setup project cache directory", this);
            await DisplayAlertAsync(Localized._Warn, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

    private async void Button_Clicked(object sender, EventArgs e)
    {
#if WINDOWS
        App.ShowNavBar();
        if (CreateDesktopShortcutCheckbox.IsChecked)
        {
            try
            {
                string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string shortcutPath = Path.Combine(desktopPath, $"{Localized.AppBrand}.lnk");
                if (projectFrameCut.Helper.HelperProgram.AppChannel.Equals("MS Store", StringComparison.InvariantCultureIgnoreCase))
                {
                    File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "projectFrameCut.Store.lnk"), shortcutPath);
                }
                else
                {
                    File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "projectFrameCut.lnk"), shortcutPath);
                }
            }
            catch (Exception ex)
            {
                Log(ex, "Create desktop shortcut.", this);
            }
        }
#endif
#if WINDOWS || LINUX
        var devices = projectFrameCut.Render.HwAccelEngine.AcceleratorsManager.DiscoverDevices();
        if (!devices.Any(c => c.Type != "CPU"))
        {
            await DisplayAlertAsync(Localized._Warn, Localized.WelocmePage_NoAccel, Localized._OK);
        }

        // Auto-select best non-CPU accelerator and persist to accels.json.
        // AcceleratorsManager will be re-initialized on next plugin load.
        var best = devices
            .Select(c => (c, c.Type switch { "Cuda" => 10, "OpenCL" => 5, "CPU" => -10, _ => 1 }))
            .OrderByDescending(t => t.Item2).ThenByDescending(t => t.c.Name)
            .FirstOrDefault().c;
        if (best is not null)
        {
            var nonCpuDevices = devices.Where(c => c.Type != "CPU").ToList();
            projectFrameCut.Render.HwAccelEngine.AcceleratorsManager.SetDefaultAccelerator(best.Name);
            Log($"Auto-selected accelerator: {best.Name} ({best.Type}).");
        }

#endif
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pathsChanged = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(selectedDataPath) &&
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedDataPath)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(MauiProgram.DataPath)), pathComparison))
            {
                File.WriteAllText(Path.Combine(MauiProgram.BasicDataPath, "OverrideUserDataPath.txt"), selectedDataPath);
                pathsChanged = true;
            }

            if (!string.IsNullOrWhiteSpace(selectedCachePath) &&
                !string.Equals(selectedCachePath, SettingsManager.GetSetting(ProjectCachePaths.SettingKey, string.Empty), pathComparison))
            {
                SettingsManager.WriteSetting(ProjectCachePaths.SettingKey, selectedCachePath);
                pathsChanged = true;
            }
        }
        catch (Exception ex)
        {
            Log(ex, "save setup storage locations", this);
            await DisplayAlertAsync(Localized._Warn, Localized._ExceptionTemplate(ex), Localized._OK);
            return;
        }

        if (pathsChanged)
            await MainSettingsPage.RebootApp(this);

        SettingsManager.WriteSetting("ui_ShowWelcomePage", "false");
        MainSettingsPage.SyncSettingToModules();
        await Navigation.PushAsync(new HomePage());
    }

}