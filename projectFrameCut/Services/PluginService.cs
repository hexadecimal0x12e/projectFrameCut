#if !HEADLESS
using projectFrameCut.ApplicationAPIBase.Plugins;
#endif

using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace projectFrameCut.Services
{
    public static class PluginService
    {
        public const int PluginAPIVersion = IPluginBase.CurrentPluginAPIVersion;
        public const string DisablePluginTrustSetting = PluginPackageSecurityService.DisablePluginTrustSetting;
        public static bool IsPluginTrustDisabled => PluginPackageSecurityService.IsPluginTrustDisabled;
        private const string IsolationOptionsStorageKey = "plugin_isolation_options_key";
        private const string IsolationOptionsFileName = "plugin-isolation-options.dat";
        private static readonly object IsolationOptionsLock = new();

        public static IPluginRevocationSource RevocationSource
        {
            get => PluginPackageSecurityService.RevocationSource;
            set => PluginPackageSecurityService.RevocationSource = value ?? EmptyPluginRevocationSource.Instance;
        }

        public static Task RegisterDevelopmentRootCertificateAsync(byte[] certificateDer, string? label = null) =>
            PluginPackageSecurityService.RegisterDevelopmentRootCertificateAsync(certificateDer, label);

        public static Task RemoveDevelopmentRootCertificateAsync(string fingerprint) =>
            PluginPackageSecurityService.RemoveDevelopmentRootCertificateAsync(fingerprint);

        internal static Task<List<DevelopmentPluginRootRecord>> GetDevelopmentRootCertificatesAsync() =>
            PluginPackageSecurityService.GetDevelopmentRootCertificatesAsync();

        public static Task ForgetPublisherTrustAsync(string publisherId) =>
            PluginPackageSecurityService.ForgetPublisherAsync(publisherId);

        public static async Task<PluginTrustReport> ValidatePackageAsync(
            string pluginPath,
            CancellationToken cancellationToken = default)
        {
            var validationRoot = Path.Combine(
                MauiProgram.CachePath,
                "plugin-validation",
                Guid.NewGuid().ToString("N"));
            try
            {
                await PluginPackageSecurityService.ExtractPackageSafelyAsync(
                    pluginPath,
                    validationRoot,
                    cancellationToken);
                using var verification = await PluginPackageSecurityService.VerifyExtractedPackageAsync(
                    validationRoot,
                    requirePublisherTrust: false,
                    cancellationToken);
                return verification.TrustReport;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(validationRoot))
                    {
                        Directory.Delete(validationRoot, true);
                    }
                }
                catch (Exception ex)
                {
                    Log(ex, $"Failed to clean plugin validation directory: {validationRoot}");
                }
            }
        }

        public static async Task<byte[]> ExportVerifiedAssemblyAsync(
            string pluginID,
            CancellationToken cancellationToken = default)
        {
            var pluginRoot = Path.Combine(MauiProgram.BasicDataPath, "Plugins", pluginID);
            using var verification = await PluginPackageSecurityService.VerifyExtractedPackageAsync(
                pluginRoot,
                requirePublisherTrust: true,
                cancellationToken);
            if (verification.Metadata.BackendKind == PluginBackendKind.External)
                throw new NotSupportedException("External backend plugins do not contain an exportable managed assembly.");
            return [.. verification.AssemblyBytes];
        }

#if !HEADLESS
        public static async Task AddAPlugin(string pluginPath, Page currentPage)
        {
            void CleanupTempPluginDirectory(string tempDir)
            {
                if (string.IsNullOrWhiteSpace(tempDir))
                {
                    return;
                }

                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
                catch (Exception ex)
                {
                    Log(ex, $"Failed to clean temporary plugin directory: {tempDir}");
                }
            }

            PluginPackageVerificationResult? verification = null;
            string failReason = "The plugin package could not be validated.";
            string pluginRoot = string.Empty;
            try
            {
                Directory.CreateDirectory(Path.Combine(MauiProgram.BasicDataPath, "Plugins"));
                pluginRoot = Path.Combine(
                    MauiProgram.BasicDataPath,
                    "Plugins",
                    $"{Path.GetFileNameWithoutExtension(pluginPath)}_{Guid.NewGuid():N}");

                await PluginPackageSecurityService.ExtractPackageSafelyAsync(pluginPath, pluginRoot);
                verification = await PluginPackageSecurityService.VerifyExtractedPackageAsync(
                    pluginRoot,
                    requirePublisherTrust: false);

                var metadata = verification.Metadata;
                var trust = verification.TrustReport;
                var trustDescription = SettingsManager.SettingLocalizedResources.Plugin_AddWarn(metadata.Name) + "\r\r";
                trustDescription += trust.Level == PluginTrustLevel.Bypassed
                    ? SettingsManager.SettingLocalizedResources.Plugin_TrustBypassed
                    : $"Publisher: {trust.PublisherName ?? metadata.Author}\r\n" +
                      $"Publisher ID: {trust.PublisherId}\r\n" +
                      $"Signing certificate: {trust.SigningCertificateFingerprint}\r\n" +
                      $"Certificate chain: valid";
                var confirmed = await currentPage.DisplayAlertAsync(
                    Localized._Warn,
                    trustDescription,
                    Localized._OK,
                    Localized._Cancel);
                if (!confirmed)
                {
                    return;
                }

                if (trust.Level != PluginTrustLevel.Bypassed)
                    await PluginPackageSecurityService.TrustPublisherAsync(trust);

                var destination = Path.Combine(MauiProgram.BasicDataPath, "Plugins", metadata.PluginID);
                if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, true);
                }
                Directory.Move(pluginRoot, destination);
                pluginRoot = string.Empty;

                var itemsPath = Path.Combine(MauiProgram.BasicDataPath, "plugins.json");
                List<PluginItem> items = File.Exists(itemsPath)
                    ? JsonSerializer.Deserialize<List<PluginItem>>(await File.ReadAllTextAsync(itemsPath)) ?? []
                    : [];
                items.RemoveAll(item => !item.IsMsixExtension && item.Id == metadata.PluginID);
                items.Add(new PluginItem
                {
                    Name = metadata.Name,
                    Author = metadata.Author,
                    Description = metadata.Description,
                    Enabled = true,
                    Id = metadata.PluginID,
                    Version = metadata.Version,
                    PackageFormatVersion = metadata.PackageFormatVersion,
                    PublisherId = metadata.PublisherId,
                    SigningCertificateFingerprint = metadata.SigningCertificateFingerprint,
                    IsAppLevelPlugin = metadata.IsAppLevelPlugin,
                    MaximumSupportedIsolationMode = metadata.MaximumSupportedIsolationMode,
                    BackendKind = metadata.BackendKind,
                });
                await File.WriteAllTextAsync(itemsPath, JsonSerializer.Serialize(items));
#if WINDOWS
                await WindowsAppExtensionService.RefreshAsync();
#endif

                var (newInstance, loadFailure) = await CreateFromID(metadata.PluginID);
                if (newInstance is not null)
                {
                    PluginManager.LoadFrom(newInstance);
#if ANDROID
                    FailedLoadPlugin.Remove(metadata.PluginID);
#endif
                }
                else if (!string.IsNullOrWhiteSpace(loadFailure))
                {
#if ANDROID
                    FailedLoadPlugin[metadata.PluginID] = loadFailure;
#endif
                    await currentPage.DisplayAlertAsync(
                        Localized._Error,
                        SettingsManager.SettingLocalizedResources.Plugin_FailLoad_FailedBeacuse(loadFailure),
                        Localized._OK);
                }
            }
#if ANDROID
            catch (Platforms.Android.AndroidWorkerLaunchCanceledException) when (verification is not null)
            {
                FailedLoadPlugin[verification.Metadata.PluginID] = SettingsManager.SettingLocalizedResources.Plugin_AndroidWorker_Waiting;
            }
#endif
            catch (Exception ex)
            {
                Log(ex, "Install certificate-chain plugin");
                failReason = ex.Message;
                await currentPage.DisplayAlertAsync(
                    Localized._Error,
                    SettingsManager.SettingLocalizedResources.Plugin_FailLoad_FailedBeacuse(failReason),
                    Localized._OK);
            }
            finally
            {
                verification?.Dispose();
                CleanupTempPluginDirectory(pluginRoot);
            }
        }

#endif

        public static async Task<Tuple<IPluginBase?, string?>> CreateFromID(string pluginID)
        {
            var result = await CreateFromIDCoreAsync(pluginID);
            return new(result.Plugin, result.FailReason);
        }

        public static IPluginBase? CreateFromID(string pluginID, out string failReason, string? pluginPem = null)
        {
            var result = TaskHelper.SyncWait(
                () => CreateFromIDCoreAsync(pluginID),
                CancellationToken.None);
            failReason = result.FailReason;
            return result.Plugin;
        }

        private static async Task<(IPluginBase? Plugin, string FailReason)> CreateFromIDCoreAsync(string pluginID, PluginIsolationMode? isolationMode = null
#if ANDROID
            , bool skipWorkerLaunch = false
#endif
        )
        {
#if WINDOWS
            var items = ReadPluginItems();
            if (items.Any(c => c.IsMsixExtension && c.Id == pluginID) && items.All(c => c.IsMsixExtension || c.Id != pluginID))
                return await WindowsAppExtensionService.CreateFromIDAsync(pluginID);
#endif
            var pluginRoot = Path.Combine(MauiProgram.BasicDataPath, "Plugins", pluginID);
            if (!Directory.Exists(pluginRoot))
            {
                return (null, "Plugin file not found.");
            }

            if (!IsPluginTrustDisabled && !File.Exists(Path.Combine(pluginRoot, PluginPackageSecurityService.ManifestFileName)))
            {
                return (null, "Legacy plugin packages are no longer supported. Reinstall this plugin using a certificate-chain package with format version 2.");
            }

            try
            {
                using var verification = await PluginPackageSecurityService.VerifyExtractedPackageAsync(
                    pluginRoot,
                    requirePublisherTrust: true);

#if HEADLESS
                if (verification.Metadata.IsAppLevelPlugin == true)
                    return (null, "Application-level plugins are not supported by the headless client.");
#endif
                if (verification.Metadata.BackendKind == PluginBackendKind.External)
                {
                    Dictionary<string, string> configuration = [];
                    var optionPath = Path.Combine(pluginRoot, "option.json");
                    if (File.Exists(optionPath))
                    {
                        try { configuration = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(optionPath)) ?? []; }
                        catch (Exception ex) { Log(ex, $"Failed to load plugin configuration from {optionPath}"); }
                    }
                    var external = await PluginIsolationFactory.CreateExternalAsync(verification.Metadata, pluginRoot, configuration,
                        manifest: verification.Manifest
#if ANDROID
                        , skipWorkerLaunch: skipWorkerLaunch
#endif
                    );
                    return (external, string.Empty);
                }

                string? loadFailReason = null;
                ResolveEventHandler resolver = (s, e) =>
                {
                    var name = new AssemblyName(e.Name).Name;
                    var assembly = TryResolveAssembly(name, [pluginRoot, AppContext.BaseDirectory], false);
                    if (assembly is null)
                    {
                        loadFailReason = $"Dependency assembly '{name}' not found.";
                    }
                    return assembly;
                };

                AppDomain.CurrentDomain.AssemblyResolve += resolver;
                IPluginBase? plugin;
                var workingDirectory = Environment.CurrentDirectory;
                try
                {
                    Environment.CurrentDirectory = pluginRoot;
                    plugin = CreateIPluginFromAsb(Assembly.Load(verification.AssemblyBytes), pluginRoot);
                }
                finally
                {
                    Environment.CurrentDirectory = workingDirectory;
                    AppDomain.CurrentDomain.AssemblyResolve -= resolver;
                }

                if (plugin is null)
                {
                    return (null, "The type 'PluginLoader' was not found in the plugin assembly.");
                }

                if (!string.Equals(plugin.PluginID, verification.Metadata.PluginID, StringComparison.Ordinal))
                {
                    return (null, "The plugin assembly id does not match the signed package metadata.");
                }

#if !HEADLESS
                if (verification.Metadata.IsAppLevelPlugin is bool isAppLevelPlugin &&
                    isAppLevelPlugin != (plugin is IApplicationPluginBase))
                {
                    return (null, "The plugin application-level declaration does not match the signed package metadata.");
                }

                if (plugin is IApplicationPluginBase applicationPlugin &&
                    applicationPlugin.AppLevelPluginAPIVersion != IApplicationPluginBase.CurrentAppLevelPluginAPIVersion)
                {
                    return (null, "The plugin application API version is not compatible with this application version.");
                }

#endif

                var optionFilePath = Path.Combine(pluginRoot, "option.json");
                if (File.Exists(optionFilePath))
                {
                    try
                    {
                        var savedConfiguration = JsonSerializer.Deserialize<Dictionary<string, string>>(
                            await File.ReadAllTextAsync(optionFilePath)) ?? [];
                        foreach (var item in savedConfiguration)
                        {
                            if (plugin.Configuration.ContainsKey(item.Key))
                            {
                                plugin.Configuration[item.Key] = item.Value;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log(ex, $"Failed to load plugin configuration from {optionFilePath}");
                    }
                }

                if (!plugin.OnLoaded(out var onLoadedFailure))
                {
                    return (null, onLoadedFailure);
                }

                var requestedIsolationMode = isolationMode ?? GetConfiguredIsolationMode(pluginID);
                var isolationModeToUse = ConstrainIsolationMode(
                    requestedIsolationMode,
                    verification.Metadata.MaximumSupportedIsolationMode);
                if (isolationModeToUse != requestedIsolationMode)
                {
                    Log($"Plugin '{pluginID}' requested {requestedIsolationMode} isolation, using supported mode {isolationModeToUse}.");
                }

                try
                {
                    return (await PluginIsolationFactory.CreateAsync(plugin, verification, pluginRoot, isolationModeToUse
#if ANDROID
                        , skipWorkerLaunch: skipWorkerLaunch
#endif
                    ), string.Empty);
                }
                catch
                {
                    try { plugin.OnClosing(); }
                    catch (Exception ex) { Log(ex, $"close plugin '{pluginID}' after isolation startup failed"); }
                    throw;
                }
            }
#if ANDROID
            catch (Platforms.Android.AndroidWorkerLaunchCanceledException) { throw; }
#endif
            catch (Exception ex)
            {
                Log(ex, $"Load certificate-chain plugin: {pluginID}");
                return (null, ex.Message);
            }
        }

        private static Assembly? TryResolveAssembly(string name, string[] paths, bool keepInMemory)
        {
            Log($"Try loading assembly {name}...");
            foreach (var item in paths)
            {
                var p = Path.Combine(item, name + ".dll");
                if (!File.Exists(p)) continue;
                Log($"Found assembly {name} in {p}.");
                if (keepInMemory)
                {
                    var fs = File.OpenRead(p);
                    var buf = new byte[fs.Length];
                    fs.ReadExactly(buf);
                    fs.Dispose();
                    return Assembly.Load(buf);
                }
                else
                {
                    return Assembly.LoadFile(p);
                }

            }
            Log($"Assembly {name} not found.");
            return null;
        }

        public static IPluginBase? CreateIPluginFromAsb(Assembly asb, string workingPath) =>
            CreateIPluginFromAsb(asb, workingPath, null);

        internal static IPluginBase? CreateIPluginFromAsb(Assembly asb, string workingPath, string? locale)
        {
            try
            {
                var ldr = asb.GetTypes().FirstOrDefault(t => t.Name == "PluginLoader");
                if (ldr is null)
                {
                    throw new EntryPointNotFoundException($"No suitable PluginLoader class found. Do you forget to add it?");
                }
                var ver = ldr.GetMethod("get_PluginAPIVersion", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                if (ver is int apiVer)
                {
                    if (apiVer != PluginAPIVersion)
                    {
                        Log($"Plugin has a mismatch PluginAPIVersion. Excepted {PluginAPIVersion}, got {apiVer}.", "error");
                        string? localizedFailReason = null;
                        try
                        {
                            localizedFailReason = SettingsManager.SettingLocalizedResources.Plugin_VersionMismatch;
                        }
                        catch { }
                        var failReason = localizedFailReason ?? "plugin may be not up-to-date with the base API inside projectFrameCut. Try upgrade it.";
                        throw new NotSupportedException(failReason);
                    }
                }
                else
                {
                    Log($"Plugin has no version defined in LoaderClass.", "error");

                    string? localizedFailReason = null;
                    try
                    {
                        localizedFailReason = SettingsManager.SettingLocalizedResources.Plugin_VersionMismatch;
                    }
                    catch { }
                    var failReason = localizedFailReason ?? "plugin may be not up-to-date with the base API inside projectFrameCut. Try upgrade it.";
                    throw new NotSupportedException(failReason);
                }



                var ldrMethod = ldr.GetMethod("CreateInstance");
                var pluginObj = ldrMethod?.Invoke(null, [locale ?? Localized._LocaleId_, workingPath]);
                if (pluginObj is IPluginBase plugin)
                {
                    if (plugin.PluginAPIVersion != PluginAPIVersion)
                    {
                        Log($"Plugin {plugin.Name} has a mismatch PluginAPIVersion. Excepted {PluginAPIVersion}, got {plugin.PluginAPIVersion}.", "error");
                        string? localizedFailReason = null;
                        try
                        {
                            localizedFailReason = SettingsManager.SettingLocalizedResources.Plugin_VersionMismatch;
                        }
                        catch { }
                        var failReason = localizedFailReason ?? "plugin may be not up-to-date with the base API inside projectFrameCut. Try upgrade it.";
                        throw new NotSupportedException(failReason);
                    }

                    return plugin;
                }
                return null;
            }
            catch (Exception ex)
            {
                Log(ex, "Load userplugin", asb);
                throw;

            }
        }

        public static Dictionary<string, string> FailedLoadPlugin = new();

        private static void CleanupOrphanPluginPayloads(IEnumerable<PluginItem> items, IEnumerable<IPluginBase> internalPlugins)
        {
            var pluginsRoot = Path.Combine(MauiProgram.BasicDataPath, "Plugins");
            if (!Directory.Exists(pluginsRoot)) return;

            var pluginIds = items
                .Select(item => item.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            pluginIds.UnionWith(internalPlugins.Select(plugin => plugin.PluginID));
            pluginIds.Add("__Cache__");

            foreach (var path in Directory.EnumerateFileSystemEntries(pluginsRoot))
            {
                if (Directory.Exists(path)
                    && pluginIds.Contains(Path.GetFileName(path)))
                {
                    continue;
                }

                try
                {
                    if (Directory.Exists(path))
                    {
                        Directory.Delete(path, true);
                    }
                    else
                    {
                        File.Delete(path);
                    }
                    Log($"Removed orphaned plugin payload: {path}");
                }
                catch (Exception ex)
                {
                    Log(ex, $"Failed to remove orphaned plugin payload: {path}");
                }
            }
        }

        internal static void LoadRenderPlugins()
        {
#if HEADLESS
            if (AppContext.TryGetSwitch("projectFrameCut.AndroidBuiltInWorker", out var builtIn) && builtIn) return;
#endif
#if WINDOWS
            TaskHelper.SyncWait(() => WindowsAppExtensionService.RefreshAsync(persist: false), CancellationToken.None);
#endif
            if (SettingsManager.IsBoolSettingTrue("DisablePluginEngine")
                || Environment.GetCommandLineArgs().Contains("--disablePlugins")
                || File.Exists(Path.Combine(MauiProgram.BasicDataPath, "noplugin.flag"))) return;
            var items = ReadPluginItems();
            foreach (var item in items.Where(p => !p.IsMsixExtension && p.Enabled && !p.ShouldRemove && !PluginManager.LoadedPlugins.ContainsKey(p.Id)))
            {
                try
                {
                    var result = TaskHelper.SyncWait(() => CreateFromIDCoreAsync(item.Id), CancellationToken.None);
                    if (result.Plugin is { } plugin)
                    {
                        PluginManager.LoadFrom(plugin);
                    }
                    else
                    {
                        FailedLoadPlugin[item.Id] = result.FailReason;
                        Log($"Failed to load render plugin '{item.Id}': {result.FailReason}", "warning");
                    }
                }
                catch (Exception ex)
                {
                    FailedLoadPlugin[item.Id] = ex.Message;
                    Log(ex, $"load render plugin '{item.Id}'");
                }
            }
#if WINDOWS
            foreach (var plugin in WindowsAppExtensionService.LoadEnabledPlugins())
                PluginManager.LoadFrom(plugin);
#endif
        }

        public static List<IPluginBase> LoadUserPlugins(Func<string, string>? legacyPemGetter = null, IEnumerable<IPluginBase>? internalPlugins = null)
        {
#if WINDOWS
            TaskHelper.SyncWait(() => WindowsAppExtensionService.RefreshAsync(internalPlugins), CancellationToken.None);
#endif
            List<IPluginBase> plugins = new();
            var itemsPath = Path.Combine(MauiProgram.BasicDataPath, "plugins.json");
            var items = File.Exists(itemsPath)
                ? JsonSerializer.Deserialize<List<PluginItem>>(File.ReadAllText(itemsPath)) ?? new()
                : [];
            CleanupOrphanPluginPayloads(items, internalPlugins ?? PluginManager.LoadedPlugins.Values);
            if (!File.Exists(itemsPath)) return plugins;
            bool someRemoved = false;
            foreach (var item in items.Where(c => !c.IsMsixExtension && c.ShouldRemove))
            {
                someRemoved = true;
                try
                {
                    Log($"Removing marked plugin: {item.Id}");
                    var pluginRoot = Path.Combine(MauiProgram.BasicDataPath, "Plugins", item.Id);
                    if (Directory.Exists(pluginRoot))
                    {
                        Directory.Delete(pluginRoot, true);
                    }
                }
                catch { } //ok because of assemblies may be locked
            }

            if (someRemoved)
            {
                items = items.RemoveRange(items.Where(c => !c.IsMsixExtension && c.ShouldRemove)).ToList();
                File.WriteAllText(Path.Combine(MauiProgram.BasicDataPath, "plugins.json"), JsonSerializer.Serialize(items));
            }

#if ANDROID
            bool skipWorkerLaunch = false;
#endif
            foreach (var item in items.Where(c => !c.IsMsixExtension && c.Enabled))
            {
                try
                {
#if WINDOWS
                    if (Helper.HelperProgram.SplashShowing)
                    {
                        Helper.HelperProgram.UpdatePluginLoadingStat(item.Name ?? item.Id);
                    }
#endif
                    Log($"Loading userPlugin: {item.Id}");
                    var result = TaskHelper.SyncWait(
                        () => CreateFromIDCoreAsync(item.Id, GetConfiguredIsolationMode(item.Id)
#if ANDROID
                            , skipWorkerLaunch
#endif
                        ),
                        CancellationToken.None);
                    var p = result.Plugin;
                    var fail = result.FailReason;
                    if (p is not null)
                    {
#if !HEADLESS
                        if (p is IApplicationPluginBase b) b.OnApplicationPluginLoaded();
#endif
                        plugins.Add(p);
                    }
                    else
                    {
                        Log($"Failed to load user plugin {item.Id}: {fail}");
                        if (!FailedLoadPlugin.TryAdd(item.Id, fail))
                        {
                            Log($"The plugin {item.Id} has been added many times.");
                        }
                    }
                }
#if ANDROID
                catch (Platforms.Android.AndroidWorkerLaunchCanceledException)
                {
                    skipWorkerLaunch = true;
                    FailedLoadPlugin[item.Id] = SettingsManager.SettingLocalizedResources.Plugin_AndroidWorker_Waiting;
                }
#endif
                catch (Exception ex)
                {
                    Log(ex, $"load user plugin: {item.Id}");
                    var msg = $"An unhandled {ex.GetType().Name} exception occurs when trying to load plugin.\r\n({ex.Message})";
                    if (!FailedLoadPlugin.TryAdd(item.Id, msg))
                    {
                        Log($"The plugin {item.Id} has been added many times.");
                    }

                }

            }



#if WINDOWS
            plugins.AddRange(WindowsAppExtensionService.LoadEnabledPlugins());
#endif
            return plugins;
        }

        public static void RemovePlugin(string pluginID)
        {
            var items = JsonSerializer.Deserialize<List<PluginItem>>(File.ReadAllText(Path.Combine(MauiProgram.BasicDataPath, "plugins.json"))) ?? new();
            var item = items.FirstOrDefault(i => !i.IsMsixExtension && i.Id == pluginID)
                ?? throw new InvalidOperationException("Only manually installed plugins can be removed here.");
            item.ShouldRemove = true;
            File.WriteAllText(Path.Combine(MauiProgram.BasicDataPath, "Plugins.json"), JsonSerializer.Serialize(items));
            var pluginRoot = Path.Combine(MauiProgram.BasicDataPath, "Plugins", pluginID);
            if (PluginManager.LoadedPlugins.TryGetValue(pluginID, out var instance))
            {
                instance.OnClosing();
            }

            try
            {
                if (Directory.Exists(pluginRoot))
                {
                    Directory.Delete(pluginRoot, true);
                }
            }
            catch { } //ok because of assemblies may be locked

        }


        public static List<PluginItem> GetDisabledPlugins()
        {
            if (!File.Exists(Path.Combine(MauiProgram.BasicDataPath, "plugins.json"))) return new();
            var items = JsonSerializer.Deserialize<List<PluginItem>>(File.ReadAllText(Path.Combine(MauiProgram.BasicDataPath, "plugins.json"))) ?? new();
            return items.Where(c => !c.IsMsixExtension && !c.Enabled).ToList();
        }

        public static bool TryGetPluginItem(string pluginID, out PluginItem? plugin)
        {
            plugin = ReadPluginItems().OrderBy(c => c.IsMsixExtension).FirstOrDefault(c => c.Id == pluginID);
            return plugin is not null;
        }

        public static PluginIsolationMode GetConfiguredIsolationMode(string pluginID)
        {
            if (!TryGetPluginItem(pluginID, out var plugin))
            {
                return GetDefaultIsolationMode();
            }

#if ANDROID
            if (plugin!.BackendKind == PluginBackendKind.External) return PluginIsolationMode.ProcessIsolation;
#endif
            var modes = ReadIsolationModes();
            return ConstrainIsolationMode(modes.TryGetValue(pluginID, out var mode)
                ? NormalizeIsolationMode(mode)
                : GetDefaultIsolationMode(), plugin!.MaximumSupportedIsolationMode);
        }

        public static void SetPluginIsolationMode(string pluginID, PluginIsolationMode mode)
        {
            var items = ReadPluginItems();
            if (items.All(c => c.Id != pluginID))
            {
                throw new KeyNotFoundException($"Plugin '{pluginID}' is not installed.");
            }

            var item = items.First(c => c.Id == pluginID);
            var normalizedMode = NormalizeIsolationMode(mode);
            if (ConstrainIsolationMode(normalizedMode, item.MaximumSupportedIsolationMode) != normalizedMode)
            {
                throw new NotSupportedException($"Plugin '{pluginID}' does not support {normalizedMode} isolation.");
            }
            var modes = ReadIsolationModes();
            modes[pluginID] = normalizedMode;
            WriteIsolationModes(modes);
            Log($"Plugin '{pluginID}' isolation mode changed to {normalizedMode}.");
        }

        public static PluginIsolationMode GetDefaultIsolationMode() =>
#if HEADLESS
            PluginIsolationMode.ProcessIsolation;
#else
            OperatingSystem.IsWindows() ? PluginIsolationMode.Containerized : PluginIsolationMode.None;
#endif

        internal static bool IsProcessIsolationSupported =>
#if ANDROID
            Platforms.Android.AndroidPluginWorkerHost.IsSupported;
#elif HEADLESS
            AndroidShellProjectRuntime.PluginHost is { IsConnected: true } || DesktopPluginIsolationPlatform.IsSupported;
#else
            DesktopPluginIsolationPlatform.IsSupported;
#endif

        public static PluginIsolationMode NormalizeIsolationMode(PluginIsolationMode mode)
        {
            if (!Enum.IsDefined(mode)) return GetDefaultIsolationMode();
#if HEADLESS
            if (mode == PluginIsolationMode.Containerized)
                throw new PlatformNotSupportedException("AppContainer plugin isolation is unavailable in the headless client.");
#else
            if (mode == PluginIsolationMode.Containerized && !OperatingSystem.IsWindows()) return PluginIsolationMode.None;
#endif
            if (mode == PluginIsolationMode.ProcessIsolation && !IsProcessIsolationSupported) return PluginIsolationMode.None;
            return mode;
        }

        public static PluginIsolationMode ConstrainIsolationMode(PluginIsolationMode mode, PluginIsolationMode maximumSupportedMode)
        {
            if (!Enum.IsDefined(maximumSupportedMode)) maximumSupportedMode = PluginIsolationMode.Containerized;
            var normalizedMode = NormalizeIsolationMode(mode);
            return (int)normalizedMode < (int)maximumSupportedMode
                ? NormalizeIsolationMode(maximumSupportedMode)
                : normalizedMode;
        }

        public static bool SupportsIsolationMode(PluginIsolationMode mode, PluginIsolationMode maximumSupportedMode) =>
            Enum.IsDefined(mode) && Enum.IsDefined(maximumSupportedMode) && (int)mode >= (int)maximumSupportedMode;

        internal static List<PluginItem> ReadPluginItems()
        {
            var path = Path.Combine(MauiProgram.BasicDataPath, "plugins.json");
            if (!File.Exists(path)) return [];

            var json = File.ReadAllText(path);
            var items = JsonSerializer.Deserialize<List<PluginItem>>(json) ?? [];
#if !HEADLESS
            MigrateLegacyIsolationModes(json, path, items);
#endif
            return items;
        }

        private static Dictionary<string, PluginIsolationMode> ReadIsolationModes()
        {
#if HEADLESS
            return [];
#else
            lock (IsolationOptionsLock)
            {
                try
                {
                    var path = GetIsolationOptionsPath();
                    if (!File.Exists(path)) return [];

                    var keyText = TaskHelper.SyncWait(
                        () => SecureStorage.Default.GetAsync(IsolationOptionsStorageKey),
                        CancellationToken.None);
                    if (string.IsNullOrWhiteSpace(keyText)) return [];

                    var plaintext = FileCryptoService.Decrypt(
                        Convert.FromBase64String(keyText),
                        File.ReadAllBytes(path));
                    return JsonSerializer.Deserialize<Dictionary<string, PluginIsolationMode>>(plaintext) ?? [];
                }
                catch (Exception ex)
                {
                    Log(ex, "Read encrypted plugin isolation options");
                    return [];
                }
            }
#endif
        }

        private static void WriteIsolationModes(Dictionary<string, PluginIsolationMode> modes)
        {
#if HEADLESS
            throw new PlatformNotSupportedException("The headless client cannot persist encrypted plugin isolation settings.");
#else
            lock (IsolationOptionsLock)
            {
                var keyText = TaskHelper.SyncWait(
                    () => SecureStorage.Default.GetAsync(IsolationOptionsStorageKey),
                    CancellationToken.None);
                if (string.IsNullOrWhiteSpace(keyText))
                {
                    keyText = FileCryptoService.GenerateBase64Key();
                    _ = TaskHelper.SyncWait(
                        async () => { await SecureStorage.Default.SetAsync(IsolationOptionsStorageKey, keyText); return 1; },
                        cancellationToken: CancellationToken.None);
                }

                var path = GetIsolationOptionsPath();
                var tempPath = path + ".tmp";
                var encrypted = FileCryptoService.Encrypt(
                    Convert.FromBase64String(keyText),
                    JsonSerializer.SerializeToUtf8Bytes(modes));
                File.WriteAllBytes(tempPath, encrypted);
                File.Move(tempPath, path, true);
            }
#endif
        }

        private static void MigrateLegacyIsolationModes(string json, string pluginItemsPath, List<PluginItem> items)
        {
            try
            {
                if (File.Exists(GetIsolationOptionsPath())) return;

                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Array) return;

                var modes = ReadIsolationModes();
                var changed = false;
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    var id = item.TryGetProperty(nameof(PluginItem.Id), out var idElement)
                        ? idElement.GetString()
                        : null;
                    if (!item.TryGetProperty(nameof(PluginItem.IsolationMode), out var modeElement) ||
                        string.IsNullOrWhiteSpace(id) ||
                        !modeElement.TryGetInt32(out var modeValue) ||
                        !Enum.IsDefined((PluginIsolationMode)modeValue) ||
                        modes.ContainsKey(id!))
                    {
                        continue;
                    }

                    modes[id!] = (PluginIsolationMode)modeValue;
                    changed = true;
                }

                if (changed)
                {
                    WriteIsolationModes(modes);
                    File.WriteAllText(pluginItemsPath, JsonSerializer.Serialize(items));
                }
            }
            catch (Exception ex)
            {
                Log(ex, "Migrate legacy plugin isolation options");
            }
        }

        private static string GetIsolationOptionsPath() =>
            Path.Combine(MauiProgram.BasicDataPath, IsolationOptionsFileName);

        internal static string? TryGetPluginPackageRoot(string pluginId)
        {
            if (string.IsNullOrWhiteSpace(pluginId)) return null;
            var localRoot = Path.Combine(MauiProgram.BasicDataPath, "Plugins", pluginId);
            if (Directory.Exists(localRoot)) return localRoot;
#if WINDOWS
            var extensionRoot = WindowsAppExtensionService.GetLoadedPluginRoot(pluginId);
            if (!string.IsNullOrWhiteSpace(extensionRoot) && Directory.Exists(extensionRoot)) return extensionRoot;
#endif
            return null;
        }

        public static void EnablePlugin(string pluginID)
        {
            var path = Path.Combine(MauiProgram.BasicDataPath, "plugins.json");
            if (!File.Exists(path)) return;
            var items = JsonSerializer.Deserialize<List<PluginItem>>(File.ReadAllText(path)) ?? new();
            var item = items.FirstOrDefault(c => !c.IsMsixExtension && c.Id == pluginID);
            if (item != null)
            {
                item.Enabled = true;
                File.WriteAllText(path, JsonSerializer.Serialize(items));
            }
        }

        public static void DisablePlugin(string pluginID)
        {
            var path = Path.Combine(MauiProgram.BasicDataPath, "plugins.json");
            if (!File.Exists(path)) return;
            var items = JsonSerializer.Deserialize<List<PluginItem>>(File.ReadAllText(path)) ?? new();
            var item = items.FirstOrDefault(c => !c.IsMsixExtension && c.Id == pluginID);
            if (item != null)
            {
                item.Enabled = false;
                File.WriteAllText(path, JsonSerializer.Serialize(items));
                try
                {
                    PluginManager.Unload(pluginID);
                }
                catch { }
            }
        }


        public class PluginItem
        {
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? MsixPackageFamilyName { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? MsixExtensionId { get; set; }
            [JsonIgnore]
            public bool IsMsixExtension => MsixPackageFamilyName is not null || MsixExtensionId is not null;
            public string Id { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Author { get; set; } = string.Empty;
            public string Description { get; set; } = string.Empty;
            public Version Version { get; set; } = new(0, 0);
            public int PackageFormatVersion { get; set; }
            public string PublisherId { get; set; } = string.Empty;
            public string SigningCertificateFingerprint { get; set; } = string.Empty;
            public bool? IsAppLevelPlugin { get; set; }
            public PluginIsolationMode MaximumSupportedIsolationMode { get; set; } = PluginIsolationMode.Containerized;
            public PluginBackendKind BackendKind { get; set; } = PluginBackendKind.ManagedAssembly;
            public bool Enabled { get; set; }
            public bool ShouldRemove { get; set; } = false;
            [JsonIgnore]
            public PluginIsolationMode? IsolationMode { get; set; }
        }
    }


}
