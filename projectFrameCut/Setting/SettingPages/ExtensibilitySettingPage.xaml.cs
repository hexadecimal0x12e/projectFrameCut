using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Plugins;

using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.ApplicationPluginBase;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using static projectFrameCut.Setting.SettingManager.SettingsManager;
#if ANDROID
using projectFrameCut.Platforms.Android;
#endif

namespace projectFrameCut.Setting.SettingPages;

public partial class ExtensibilitySettingPage : ContentPage
{
    public PropertyPanelBuilder rootPPB;
    string AdvanceConfigPageViewing = "";
    string selectedTab = "UserPlugins";
    bool building;
    bool rebuildPending;
#if ANDROID
    bool connectingAndroidWorkers;
#endif

    public ExtensibilitySettingPage()
    {
        AdvanceConfigPageViewing = "";
#if !WINDOWS
        BuildPPB();
#endif
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        AdvanceConfigPageViewing = "";
#if WINDOWS || ANDROID
        BuildPPB();
#else
        if (externalRpcAllowed != ExternalRpcPipeSettings.Load(MauiProgram.BasicDataPath).AllowExternalRPC) BuildPPB();
#endif
    }

    private bool externalRpcAllowed;

    async void BuildPPB()
    {
        if (building)
        {
            rebuildPending = true;
            return;
        }
        building = true;
        try
        {
            do
            {
                rebuildPending = false;
                await BuildPPBCoreAsync();
            } while (rebuildPending);
        }
        catch (Exception ex)
        {
            Log(ex, "Build extensibility settings", this);
        }
        finally
        {
            building = false;
        }
    }

    async Task BuildPPBCoreAsync()
    {
#if WINDOWS
        await WindowsAppExtensionService.RefreshAsync();
#endif
        externalRpcAllowed = ExternalRpcPipeSettings.Load(MauiProgram.BasicDataPath).AllowExternalRPC;
        if (!string.IsNullOrWhiteSpace(AdvanceConfigPageViewing))
        {
            await BuildAdvancedConfig(AdvanceConfigPageViewing);
        }
        Title = Localized.MainSettingsPage_Tab_Extensibility;
        rootPPB = BuildUserPlugins();
        var userPlugins = rootPPB.ListenToChanges((e) => SettingInvoker(e, this)).Build();
        var drop = new DropGestureRecognizer { AllowDrop = true };
        drop.Drop += async (_, e) =>
        {
            Dispatcher.Dispatch(() =>
            {
                Content = new VerticalStackLayout
                {
                    Children =
                    {
                        new ActivityIndicator { IsRunning = true },
                        new Label { Text = Localized.LandingPage_Loading }
                    },
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center
                };
            });
            foreach (var item in await FileDropHelper.GetFilePathsFromDrop(e))
            {
                await PluginService.AddAPlugin(item, this);
            }
            BuildPPB();
        };
        userPlugins.GestureRecognizers.Clear();
        userPlugins.GestureRecognizers.Add(drop);

        var tabs = new CompactTabView
        {
            TabItems = new ObservableCollection<TabbedViewItem>
            {
                new() { Header = SettingLocalizedResources.Plugin_ManagePlugins, Tag = "UserPlugins", Content = new ScrollView { Content = userPlugins } },
                new() { Header = Localized.MainSettingsPage_Tab_Advanced, Tag = "Advanced", LazyContentFactory = (await BuildPluginAdvanced()).ListenToChanges((e) => SettingInvoker(e, this)).BuildWithScrollView }
            }
        };
        if (externalRpcAllowed)
            tabs.TabItems.Insert(2, new() { Header = SettingLocalizedResources.ExternalRpc_Clients, Tag = "ExternalRpc", LazyContentFactory = BuildExternalRpcClients().ListenToChanges((e) => SettingInvoker(e, this)).BuildWithScrollView });
        else if (selectedTab == "ExternalRpc") selectedTab = "UserPlugins";
        tabs.OnTabSwitched += (_, item) => selectedTab = item.Tag;
        tabs.SelectByTag(selectedTab);
        Content = tabs;
    }

    private PropertyPanelBuilder BuildUserPlugins()
    {
        var ppb = new PropertyPanelBuilder();
        foreach (var item in PluginManager.LoadedPlugins.Where(c => !IsInternalPlugin(c.Value)))
        {
#if WINDOWS
            if (WindowsAppExtensionService.IsLoadedExtension(item.Value)) continue;
#endif
            AddPlugin(ppb, item.Key, item.Value);
        }

        var disabledPlugins = PluginService.GetDisabledPlugins();
        if (PluginService.FailedLoadPlugin.Any() || disabledPlugins.Any())
        {
            ppb.AddSeparator()
                .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Plugin_FailLoad, SettingLocalizedResources.Plugin_FailLoad_Subtitle));
            foreach (var plugin in disabledPlugins)
            {
                ppb.AddText(new TitleAndDescriptionLineLabel(plugin.Id, SettingLocalizedResources.Plugin_FailLoad_Disabled))
                    .AddButton($"EnablePlugin,{plugin.Id}", SettingLocalizedResources.Plugin_Enable(plugin.Id));
            }
            foreach (var plugin in PluginService.FailedLoadPlugin)
            {
                ppb.AddText(new TitleAndDescriptionLineLabel(plugin.Key, SettingLocalizedResources.Plugin_FailLoad_FailedBeacuse(plugin.Value)));
#if ANDROID
                var modes = GetIsolationModes(plugin.Key);
                if (modes.ContainsValue(PluginIsolationMode.ProcessIsolation))
                    AddIsolationPicker(ppb, $"FailedPluginIsolationMode,{plugin.Key}", plugin.Key, modes);
                if (modes.ContainsValue(PluginIsolationMode.ProcessIsolation) ||
                    (PluginService.IsProcessIsolationSupported && PluginService.TryGetPluginItem(plugin.Key, out var item) &&
                        item?.BackendKind == PluginBackendKind.External))
                    ppb.AddButton($"RetryAndroidPlugin,{plugin.Key}", SettingLocalizedResources.Plugin_AndroidWorker_Retry);
#endif
                ppb.AddButton($"RemoveFailedPlugin,{plugin.Key}", SettingLocalizedResources.Plugin_Remove);
            }
        }
        ppb.AddButton("addButton", SettingLocalizedResources.Plugin_AddOne);
#if WINDOWS
        BuildWindowsAppExtensions(ppb);
#endif
        return ppb;
    }

#if WINDOWS
    private void BuildWindowsAppExtensions(PropertyPanelBuilder ppb)
    {
        ppb.AddSeparator().AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_WindowsExtensions, 20));
        if (WindowsAppExtensionService.DiscoveryFailure is { } failure)
            ppb.AddText(SettingLocalizedResources.Plugin_FailLoad_FailedBeacuse(failure));
        if (WindowsAppExtensionService.Plugins.Count == 0)
            ppb.AddText(SettingLocalizedResources.Plugin_WindowsExtensions_None);
        foreach (var extension in WindowsAppExtensionService.Plugins)
        {
            var item = extension.Item;
            var isLoaded = PluginManager.LoadedPlugins.TryGetValue(item.Id, out var plugin)
                && WindowsAppExtensionService.IsLoadedExtension(plugin)
                && WindowsAppExtensionService.GetLoadedPluginRoot(item.Id) == extension.PublicRoot;
            if (isLoaded) AddPlugin(ppb, item.Id, plugin!);
            else ppb.AddSeparator().AddText(new TitleAndDescriptionLineLabel(item.Name, item.Description));
            ppb.AddText(new SingleLineLabel(extension.Key, 12))
                .AddText(item.Enabled ? SettingLocalizedResources.Plugin_WindowsExtensions_Enabled : SettingLocalizedResources.Plugin_FailLoad_Disabled);
            if (extension.RequiresRestart)
                ppb.AddText(SettingLocalizedResources.Plugin_WindowsExtensions_Restart);
            else if (extension.HasConflict)
                ppb.AddText(SettingLocalizedResources.Plugin_WindowsExtensions_Conflict);
            else if (extension.Metadata is null && extension.Failure is null)
                ppb.AddText(SettingLocalizedResources.Plugin_WindowsExtensions_Unavailable);
            if ((extension.Failure ?? WindowsAppExtensionService.GetLoadFailure(extension)) is { } error)
                ppb.AddText(SettingLocalizedResources.Plugin_FailLoad_FailedBeacuse(error));
            if (!isLoaded && extension.IsAvailable && WindowsAppExtensionService.DiscoveryFailure is null
                && WindowsAppExtensionService.IsPluginEngineEnabled)
                ppb.AddButton(SettingLocalizedResources.Plugin_Enable(item.Name), async (_, _) => await SetWindowsAppExtensionEnabledAsync(extension.Key, true));
            if (item.Enabled)
                ppb.AddButton(SettingLocalizedResources.Plugin_Disable(item.Name), async (_, _) => await SetWindowsAppExtensionEnabledAsync(extension.Key, false));
        }
    }

    private async Task SetWindowsAppExtensionEnabledAsync(string key, bool enabled)
    {
        try
        {
            await WindowsAppExtensionService.SetEnabledAsync(key, enabled);
        }
        catch (Exception ex)
        {
            Log(ex, $"Change Windows plugin extension '{key}'", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        BuildPPB();
    }
#endif

    private async Task<PropertyPanelBuilder> BuildPluginAdvanced()
    {
        var ppb = new PropertyPanelBuilder();
#if ANDROID
        var workerModes = GetProjectWorkerModes();
        ppb.AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.AndroidProjectWorker_Title, SettingLocalizedResources.AndroidProjectWorker_Desc));
        ppb.AddPicker(AndroidProjectWorker.ModeSetting,
            SettingLocalizedResources.AndroidProjectWorker_Mode,
            workerModes.Keys.ToArray(), workerModes.First(item => item.Value == AndroidProjectWorker.ConfiguredMode).Key)
            .AddText(SettingLocalizedResources.AndroidProjectWorker_Restart);
        var launchMethods = GetProjectWorkerLaunchMethods();
        ppb.AddPicker(AndroidProjectWorker.LaunchMethodSetting, SettingLocalizedResources.AndroidProjectWorker_DefaultLaunchMethod,
            launchMethods.Keys.ToArray(), launchMethods.First(item => item.Value == AndroidProjectWorker.ConfiguredLaunchMethod).Key)
            .AddSeparator();
        if (AndroidPluginWorkerHost.IsConnected)
            ppb.AddText(SettingLocalizedResources.Plugin_AndroidWorker_Connected);
        else if (AndroidPluginWorkerHost.IsSupported)
            ppb.AddText(SettingLocalizedResources.Plugin_AndroidWorker_Waiting)
                .AddButton("AndroidWorkerConnect", SettingLocalizedResources.Plugin_AndroidWorker_Connect);
#endif
        ppb.AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_InternalPlugins, 20));
        foreach (var item in PluginManager.LoadedPlugins.Where(c => IsInternalPlugin(c.Value)))
        {
            AddPlugin(ppb, item.Key, item.Value);
        }
        ppb.AddSeparator()
            .AddText(new SingleLineLabel(Localized.MainSettingsPage_Tab_Advanced, 20))
            .AddButton(SettingLocalizedResources.Plugin_ReloadAllButton, async (_, _) =>
            {
                try
                {
                    PluginManager.ForceUnloadAll();
                }
                catch (Exception ex)
                {
                    Log(ex, "unload all");
                }
                try
                {
                    List<IPluginBase> plugins =
                    [
                        new InternalApplicationPluginBase(),
                        new Render.HwAccelEngine.HwAccelEnginePlugin()
                        {
#if ANDROID
                            DefaultComputeBackend = GetSetting("render_AndroidHWAccelType", "vulkan")
#endif
                        },
                        ..MauiProgram.IntegratedPlugins,
                    ];
                    PluginService.FailedLoadPlugin.Clear();
#if ANDROID
                    plugins.AddRange(await Task.Run(() => PluginService.LoadUserPlugins(internalPlugins: plugins)));
#else
                    plugins.AddRange(PluginService.LoadUserPlugins(internalPlugins: plugins));
#endif
                    PluginManager.Init(plugins);
                    BuildPPB();
                    await DisplayAlertAsync(Localized._Info, SettingLocalizedResources.Advanced_Success, Localized._OK);
                }
                catch (Exception ex)
                {
                    Log(ex, "Load plugins", this);
                }
            })
            .AddCheckbox("DisablePluginEngine", SettingLocalizedResources.Advanced_DisablePluginEngine, IsBoolSettingTrue("DisablePluginEngine"));

#if DEBUG
        ppb.AddSeparator()
            .AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_DevelopmentTrust, 20))
            .AddCheckbox(PluginService.DisablePluginTrustSetting,
                new TitleAndDescriptionLineLabel(SettingLocalizedResources.Plugin_DisableTrust, SettingLocalizedResources.Plugin_DisableTrust_Description),
                PluginService.IsPluginTrustDisabled);
#endif
        ppb.AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Plugin_DevelopmentRoots, SettingLocalizedResources.Plugin_DevelopmentRoots_Description))
            .AddButton("PluginAddDevelopmentRoot", SettingLocalizedResources.Plugin_AddDevelopmentRoot);
        try
        {
            var roots = await PluginService.GetDevelopmentRootCertificatesAsync();
            if (roots.Count == 0)
                ppb.AddText(SettingLocalizedResources.Plugin_NoDevelopmentRoots);
            foreach (var root in roots)
            {
                ppb.AddText(new TitleAndDescriptionLineLabel(root.Label ?? root.Fingerprint, root.Fingerprint))
                    .AddButton($"PluginRemoveDevelopmentRoot,{root.Fingerprint}", SettingLocalizedResources.Plugin_RemoveDevelopmentRoot);
            }
        }
        catch (Exception ex)
        {
            Log(ex, "List development plugin roots", this);
            ppb.AddText(Localized._ExceptionTemplate(ex));
        }
        return ppb;
    }

    private static PropertyPanelBuilder BuildExternalRpcClients()
    {
        var ppb = new PropertyPanelBuilder();
        var clients = ExternalRpcAuthorizationStore.Read(ExternalRpcAuthorizationStore.GetPath(Path.Combine(CLIProgram.AppDataPath, "RpcRequest")))
            .Where(c => !c.Revoked).OrderBy(c => c.AppName).ToArray();
        if (clients.Length == 0)
            ppb.AddText(new SingleLineLabel(SettingLocalizedResources.ExternalRpc_NoClients, 14));
        foreach (var client in clients)
        {
            ppb.AddSeparator()
                .AddText(new TitleAndDescriptionLineLabel(client.AppName, $"{client.Author} ({client.ClientId})"))
                .AddText($"{Localized.Extensibility_RPC_ClientLastUsed}{client.LastUsedAt?.ToLocalTime().ToString("g") ?? "-"}")
                .AddButton($"ExternalRpcRevoke,{client.ClientId}", SettingLocalizedResources.ExternalRpc_Revoke);
        }
        return ppb;
    }

    private static void AddPlugin(PropertyPanelBuilder ppb, string id, IPluginBase plugin)
    {
        var name = plugin.ReadLocalizationItem("_PluginBase_Name_", Localized._LocaleId_) ?? plugin.Name;
        var desc = plugin.ReadLocalizationItem("_PluginBase_Description_", Localized._LocaleId_) ?? plugin.Description;
        var author = plugin.ReadLocalizationItem("_PluginBase_Author_", Localized._LocaleId_) ?? plugin.Author;
        ppb.AddSeparator()
            .AddText(new TitleAndDescriptionLineLabel(name, desc))
            .AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_DetailInfo(author, plugin.Version, plugin.PluginID), 12))
            .AddButton($"MoreOption,{id}", SettingLocalizedResources.Plugin_MoreOption);
    }

    private static bool IsInternalPlugin(IPluginBase plugin) =>
        plugin.Properties.TryGetValue("IsInternalPlugin", out var value) && bool.TryParse(value, out var result) && result;

    private static Dictionary<string, PluginIsolationMode> GetIsolationModes(string id)
    {
        Dictionary<string, PluginIsolationMode> modes = [];
        if (!PluginService.IsProcessIsolationSupported || !PluginService.TryGetPluginItem(id, out var item)
            || item?.BackendKind != PluginBackendKind.ManagedAssembly)
            return modes;

        if (OperatingSystem.IsWindows() && PluginService.SupportsIsolationMode(PluginIsolationMode.Containerized, item.MaximumSupportedIsolationMode))
            modes[SettingLocalizedResources.Plugin_IsolationMode_Containerized] = PluginIsolationMode.Containerized;
        if (PluginService.SupportsIsolationMode(PluginIsolationMode.ProcessIsolation, item.MaximumSupportedIsolationMode))
            modes[SettingLocalizedResources.Plugin_IsolationMode_Process] = PluginIsolationMode.ProcessIsolation;
        if (PluginService.SupportsIsolationMode(PluginIsolationMode.None, item.MaximumSupportedIsolationMode))
            modes[SettingLocalizedResources.Plugin_IsolationMode_None] = PluginIsolationMode.None;
        return modes;
    }

    private static PropertyPanelBuilder AddIsolationPicker(PropertyPanelBuilder panel, string controlId, string pluginId,
        Dictionary<string, PluginIsolationMode> modes)
    {
        var current = PluginService.GetConfiguredIsolationMode(pluginId);
        return panel.AddPicker(controlId, SettingLocalizedResources.Plugin_IsolationMode, modes.Keys.ToArray(),
            modes.FirstOrDefault(c => c.Value == current).Key ?? modes.Keys.First());
    }

    private static async Task<bool> SetIsolationModeAsync(Page page, string id, PluginIsolationMode mode)
    {
        if (mode == PluginService.GetConfiguredIsolationMode(id)) return false;
        if (mode != PluginIsolationMode.Containerized)
        {
            var warning = SettingLocalizedResources.Plugin_IsolationMode_LowLevelWarn;
#if ANDROID
            if (mode == PluginIsolationMode.ProcessIsolation) warning = SettingLocalizedResources.Plugin_AndroidWorker_ShellWarning;
#endif
            if (!await page.DisplayAlertAsync(Localized._Warn, warning, Localized._Confirm, Localized._Cancel)) return false;
        }
        PluginService.SetPluginIsolationMode(id, mode);
        return true;
    }

#if ANDROID
    private static Dictionary<string, AndroidProjectWorkerMode> GetProjectWorkerModes() => new()
    {
        [SettingLocalizedResources.AndroidProjectWorker_MultiProcess] = AndroidProjectWorkerMode.MultiProcess,
        [SettingLocalizedResources.AndroidProjectWorker_Service] = AndroidProjectWorkerMode.Service,
        [SettingLocalizedResources.AndroidProjectWorker_InProcess] = AndroidProjectWorkerMode.InProcess,
    };

    private static Dictionary<string, AndroidWorkerLaunchMethod> GetProjectWorkerLaunchMethods() => new()
    {
        [SettingLocalizedResources.AndroidProjectWorker_BuiltIn] = AndroidWorkerLaunchMethod.BuiltIn,
        ["Shizuku"] = AndroidWorkerLaunchMethod.Shizuku,
        [SettingLocalizedResources.Plugin_AndroidWorker_ManualAdb] = AndroidWorkerLaunchMethod.Adb,
    };

    private static async Task RetryAndroidPluginAsync(string id)
    {
        var (plugin, failure) = await PluginService.CreateFromID(id);
        if (plugin is null)
        {
            PluginService.FailedLoadPlugin[id] = failure ?? string.Empty;
            return;
        }
        try
        {
            if (plugin is IApplicationPluginBase app) app.OnApplicationPluginLoaded();
            PluginManager.LoadFrom(plugin);
            PluginService.FailedLoadPlugin.Remove(id);
        }
        catch
        {
            plugin.OnClosing();
            throw;
        }
    }
#endif

    private async Task BuildAdvancedConfig(string id)
    {
        if (!PluginManager.LoadedPlugins.TryGetValue(id, out var plugin))
        {
            await Navigation.PopAsync();
            BuildPPB();
            return;
        }
        var page = new ContentPage { };
        var name = plugin.ReadLocalizationItem("_PluginBase_Name_", Localized._LocaleId_) ?? plugin.Name;
        var desc = plugin.ReadLocalizationItem("_PluginBase_Description_", Localized._LocaleId_) ?? plugin.Description;
        var ppb = new PropertyPanelBuilder();

        var isolationModes = GetIsolationModes(id);
        if (isolationModes.Count > 0)
        {
            ppb.AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_DetailConfig(name), 25));
            AddIsolationPicker(ppb, "PluginIsolationMode", id, isolationModes)
                .AddSeparator()
                .AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_DetailConfig_Subtitle(name), 14));
        }
        else
        {
            ppb.AddText(new TitleAndDescriptionLineLabel(SettingLocalizedResources.Plugin_DetailConfig(name), SettingLocalizedResources.Plugin_DetailConfig_Subtitle(name)));
        }

        if (plugin is IApplicationPluginBase appBase)
        {
            try
            {
                var settingPage = appBase.SettingPageProvider(ref appBase);
                if (settingPage is null)
                {
                    ppb.AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_DetailConfig_None(name), 16, FontAttributes.None, Colors.Gray));
                }
                else
                {
                    ppb.AddCustomChild(settingPage);
                }
            }
            catch (Exception ex)
            {
                Log(ex, $"Create setting page for {name}", this);
                ppb.AddText(new SingleLineLabel($"Failed to create setting page: {Localized._ExceptionTemplate(ex)}", 16, FontAttributes.None, Colors.Red));
            }
        }
        else if (plugin.Configuration.Any())
        {
            foreach (var item in plugin.Configuration)
            {
                ppb.AddEntry($"PluginCfg,{item.Key}",
                    plugin.ConfigurationDisplayString.FirstOrDefault
                        (c => c.Key == Localized._LocaleId_, plugin.ConfigurationDisplayString.First()).Value
                        .FirstOrDefault(c => c.Key == item.Key, new KeyValuePair<string, string>(item.Key, item.Key))
                        .Value,
                    item.Value, item.Value);
            }
        }
        else
        {
            ppb.AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_DetailConfig_None(name), 16, FontAttributes.None, Colors.Gray));
        }

        ppb.AddSeparator()
           .AddText(new SingleLineLabel(Localized.HomePage_ProjectContextMenu(name), 20, FontAttributes.None))
           .AddButton($"ViewProvided,{id}", SettingLocalizedResources.Plugin_ViewWhatProvided(plugin.Name));
        if (IsInternalPlugin(plugin))
        {
            ppb.AddText(new SingleLineLabel(SettingLocalizedResources.Plugin_CannotRemoveInternalPlugin, 14, default, Colors.Grey));
        }
        else
        {
            ppb
              .AddButton($"DisablePlugin,{id}", SettingLocalizedResources.Plugin_Disable(name))
              .AddButton($"GotoHomepage,{id}", SettingLocalizedResources.Plugin_GotoHomepage(name))
              //.AddButton($"UpdatePlugin,{id}", SettingLocalizedResources.Plugin_UpdatePlugin(name)) //todo
              .AddButton($"OpenDataDir,{id}", SettingLocalizedResources.Plugin_OpenDataDir);
#if WINDOWS
            if (!WindowsAppExtensionService.IsLoadedExtension(plugin))
#endif
                ppb.AddButton($"RemovePlugin,{id}", SettingLocalizedResources.Plugin_Remove);
        }


        ppb.ListenToChanges(async (e) =>
        {
            if (e.Id == "PluginIsolationMode")
            {
                if (e.Value is string selectedMode && isolationModes.TryGetValue(selectedMode, out var mode)
                    && await SetIsolationModeAsync(page, id, mode))
                    _ = MainSettingsPage.RebootApp(page);
            }
            else if (e.Id.StartsWith("PluginCfg,"))
            {
                var cfgKey = e.Id.Split(',')[1];
                var newCfg = plugin.Configuration.ToDictionary(c => c.Key, c => c.Key == cfgKey ? e.Value?.ToString() ?? "" : c.Value);
                plugin.Configuration = newCfg;
            }
            else
            {
                SettingInvoker(e, page);
            }
        });

        page.Content = new ScrollView { Content = ppb.Build() };

        page.Disappearing += async (s, e) =>
        {
            await SavePluginConfiguration(plugin);
        };

        await Navigation.PushAsync(page);


    }

    private async Task SavePluginConfiguration(IPluginBase plugin)
    {
        try
        {
            var pluginDir = Path.Combine(MauiProgram.BasicDataPath, "Plugins", plugin.PluginID);
            Directory.CreateDirectory(pluginDir);

            var optionFilePath = Path.Combine(pluginDir, "option.json");
            var configJson = JsonSerializer.Serialize(plugin.Configuration);
            await File.WriteAllTextAsync(optionFilePath, configJson);
        }
        catch (Exception ex)
        {
            Log(ex, $"Failed to save plugin configuration for {plugin.PluginID}");
        }
    }

    private async void SettingInvoker(PropertyPanelPropertyChangedEventArgs args, Page? currentPage = null)
    {
        try
        {
            currentPage ??= this;
#if ANDROID
            if (args.Id == AndroidProjectWorker.ModeSetting)
            {
                if (args.Value is string selectedMode && GetProjectWorkerModes().TryGetValue(selectedMode, out var mode)
                    && mode != AndroidProjectWorker.ConfiguredMode)
                {
                    _ = AndroidProjectWorker.Mode;
                    WriteSetting(AndroidProjectWorker.ModeSetting, mode.ToString());
                    await MainSettingsPage.RebootApp(currentPage);
                }
                return;
            }
            if (args.Id == AndroidProjectWorker.LaunchMethodSetting)
            {
                if (args.Value is string selected && GetProjectWorkerLaunchMethods().TryGetValue(selected, out var method))
                    WriteSetting(AndroidProjectWorker.LaunchMethodSetting, method.ToString());
                return;
            }
            if (args.Id == "AndroidWorkerConnect" || args.Id.StartsWith("RetryAndroidPlugin,", StringComparison.Ordinal))
            {
                if (connectingAndroidWorkers) return;
                connectingAndroidWorkers = true;
                try
                {
                    if (args.Id == "AndroidWorkerConnect")
                    {
                        var reconnecting = AndroidPluginWorkerHost.WasConnected && !AndroidPluginWorkerHost.IsConnected;
                        await AndroidPluginWorkerHost.ConnectAsync();
                        var plugins = PluginService.FailedLoadPlugin.Keys.ToArray();
                        if (reconnecting)
                            plugins = plugins.Union(PluginManager.LoadedPlugins.Where(c => c.Value is IsolatedPluginProxy or ExternalPluginProxy).Select(c => c.Key)).ToArray();
                        foreach (var pluginId in plugins)
                            if (PluginService.GetConfiguredIsolationMode(pluginId) == PluginIsolationMode.ProcessIsolation)
                                await RetryAndroidPluginAsync(pluginId);
                    }
                    else
                    {
                        await RetryAndroidPluginAsync(args.Id.Split(',', 2)[1]);
                    }
                }
                catch (OperationCanceledException) { }
                finally
                {
                    connectingAndroidWorkers = false;
                    BuildPPB();
                }
                return;
            }
#endif
#if DEBUG
            if (args.Id == PluginService.DisablePluginTrustSetting)
            {
                WriteSetting(args.Id, Convert.ToBoolean(args.Value).ToString());
                Log($"Debug plugin trust validation disabled: {PluginService.IsPluginTrustDisabled}.", "warn");
                return;
            }
#endif
            if (args.Id == "PluginAddDevelopmentRoot")
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = SettingLocalizedResources.Plugin_AddDevelopmentRoot });
                if (file is null) return;
                using var source = await file.OpenReadAsync();
                using var stream = new MemoryStream();
                await source.CopyToAsync(stream);
                await PluginService.RegisterDevelopmentRootCertificateAsync(stream.ToArray(), file.FileName);
                BuildPPB();
                return;
            }
            if (args.Id.StartsWith("PluginRemoveDevelopmentRoot,", StringComparison.Ordinal))
            {
                await PluginService.RemoveDevelopmentRootCertificateAsync(args.Id.Split(',', 2)[1]);
                BuildPPB();
                return;
            }
            if (args.Id.StartsWith("ExternalRpcRevoke,", StringComparison.Ordinal))
            {
                var eid = Guid.Parse(args.Id.Split(',', 2)[1]);
                if (await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.ExternalRpc_RevokePrompt, Localized._Confirm, Localized._Cancel))
                {
                    ExternalRpcAuthorizationStore.Revoke(ExternalRpcAuthorizationStore.GetPath(Path.Combine(CLIProgram.AppDataPath, "RpcRequest")), eid);
                    Log($"Persistent external RPC client authorization revoked: {eid}.");
                    BuildPPB();
                }
                return;
            }
            if (args.Id == "addButton")
            {
                await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.Plugin_LoadWarn, Localized._OK);
                var result = await FilePicker.Default.PickAsync(new PickOptions
                {
                    FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                    {
                        { DevicePlatform.WinUI, new[] { ".pjfcPlugin", ".bin" } },
                        { DevicePlatform.Android, new[] { "application/octet-stream", "application/x-msdownload", "application/x-dosexec" } },
#if iDevices
                        {DevicePlatform.iOS, new[] {""} },
                        {DevicePlatform.MacCatalyst, new[] {""} }
#endif
                    }),
                });

                if (result != null)
                {
                    Dispatcher.Dispatch(() =>
                    {
                        Content = new VerticalStackLayout
                        {
                            Children =
                            {
                                new ActivityIndicator
                                {
                                    IsRunning = true,
                                },
                                new Label
                                {
                                    Text = Localized.LandingPage_Loading,
                                }
                            },
                            HorizontalOptions = LayoutOptions.Center,
                            VerticalOptions = LayoutOptions.Center
                        };
                    });
                    await PluginService.AddAPlugin(result.FullPath, this);
                    BuildPPB();
                }
                return;
            }

            if (args.Id == "DisablePluginEngine")
            {
                SettingManager.SettingsManager.WriteSetting("DisablePluginEngine", args.Value?.ToString() ?? "false");
                await MainSettingsPage.RebootApp(this);
                return;
            }

            var flags = args.Id.Split(',');

            var flag = flags[0];
            var id = flags[1];

#if ANDROID
            if (flag == "FailedPluginIsolationMode")
            {
                if (args.Value is string selected && GetIsolationModes(id).TryGetValue(selected, out var mode))
                    await SetIsolationModeAsync(currentPage, id, mode);
                BuildPPB();
                return;
            }
#endif

            if (flag == "RemoveFailedPlugin")
            {
                if (PluginService.FailedLoadPlugin.ContainsKey(id))
                {
                    if (!await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.Plugin_SureRemove(id), Localized._Confirm, Localized._Cancel))
                    {
                        return;
                    }

                    PluginService.FailedLoadPlugin.Remove(id);

                    try
                    {
                        PluginService.RemovePlugin(id);
                    }
                    catch
                    {
                    }

                    BuildPPB();
                }
                return;
            }
            if (flag == "EnablePlugin")
            {
                PluginService.EnablePlugin(id);
#if ANDROID
                await RetryAndroidPluginAsync(id);
                if (PluginService.FailedLoadPlugin.TryGetValue(id, out var failure))
                    await DisplayAlertAsync(Localized._Error, failure, Localized._OK);
#else
                var p = PluginService.CreateFromID(id, out var fail);
                if (p != null)
                {
                    PluginManager.LoadFrom(p);
                }
                else
                {
                    await DisplayAlertAsync(Localized._Error, fail, Localized._OK);
                }
#endif
                BuildPPB();
                return;
            }

            if (!PluginManager.LoadedPlugins.TryGetValue(id, out var plugin))
            {
                await DisplayAlertAsync(Localized._Warn, $"plugin {id} not found", Localized._OK);
                return;
            }

            switch (flag)
            {
                case "ViewProvided":
                    {
                        await DisplayAlertAsync(Localized._Info, PluginMetadata.GetWhatProvided(plugin), Localized._OK);


                        break;
                    }

                case "UpdatePlugin":
                    {
                        //todo
                        break;
                    }

                case "OpenDataDir":
                    {
                        await FileSystemService.OpenFolderAsync(Path.Combine(MauiProgram.BasicDataPath, "Plugins", plugin.PluginID));
                        break;
                    }
                case "DisablePlugin":
                    {
#if WINDOWS
                        if (WindowsAppExtensionService.IsLoadedExtension(plugin))
                        {
                            var extension = WindowsAppExtensionService.Plugins.First(c => c.Item.Id == id && c.IsAvailable);
                            await WindowsAppExtensionService.SetEnabledAsync(extension.Key, false);
                        }
                        else
#endif
                        {
                            PluginService.DisablePlugin(plugin.PluginID);
                            PluginManager.UnloadPlugin(plugin.PluginID);
                        }
                        BuildPPB();
                        break;
                    }
                case "GotoHomepage":
                    {
                        if (!string.IsNullOrWhiteSpace(plugin.AuthorUrl)) await Launcher.OpenAsync(plugin.AuthorUrl);
                        break;
                    }

                case "RemovePlugin":
                    {
                        if (await DisplayAlertAsync(Localized._Warn, SettingLocalizedResources.Plugin_SureRemove(plugin.Name), Localized._Confirm, Localized._Cancel))
                        {
                            PluginService.RemovePlugin(plugin.PluginID);
                            PluginManager.UnloadPlugin(plugin.PluginID);
                            await MainSettingsPage.RebootApp(currentPage);
                            //BuildPPB();
                        }
                        break;
                    }
                case "MoreOption":
                    {
                        AdvanceConfigPageViewing = id;
                        await BuildAdvancedConfig(id);
                        break;
                    }


            }

        }
        catch (Exception ex)
        {
            Log(ex, $"Change plugin setting '{args.Id}'", this);
            await DisplayAlertAsync(Localized._Warn, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }
}
