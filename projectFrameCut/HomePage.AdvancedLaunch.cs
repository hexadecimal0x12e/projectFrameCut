using LocalizedResources;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using projectFrameCut.Services;
using projectFrameCut.ViewModels;
using projectFrameCut.Setting.SettingManager;

namespace projectFrameCut;

public partial class HomePage
{
    private readonly List<(Switch Toggle, bool Default)> _advancedLaunchToggles = [];
    private ProjectsViewModel? _advancedLaunchProject;
    private Switch? _advancedLaunchDaemonSwitch;
    private Switch? _advancedLaunchIndependentEditingSwitch;
    private Switch? _advancedLaunchExternalBackendSwitch;
    private Switch? _advancedLaunchPluginsSwitch;
    private Switch? _advancedLaunchConsoleSwitch;
    private Switch? _advancedLaunchDynamicPreviewSwitch;
    private Switch? _advancedLaunchLightweightHostSwitch;
    private Grid? _advancedLaunchConsoleRow;
    private Grid? _advancedLaunchIndependentEditingRow;
    private Grid? _advancedLaunchLightweightHostRow;
    private bool _advancedLaunchCanUseIndependentEditing;

    private void ShowAdvancedLaunchOptions(ProjectsViewModel vmItem)
    {
        _advancedLaunchProject = vmItem;
        BuildAdvancedLaunchOptions();
        AdvancedLaunchTitle.Text = Localized.HomePage_ProjectContextMenu_AdvancedLaunch;
        AdvancedLaunchDescription.Text = Localized.HomePage_AdvancedLaunch_Description;
        AdvancedLaunchResetButton.Text = Localized.HomePage_AdvancedLaunch_Reset;
        AdvancedLaunchCancelButton.Text = Localized._Cancel;
        AdvancedLaunchStartButton.Text = Localized.HomePage_AdvancedLaunch_Start;
        AdvancedLaunchOverlay.IsVisible = true;
    }

    private void BuildAdvancedLaunchOptions()
    {
        _advancedLaunchToggles.Clear();
        AdvancedLaunchOptionsHost.Children.Clear();
        bool canUseDaemon = LocalDaemon.IsEnabled;
        bool canUseExternalBackend = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
            || RenderRpcBootstrap.SupportsCliRenderProcess;
        AddAdvancedLaunchOption(out _advancedLaunchDaemonSwitch, Localized.HomePage_AdvancedLaunch_UseDaemon,
            canUseDaemon ? Localized.HomePage_AdvancedLaunch_UseDaemon_Desc : Localized.HomePage_AdvancedLaunch_DaemonUnavailable,
            canUseDaemon, canUseDaemon);
        _advancedLaunchCanUseIndependentEditing = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
        _advancedLaunchIndependentEditingRow = AddAdvancedLaunchOption(out _advancedLaunchIndependentEditingSwitch,
            Localized.HomePage_AdvancedLaunch_UseIndependentEditingService,
            Localized.HomePage_AdvancedLaunch_UseIndependentEditingService_Desc,
            EditingServerProcessManager.SupportsCliEditingProcess, _advancedLaunchCanUseIndependentEditing);
        AddAdvancedLaunchOption(out _advancedLaunchExternalBackendSwitch, Localized.HomePage_AdvancedLaunch_UseExternalBackend,
            Localized.HomePage_AdvancedLaunch_UseExternalBackend_Desc,
            RenderRpcBootstrap.SupportsCliRenderProcess, canUseExternalBackend);
        AddAdvancedLaunchOption(out _advancedLaunchPluginsSwitch, Localized.HomePage_AdvancedLaunch_LoadProjectPlugins,
            Localized.HomePage_AdvancedLaunch_LoadProjectPlugins_Desc, true, true);
        _advancedLaunchConsoleRow = AddAdvancedLaunchOption(out _advancedLaunchConsoleSwitch, Localized.HomePage_AdvancedLaunch_ShowBackendConsole,
            Localized.HomePage_AdvancedLaunch_ShowBackendConsole_Desc,
            SettingsManager.IsBoolSettingTrue("render_RpcServerShowConsole"), true);
        AddAdvancedLaunchOption(out _advancedLaunchDynamicPreviewSwitch, Localized.HomePage_AdvancedLaunch_UseDynamicPreview,
            Localized.HomePage_AdvancedLaunch_UseDynamicPreview_Desc, true, true);
        _advancedLaunchLightweightHostRow = AddAdvancedLaunchOption(out _advancedLaunchLightweightHostSwitch,
            Localized.HomePage_AdvancedLaunch_UseLightweightDynamicPreviewHost,
            Localized.HomePage_AdvancedLaunch_UseLightweightDynamicPreviewHost_Desc,
            SettingsManager.IsBoolSettingTrueOrDefault("Edit_UseLightweightDynamicPreviewHost", true), true);
        _advancedLaunchExternalBackendSwitch.Toggled += (_, _) => SyncAdvancedLaunchDependencies();
        _advancedLaunchDynamicPreviewSwitch.Toggled += (_, _) => SyncAdvancedLaunchDependencies();
        _advancedLaunchDaemonSwitch.Toggled += (_, _) => SyncAdvancedLaunchDependencies();
        SyncAdvancedLaunchDependencies();
    }

    private Grid AddAdvancedLaunchOption(out Switch toggle, string title, string description, bool isOn, bool isEnabled)
    {
        toggle = new Switch
        {
            IsToggled = isOn,
            IsEnabled = isEnabled,
            VerticalOptions = LayoutOptions.Center
        };
        _advancedLaunchToggles.Add((toggle, isOn));
        var text = new VerticalStackLayout { Spacing = 2 };
        text.Children.Add(new Label { Text = title, FontSize = 15 });
        text.Children.Add(new Label { Text = description, FontSize = 12, TextColor = Colors.Gray });
        var row = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 12
        };
        Grid.SetColumn(toggle, 1);
        row.Children.Add(text);
        row.Children.Add(toggle);
        AdvancedLaunchOptionsHost.Children.Add(row);
        return row;
    }

    private void SyncAdvancedLaunchDependencies()
    {
        bool editingEnabled = _advancedLaunchCanUseIndependentEditing && _advancedLaunchDaemonSwitch?.IsToggled != true;
        if (_advancedLaunchIndependentEditingSwitch is { } editing)
        {
            editing.IsEnabled = editingEnabled;
            if (_advancedLaunchIndependentEditingRow is { } editingRow) editingRow.Opacity = editingEnabled ? 1 : 0.5;
        }
        bool consoleEnabled = _advancedLaunchExternalBackendSwitch?.IsToggled == true;
        if (_advancedLaunchConsoleSwitch is { } console)
        {
            console.IsEnabled = consoleEnabled;
            if (_advancedLaunchConsoleRow is { } consoleRow) consoleRow.Opacity = consoleEnabled ? 1 : 0.5;
        }
        bool lightweightEnabled = _advancedLaunchDynamicPreviewSwitch?.IsToggled == true;
        if (_advancedLaunchLightweightHostSwitch is { } lightweight)
        {
            lightweight.IsEnabled = lightweightEnabled;
            if (_advancedLaunchLightweightHostRow is { } lightweightRow) lightweightRow.Opacity = lightweightEnabled ? 1 : 0.5;
        }
    }

    private void AdvancedLaunchReset_Clicked(object? sender, EventArgs e)
    {
        foreach (var (toggle, value) in _advancedLaunchToggles) toggle.IsToggled = value;
        SyncAdvancedLaunchDependencies();
    }

    private void AdvancedLaunchCancel_Clicked(object? sender, EventArgs e) => HideAdvancedLaunchOverlay();

    private void AdvancedLaunchOverlay_Tapped(object? sender, TappedEventArgs e) => HideAdvancedLaunchOverlay();

    private void AdvancedLaunchCard_Tapped(object? sender, TappedEventArgs e) { }

    private void HideAdvancedLaunchOverlay()
    {
        AdvancedLaunchOverlay.IsVisible = false;
        _advancedLaunchProject = null;
    }

    private async void AdvancedLaunchStart_Clicked(object? sender, EventArgs e)
    {
        if (_advancedLaunchProject is not { } project) return;
        var env = new DraftLaunchEnvironment
        {
            UseDaemon = _advancedLaunchDaemonSwitch is { IsEnabled: true, IsToggled: true },
            UseIndependentEditingService = _advancedLaunchIndependentEditingSwitch is { IsEnabled: true, IsToggled: true },
            UseExternalBackend = _advancedLaunchExternalBackendSwitch?.IsToggled == true,
            LoadProjectPlugins = _advancedLaunchPluginsSwitch?.IsToggled == true,
            ShowBackendConsole = _advancedLaunchConsoleSwitch is { IsEnabled: true, IsToggled: true },
            UseDynamicPreview = _advancedLaunchDynamicPreviewSwitch?.IsToggled == true,
            UseLightweightDynamicPreviewHost = _advancedLaunchLightweightHostSwitch is { IsEnabled: true, IsToggled: true }
        };
        HideAdvancedLaunchOverlay();
        Log($"Advanced launch for '{project.Name}': daemon={env.UseDaemon}, independentEditing={env.UseIndependentEditingService}, externalBackend={env.UseExternalBackend}, projectPlugins={env.LoadProjectPlugins}, backendConsole={env.ShowBackendConsole}, dynamicPreview={env.UseDynamicPreview}, lightweightPreview={env.UseLightweightDynamicPreviewHost}.");
        await GoDraft(project, launchEnvironment: env);
    }
}
