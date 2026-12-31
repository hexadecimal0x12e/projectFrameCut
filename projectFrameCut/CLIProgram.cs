using projectFrameCut.Editing;
using projectFrameCut.Rpc;
using FFmpeg.AutoGen;
using LocalizedResources;
#if !HEADLESS
using projectFrameCut.ApplicationAPIBase.Plugins;
#endif

using projectFrameCut.DraftStuff;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
#if HEADLESS
using projectFrameCut.Render.PluginIsolation;
#endif
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.HwAccelEngine;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.Diagnostics;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using static projectFrameCut.Shared.Logger;
using System.Data;




#if WINDOWS || (HEADLESS && !ANDROID_WORKER)
using projectFrameCut.Render.WindowsRender;
using ILGPU;
#if WINDOWS
using System.Security.Principal;
#endif

#elif ANDROID

#elif iDevices

#elif LINUX
using ILGPU;

#endif


namespace projectFrameCut
{
    /// <summary>
    /// Entry point for commands exposed by pjfc.
    /// Keep the option descriptions in this file in sync with Program and HomePage.
    /// </summary>
    public static class CLIProgram
    {
        #region init
        private const int SuccessExitCode = 0;
        private const int InvalidCommandExitCode = 2;
        public static string AppDataPath =>
#if WINDOWS
            WinUI.App.IsPackaged() ? Windows.Storage.ApplicationData.Current.LocalFolder.Path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hexadecimal0x12e", "hexadecimal0x12e.projectFrameCut");
#elif LINUX
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".projectFrameCut", "AppData");
#elif MACOS
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "Library", "Application Support", "projectFrameCut");
#else
            MauiProgram.BasicDataPath;
#endif

        public static string AppCachePath => MauiProgram.CachePath;

        public static int CLIMain(string[] args)
        {
            FFmpeg.AutoGen.DynamicallyLoadedBindings.EnableAutoInitialization = false; //avoid ready check exploding FFmpeg.AutoGen library before we set the root path

            args ??= Array.Empty<string>();
#if WINDOWS
            var processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
            if (args.Length == 0 && processName.Equals("pjfc-daemon-worker", StringComparison.OrdinalIgnoreCase))
                args = ["daemon"];
#endif

            if (args.Contains("--logDiagnostic"))
            {
                Log($"Command line args: {Environment.NewLine}{string.Join(Environment.NewLine, args.Select(c => c.Split('=', 2)[0].EndsWith("token", StringComparison.OrdinalIgnoreCase) ? $"- {c.Split('=', 2)[0]}=<redacted>" : $"- {c}"))}");
            }

            if (args.Length == 0 || IsHelpOption(args[0]))
            {
                if (args.Length > 1)
                {
                    return WriteCommandHelp(args[1]);
                }

                WriteGeneralHelp();
                return SuccessExitCode;
            }

#if ANDROID
            try
            {
                MyLoggerExtensions.OnLog += [DebuggerNonUserCode()] (msg, level) =>
                {
                    switch (level.ToLower())
                    {
                        case "info":
                            Android.Util.Log.Info("projectFrameCut", msg);
                            break;
                        case "warning":
                        case "warn":
                            Android.Util.Log.Warn("projectFrameCut", msg);
                            break;
                        case "error":
                            Android.Util.Log.Error("projectFrameCut", msg);
                            break;
                        case "critical":
                            Android.Util.Log.Wtf("projectFrameCut", msg);
                            break;
                        default:
                            Android.Util.Log.Info($"projectFrameCut/{level}", msg);
                            break;
                    }
                };
            }
            catch { }
#endif

            if (args.FirstOrDefault(c => c.StartsWith("--ffmpegRoot=")) is string ffPath)
            {
                var ffmpegRoot = ffPath.Substring("--ffmpegRoot=".Length);
                if (!string.IsNullOrWhiteSpace(ffmpegRoot) && Directory.Exists(ffmpegRoot))
                {
                    FFmpeg.AutoGen.ffmpeg.RootPath = ffmpegRoot;
                    Log($"FFmpeg library root path: {ffmpeg.RootPath}");
                    FFmpeg.AutoGen.DynamicallyLoadedBindings.EnableAutoInitialization = false;
                    FFmpeg.AutoGen.DynamicallyLoadedBindings.ThrowErrorIfFunctionNotFound = true;

                    try
                    {
                        FFmpeg.AutoGen.DynamicallyLoadedBindings.Initialize(true, true);
                        FFmpegHelper.SetupFFmpegLogging();
                        Log($"internal FFmpeg library: version {ffmpeg.av_version_info()}");
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Failed to initialize FFmpeg from '{ffmpegRoot}': {ex.GetBaseException().Message}");
                        return 1;
                    }
                }
            }

            InitializeCliLocalization(args);
#if !HEADLESS
            // AppContainer workers use explicit session/plugin roots and cannot access the GUI's ApplicationData.
            if (!args.Contains("--appContainer")) InitializeCliRuntimeEnvironment(args);
#endif

            switch (args[0].ToLowerInvariant())
            {
                case "headless":
                case "server":
                    StartLog(args[0].ToLowerInvariant());
                    return RunBackend(args.Skip(1).ToArray(), args[0].ToLowerInvariant() == "server");
                case "editing_server":
                    return RunEditingServer(args.Skip(1).ToArray());
                case "rpc_server":
                    StartLog(args[0].ToLowerInvariant());
                    return RunRpcServer(args.Skip(1).ToArray());
                case "rpc_request":
                    return RunRpcRequestAsync(args.Skip(1).ToArray()).GetAwaiter().GetResult();
                case "render":
                    StartLog(args[0].ToLowerInvariant());
                    return RunRender(args.Skip(1).ToArray());
                case "managed_render_server":
                    return projectFrameCutServer.RunRendererAsync(args[1..]).GetAwaiter().GetResult();
                case "daemon":
#if WINDOWS || LINUX
                    StartLog("daemon", MauiProgram.BasicDataPath);
                    return RunDaemon(args.Skip(1).ToArray());
#else
                    Console.Error.WriteLine("The local daemon is only available on Windows and Linux.");
                    return InvalidCommandExitCode;
#endif
#if HEADLESS
                case "external_plugin_backend":
                    return RunExternalPluginBackend(args[1..]);
#endif
                case "plugin_worker":
#if HEADLESS
                    if (GetOption(args, "instancePackageName", required: false)?.StartsWith(ExternalPluginBackendPlatform.InstanceNamePrefix, StringComparison.Ordinal) == true)
                        return RunExternalPluginBackend(args[1..]);
#endif
                    return RunPluginWorker(args.Skip(1).ToArray());
                case "external_source_worker":
                    return RunPluginWorker(args.Skip(1).ToArray(), externalSource: true);
                case "plugin_network_policy":
                    return RunPluginNetworkPolicy(args.Skip(1).ToArray());
                case "repair_public_resource_access":
                    return RunPublicResourceAccessRepair();
                case "user_data_root":
                    {
                        using Stream output = Console.OpenStandardError();
                        output.Write(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(ResolveDataRoot(null)) + Environment.NewLine));
                        output.Flush();
                        return SuccessExitCode;
                    }
                case "app_data_root":
                    {
                        using Stream output = Console.OpenStandardError();
                        output.Write(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(MauiProgram.BasicDataPath) + Environment.NewLine));
                        output.Flush();
                        return SuccessExitCode;
                    }
                case "daemon_path":
                    {
                        using Stream output = Console.OpenStandardError();
                        var path = CliProcessLauncher.GetExecutableCandidates("daemon").FirstOrDefault(File.Exists) ?? Environment.ProcessPath ?? "";
                        output.Write(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path) + Environment.NewLine));
                        output.Flush();
                        return SuccessExitCode;
                    }
#if WINDOWS
                case "daemon_aumid":
                    {
                        using Stream output = Console.OpenStandardError();
                        var aumid = WinUI.App.IsPackaged() ? $"{WinUI.App.GetPackageFamilyName()}!Daemon" : "";
                        output.Write(System.Text.Encoding.UTF8.GetBytes(aumid + Environment.NewLine));
                        output.Flush();
                        return SuccessExitCode;
                    }
#endif
                case "mcp":
                    Console.Error.WriteLine("MCP was no longer supported. Use PowerShell integration instead.");
                    return -1;
                case "about":
                    WriteAbout();
                    return 0;
            }

            Console.Error.WriteLine($"Unknown command: {args[0]}");
            Console.Error.WriteLine("Run 'pjfc help' to see the available commands.");
            return InvalidCommandExitCode;
        }

        internal static void StartLog(string mode, string? root = null)
        {
            try
            {
                if (Environment.GetEnvironmentVariables().Contains("PJFC_NO_LOG") || Environment.GetCommandLineArgs().Contains("--noLog"))
                {
                    return;
                }
                var logPath = Path.Combine(root ?? AppDataPath, "logging", $"log-{mode}-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.log");
                var logDir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrWhiteSpace(logDir) && !Directory.Exists(logDir))
                {
                    Directory.CreateDirectory(logDir);
                }
                var logWriter = new StreamWriter(logPath, append: true)
                {
                    AutoFlush = true
                };
                MyLoggerExtensions.OnLog += (m, l) =>
                {
                    try
                    {
                        logWriter.WriteLine($"[{DateTime.Now:T} @ {l}] {m}");
                    }
                    catch { }
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to start logging: {ex.Message}");
            }
        }

        private static int WriteCommandHelp(string command)
        {
            if (command.Equals("user_data_root", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Usage: pjfc user_data_root [--quiet]\nReturns the resolved projectFrameCut user data root.");
                return SuccessExitCode;
            }

            if (command.Equals("app_data_root", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Usage: pjfc app_data_root [--quiet]\nReturns the resolved projectFrameCut application data root.");
                return SuccessExitCode;
            }
#if WINDOWS || LINUX
            if (command.Equals("daemon", StringComparison.OrdinalIgnoreCase))
            {
                WriteDaemonHelp();
                return SuccessExitCode;
            }
#endif
            if (command.Equals("daemon_path", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Usage: pjfc daemon_path [--quiet]\nReturns the path to the local daemon apphost.");
                return SuccessExitCode;
            }

            if (command.Equals("plugin_network_policy", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Usage: pjfc plugin_network_policy --target=loopback --enabled=true|false --packageFamilyName=<PFN>\nConfigures the isolated-plugin loopback exemption. Windows administrator privileges are required.");
                return SuccessExitCode;
            }

            if (command.Equals("repair_public_resource_access", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Usage: pjfc repair_public_resource_access\nRepairs read and execute permissions for the current MSIX package's Public directory. Windows administrator privileges are required.");
                return SuccessExitCode;
            }

            if (command.Equals("rpc_request", StringComparison.OrdinalIgnoreCase))
            {
                WriteRpcRequestHelp();
                return SuccessExitCode;
            }

            if (command.Equals("headless", StringComparison.OrdinalIgnoreCase))
            {
                WriteBackendHelp();
                return SuccessExitCode;
            }

            if (command.Equals("server", StringComparison.OrdinalIgnoreCase))
            {
                WriteProjectServerHelp();
                return SuccessExitCode;
            }
#if HEADLESS
            if (command.Equals("external_plugin_backend", StringComparison.OrdinalIgnoreCase))
            {
                WriteExternalPluginBackendHelp();
                return SuccessExitCode;
            }
#endif

            if (command.Equals("gui", StringComparison.OrdinalIgnoreCase))
            {
                WriteGuiHelp();
                return SuccessExitCode;
            }

#if WINDOWS || LINUX || (HEADLESS && !ANDROID_WORKER)
            if (command.Equals("accels", StringComparison.OrdinalIgnoreCase))
            {
                Context context = Context.Create(builder => builder.Default().EnableAlgorithms());
                var devices = context.Devices.ToList();
                List<AcceleratorInfo> listAccels = new();
                for (uint i = 0; i < devices.Count; i++)
                {
                    var item = devices[(int)i];
                    listAccels.Add(new AcceleratorInfo(i, item.Name, item.AcceleratorType.ToString()));
                }
                Console.Error.WriteLine(JsonSerializer.Serialize(listAccels, new JsonSerializerOptions { WriteIndented = true }));
                Console.ReadLine();
                return 0;
            }
#endif

            Console.Error.WriteLine($"No help topic found for '{command}'.");
            Console.Error.WriteLine("Run 'pjfc help' to see the available topics.");
            return InvalidCommandExitCode;
        }

        private static bool IsHelpOption(string value) =>
            value.Equals("help", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("/?", StringComparison.OrdinalIgnoreCase);

        internal static void InitializeCliLocalization(string[] args)
        {
            Localized = SimpleLocalizer.Init(args.FirstOrDefault(c => c.StartsWith("--locale="))?.Substring("--locale=".Length));
            SettingsManager.SettingLocalizedResources = ISimpleLocalizerBase_Settings.GetMapping().TryGetValue(Localized._LocaleId_, out var loc) ? loc : ISimpleLocalizerBase_Settings.GetMapping().First().Value;
#if !HEADLESS
            SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources = ISimpleLocalizerBase_PropertyPanel.GetMapping().TryGetValue(Localized._LocaleId_, out var pploc) ? pploc : ISimpleLocalizerBase_PropertyPanel.GetMapping().First().Value;
            projectFrameCut.ApplicationAPIBase.Localize.APIBaseLocalizedResources.Localized = ApplicationAPIBaseLocalizerBase.GetMapping().TryGetValue(Localized._LocaleId_, out var apiloc) ? apiloc : ApplicationAPIBaseLocalizerBase.GetMapping().First().Value;
#endif
#if WINDOWS
            SimpleLocalizerBaseGeneratedHelper.Localized = ISimpleLocalizerBase_Helper.GetMapping().TryGetValue(Localized._LocaleId_, out var hloc) ? hloc : ISimpleLocalizerBase_Helper.GetMapping().First().Value;
#endif
            PluginManager.CurrentLocale = Localized._LocaleId_;
            PluginManager.ExtenedLocalizationGetter = new(k =>
                Localized.IsItemExist(k) ? Localized.DynamicLookup(k, k) : null);
        }

#if !HEADLESS
        /// <summary>
        /// Program.Main routes CLI commands here before MAUI initializes its runtime paths.
        /// Resolve the same application/user data directories the GUI uses, otherwise
        /// servers started from the GUI executable pass an empty --dataRoot to workers.
        /// </summary>
        private static void InitializeCliRuntimeEnvironment(string[] args)
        {
            var dataRootOption = GetOption(args, "dataRoot", required: false);
            var userDataRootOption = GetOption(args, "userDataRoot", required: false);
            bool isRpcServer = args.FirstOrDefault()?.Equals("rpc_server", StringComparison.OrdinalIgnoreCase) == true;
            // Worker processes receive --dataRoot=<application data> plus --userDataRoot=<user data>,
            // while top-level commands use --dataRoot as the user data directory.
            // Legacy rpc_server launches may pass only --dataRoot=<application data>.
            string appDataRoot = Path.GetFullPath(userDataRootOption is null && !isRpcServer ? AppDataPath : dataRootOption ?? AppDataPath);
            string userDataRoot = Path.GetFullPath(userDataRootOption ?? ResolveDataRoot(isRpcServer ? null : dataRootOption));
            Directory.CreateDirectory(appDataRoot);
            MauiProgram.SetCliRuntimePaths(userDataRoot, appDataRoot, AppCachePath);
            Log($"CLI runtime environment initialized. Application data: {appDataRoot}, user data: {userDataRoot}, cache: {AppCachePath}.");
        }
#endif
        #endregion

        #region backend

        static bool? consoleLogEnabled = null;

        internal static void WriteServerStatus(string message)
        {
            const string prefix = "[Headless] ";
            consoleLogEnabled ??= Environment.GetCommandLineArgs().Contains("--consoleLog");
            if (consoleLogEnabled == true) Log(message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message);
            else Console.WriteLine(message);

        }

        private static int RunBackend(string[] args, bool serverMode = false)
        {
            try
            {
                if (args.Any(IsHelpOption))
                {
                    if (serverMode) WriteProjectServerHelp();
                    else WriteBackendHelp();
                    return SuccessExitCode;
                }

                string? projectRoot = GetOption(args, "projectRoot", required: false);
                if (serverMode && projectRoot is not null)
                    throw new ArgumentException("server lists projects under the user data directory. Use headless with --projectRoot to serve one project.");
                if (!serverMode && string.IsNullOrWhiteSpace(projectRoot))
                    throw new ArgumentException("headless requires --projectRoot=<path>. Use pjfc server for project management mode.");
                string? timeout = GetOption(args, "sessionTimeoutSeconds", required: false);
                bool redirectWorkerLog = args.Contains("--redirectWorkerLog", StringComparer.OrdinalIgnoreCase);
                if (!serverMode && redirectWorkerLog)
                    throw new ArgumentException("--redirectWorkerLog requires the server command.");
                if (!serverMode && timeout is not null)
                    throw new ArgumentException("--sessionTimeoutSeconds requires the server command.");
                int timeoutSeconds = 120;
                if (timeout is not null && (!int.TryParse(timeout, out timeoutSeconds) || timeoutSeconds <= 0))
                    throw new ArgumentException("--sessionTimeoutSeconds must be a positive integer.");
                string dataRoot = serverMode
                    ? GetOption(args, "dataRoot", required: false) ??
#if HEADLESS
                    throw new ArgumentException("server mode requires --dataRoot")
#else
                    MauiProgram.DataPath
#endif
                    : Path.GetFullPath(ResolveDataRoot(GetOption(args, "dataRoot", required: false)));
                SettingsManager.InitializeReadOnly(MauiProgram.BasicDataPath);
                string listen = GetOption(args, "listen") ?? string.Empty;
                string token = GetOption(args, "token") ?? string.Empty;
                if (!Uri.TryCreate(listen, UriKind.Absolute, out var listenUri))
                    throw new ArgumentException("An absolute --listen=<http[s]://host:port> address is required.");

                using var cancellation = new CancellationTokenSource();
#if WINDOWS || LINUX || HEADLESS
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    cancellation.Cancel();
                };
#endif
                var allowed = GetOption(args, "allowExternalSources", required: false);
                bool enableRemoteRender = args.Contains("--enableRemoteRender", StringComparer.OrdinalIgnoreCase);
                if (!serverMode && enableRemoteRender)
                    throw new ArgumentException("--enableRemoteRender requires the server command.");
                var ffmpegRoot = GetOption(args, "ffmpegRoot", required: false);
                if (!string.IsNullOrWhiteSpace(ffmpegRoot))
                {
                    ffmpegRoot = Path.GetFullPath(ffmpegRoot);
                    if (!Directory.Exists(ffmpegRoot))
                        throw new DirectoryNotFoundException($"FFmpeg library directory does not exist: {ffmpegRoot}");
                }
                var projectCacheRoot = GetOption(args, "projectCacheRoot", required: false);
                if (projectCacheRoot is not null)
                    ProjectCachePaths.Configure(projectCacheRoot, dataRoot, overrideRoot: true);
                if (serverMode)
                    return RunHttpServerModeAsync(listenUri, token, dataRoot, MauiProgram.BasicDataPath,
                        allowed, ffmpegRoot, timeoutSeconds, redirectWorkerLog, enableRemoteRender, cancellation.Token).GetAwaiter().GetResult();
                return RunBackendAsync(listenUri, token, projectRoot!, dataRoot, cancellation.Token, allowed, ffmpegRoot).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return SuccessExitCode;
            }
            catch (Exception ex)
            {
                Log(ex, "Headless backend failed");
                Console.Error.WriteLine($"Headless backend failed: {ex}");
                return 1;
            }
        }

#if WINDOWS || LINUX
        private static int RunDaemon(string[] args)
        {
            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };
            try
            {
                if (args.Any(IsHelpOption) || args.Length == 0)
                {
                    WriteDaemonHelp();
                    return SuccessExitCode;
                }
                if (args.Contains("--shutdown", StringComparer.OrdinalIgnoreCase) || args.Contains("--stop", StringComparer.OrdinalIgnoreCase))
                    return LocalDaemonHost.ShutdownAsync(cancellation.Token).GetAwaiter().GetResult();
                if (args.Contains("--start", StringComparer.OrdinalIgnoreCase))
                {
                    var connection = LocalDaemon.EnsureStartedAsync(cancellation.Token).GetAwaiter().GetResult();
                    Console.WriteLine($"Local daemon is running: {connection.Name}");
                    return SuccessExitCode;
                }

                projectFrameCutServer.RedirectWorkerLog = args.Contains("--redirectWorkerLog", StringComparer.OrdinalIgnoreCase);
                int timeoutSeconds = 120;
                if (GetOption(args, "sessionTimeoutSeconds", required: false) is { } timeout
                    && (!int.TryParse(timeout, out timeoutSeconds) || timeoutSeconds <= 0))
                    throw new ArgumentException("--sessionTimeoutSeconds must be a positive integer.");
                var allowed = GetOption(args, "allowExternalSources", required: false) ?? "all";
                var ffmpegRoot = GetOption(args, "ffmpegRoot", required: false);
                var projectCacheRoot = GetOption(args, "projectCacheRoot", required: false);
                int? hostProcessId = null;
                if (GetOption(args, "hostPid", required: false) is { } hostPid)
                {
                    if (!int.TryParse(hostPid, out var parsedHostPid) || parsedHostPid <= 0)
                        throw new ArgumentException("--hostPid must be a positive process ID.");
                    hostProcessId = parsedHostPid;
                }
                if (projectCacheRoot is not null)
                    ProjectCachePaths.Configure(projectCacheRoot, MauiProgram.DataPath, overrideRoot: true);
                var userDataRoot = MauiProgram.DataPath;
                SettingsManager.InitializeReadOnly(MauiProgram.BasicDataPath);
                return LocalDaemonHost.RunAsync(userDataRoot, Path.Combine(userDataRoot, "My Drafts"), MauiProgram.BasicDataPath,
                    timeoutSeconds, allowed, ffmpegRoot, hostProcessId, cancellation.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { return SuccessExitCode; }
            catch (Exception ex)
            {
                Log(ex, "Local daemon failed");
                Console.Error.WriteLine($"Local daemon failed: {ex}");
                return 1;
            }
        }

        private static void WriteDaemonHelp()
        {
            Console.WriteLine(
"""
Usage: pjfc daemon --start
       pjfc daemon --stop|--shutdown

Starts a desktop background daemon that opens project sessions over a named pipe (Windows) or Unix domain socket (Linux). 
The daemon outlives the GUI and stops when it is shut down or when the user session ends. 
--start launches it in the background and returns. 
--stop and --shutdown stop the running daemon.
When run in the foreground, --redirectWorkerLog forwards project worker output to the console.
Use --projectCacheRoot=<path> in foreground mode to override the per-project cache root.

Daemon will automatically start when device is booted if the GUI is installed as a packaged application (MSIX on Windows, AppImage on Linux). 
Configure auto-run behavior through the OS's Setting.
""");
        }
#endif

        internal static async Task<int> RunHttpServerModeAsync(Uri listen, string token, string userDataRoot, string appDataRoot, string? allowed,
            string? ffmpegRoot, int timeoutSeconds, bool redirectWorkerLog, bool enableRemoteRender, CancellationToken ct)
        {
            projectFrameCutServer.RedirectWorkerLog = redirectWorkerLog;
            var manifestPath = Path.Combine(userDataRoot, ProjectServerManifest.FileName);
            ProjectServerManifest manifest;
            try
            {
                if (!File.Exists(manifestPath))
                {
#if !HEADLESS
                    if (userDataRoot != MauiProgram.DataPath)
#endif
                    {
                        Console.Error.WriteLine("ERROR: server requires pjfcServer.json.");
                        Environment.Exit(InvalidCommandExitCode);
                    }
                    manifest = new ProjectServerManifest(
                        IEffectProvider.NoConnectionGUID,
                        $"{MauiProgram.AssemblyName} v{MauiProgram.ProgramVersion} Local daemon - {Environment.MachineName}@{Environment.UserName}",
                        [new Uri("http://localhost:23456")]);
                }
                else
                {
                    await using var file = File.OpenRead(manifestPath);
                    manifest = await ProjectServerManifest.ReadAsync(file, ct).ConfigureAwait(false);
                }

            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException)
            {
                throw new InvalidDataException($"Cannot load server configuration '{manifestPath}'. {ex.Message}", ex);
            }

            if (enableRemoteRender) manifest = manifest with { RemoteRender = true };
            if (manifest.RemoteRender)
                WriteServerStatus("[Headless] Remote rendering is enabled for uploaded project packages.");
            var renderUploadsRoot = Path.Combine(userDataRoot, "RemoteRenderData");
            if (manifest.RemoteRender) WriteServerStatus($"[Headless] Remote render data directory: {renderUploadsRoot}");

            var projectsRoot = Path.Combine(userDataRoot, "My Drafts");
            var endpoint = listen.AbsoluteUri.TrimEnd('/');
            WriteServerStatus($"[Headless] Starting {manifest.DisplayName} ({manifest.ServerId:D}) at {endpoint}");
            WriteServerStatus($"[Headless] User data directory: {userDataRoot}");
            WriteServerStatus($"[Headless] Project directory: {projectsRoot}");
            WriteServerStatus($"[Headless] Application data directory: {appDataRoot}");
            WriteServerStatus($"[Headless] Shared cache directory: {MauiProgram.CachePath}");
            await using var sessions = new ManagedProjectSessions(projectsRoot, timeoutSeconds,
                (root, startRenderer, cancellation) => projectFrameCutServer.StartAsync(root, startRenderer, userDataRoot, appDataRoot, allowed, ffmpegRoot, cancellation),
                WriteServerStatus,
                renderUploadsRoot: renderUploadsRoot, allowRemoteRender: manifest.RemoteRender);
            await using var server = new IntegratedApiServer();
            await server.StartAsync(new()
            {
                ListenUri = listen,
                RpcToken = token,
                ProjectSessions = sessions,
                ServerManifest = manifest,
                UserDataRoot = userDataRoot,
                DataRoot = appDataRoot,
                EditingRuntime = new EditingEffectRuntime(() => InitializeRenderRuntime(appDataRoot, ffmpegRoot ?? "")),
                WarningSink = warning => Console.Error.WriteLine($"Warning: {warning}")
            }, ct).ConfigureAwait(false);
            WriteServerStatus($"[Headless] Ready. Project management RPC: {endpoint}/projects/rpc");
            WriteServerStatus($"[Headless] Server manifest: {endpoint}/server");
            WriteServerStatus($"[Headless] Health check: {endpoint}/health. Idle session timeout: {timeoutSeconds}s. Press Ctrl+C to stop.");
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                WriteServerStatus("[Headless] Stopping RPC server and closing project sessions...");
                await server.StopAsync().ConfigureAwait(false);
                WriteServerStatus("[Headless] RPC server stopped.");
            }
        }

        private static async Task<int> RunBackendAsync(
            Uri listenUri,
            string token,
            string projectRoot,
            string dataRoot,
            CancellationToken cancellationToken, string? allowExternalSources, string? ffmpegRoot)
        {
            var endpoint = listenUri.AbsoluteUri.TrimEnd('/');
            WriteServerStatus($"[Headless] Starting single-project RPC server at {endpoint}");
            WriteServerStatus($"[Headless] Project directory: {Path.GetFullPath(projectRoot)}");
            WriteServerStatus($"[Headless] User data directory: {dataRoot}");
            InitializeRenderRuntime(dataRoot, ffmpegRoot ?? "");
            await using var server = new IntegratedApiServer();
            await server.StartHeadlessAsync(new IntegratedApiServerOptions
            {
                ListenUri = listenUri,
                RpcToken = token,
                ProjectRoot = projectRoot,
                AllowExternalSources = allowExternalSources,
                ExternalSourceAuthorizer = ProjectExternalSourceSystemAuthorization.AuthorizeAsync,
                DataRoot = dataRoot,
                GlobalAssetsDatabasePath = Path.Combine(dataRoot, "My Assets", ".database", "database.json"),
                WarningSink = warning => Console.Error.WriteLine($"Warning: {warning}"),
            }, cancellationToken).ConfigureAwait(false);

            WriteServerStatus($"[Headless] Ready. Render RPC: {endpoint}/render/rpc. Editing RPC: {endpoint}/editing/rpc");
            WriteServerStatus($"[Headless] Health check: {endpoint}/health. Press Ctrl+C to stop.");
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return SuccessExitCode;
            }
            finally
            {
                WriteServerStatus("[Headless] Stopping RPC server...");
                await server.StopAsync().ConfigureAwait(false);
                WriteServerStatus("[Headless] RPC server stopped.");
            }
        }

        private static int RunEditingServer(string[] args)
        {
            try
            {
                var guiToken = Environment.GetEnvironmentVariable("PJFC_MANAGED_GUI_TOKEN") ?? GetOption(args, "guiToken");
                var renderToken = Environment.GetEnvironmentVariable("PJFC_MANAGED_RENDER_TOKEN") ?? GetOption(args, "renderToken");
                Environment.SetEnvironmentVariable("PJFC_MANAGED_GUI_TOKEN", null);
                Environment.SetEnvironmentVariable("PJFC_MANAGED_RENDER_TOKEN", null);
                var gui = new EditingPipeEndpoint(GetOption(args, "guiPipe") ?? "", guiToken ?? "");
                var render = new EditingPipeEndpoint(GetOption(args, "renderPipe") ?? "", renderToken ?? "");
                var dataRoot = GetOption(args, "dataRoot");
                var userDataRoot = GetOption(args, "userDataRoot", required: false) ?? dataRoot;
                var root = GetOption(args, "projectRoot");
                ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
                ArgumentException.ThrowIfNullOrWhiteSpace(root);
                bool readOnlyRenderPipe = args.Contains("--readOnlyRenderPipe", StringComparer.OrdinalIgnoreCase);
                bool allowLocalFiles = args.Contains("--allowLocalFiles", StringComparer.OrdinalIgnoreCase);
                StartLog(readOnlyRenderPipe ? $"editing_server_{Environment.ProcessId}" : "editing_server", dataRoot);
                var address = GetOption(args, "http", required: false);
                using var cancellation = new CancellationTokenSource();
                ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
                Console.CancelKeyPress += stop;
                try
                {
                    RunEditingServerAsync(root, userDataRoot, dataRoot, gui, render, GetOption(args, "parentPid", required: false),
                        address is null ? null : new Uri(address, UriKind.Absolute),
                        GetOption(args, "httpToken", required: false), cancellation.Token,
                        readOnlyRenderPipe, allowLocalFiles).GetAwaiter().GetResult();
                }
                finally { Console.CancelKeyPress -= stop; }
                return SuccessExitCode;
            }
            catch (OperationCanceledException) { return SuccessExitCode; }
            catch (Exception ex)
            {
                Log(ex, "Editing RPC server failed");
                Console.Error.WriteLine(ex.Message);
                return InvalidCommandExitCode;
            }
        }

        private static async Task RunEditingServerAsync(string root, string userDataRoot, string dataRoot, EditingPipeEndpoint gui,
            EditingPipeEndpoint render, string? parentPid, Uri? http, string? httpToken, CancellationToken ct, bool readOnlyRenderPipe,
            bool allowLocalFiles)
        {
            // Effect parameter handling runs in this backend; initialize the plugin runtime
            // lazily on the first effect panel request instead of slowing down project open.
            await using var host = new EditingServerHost(root, userDataRoot,
                new projectFrameCut.Render.RPCProtocol.EditingEffectRuntime(() => InitializeRenderRuntime(dataRoot)),
                restrictedFiles: readOnlyRenderPipe && !allowLocalFiles,
                additionalPipeFactory: (name, sids) => ExternalRpcPipePermissions.CreatePipe(name, dataRoot, additionalSids: sids),
                unauthorizedStaticIdPipeFactory: name => ExternalRpcPipePermissions.CreatePipe(name, dataRoot,
                    maxInstances: System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances, allowAnyUser: true, ignorePolicy: true));
            await host.RunAsync(gui, render, parentPid, ct, http, httpToken, readOnlyRenderPipe).ConfigureAwait(false);
        }

        private static int RunRpcServer(string[] args)
        {
            try
            {
                var token = GetOption(args, "token") ?? string.Empty;
                var editingPipe = GetOption(args, "editingPipe", required: false);
                var editingToken = GetOption(args, "editingToken", required: false);
                if (string.IsNullOrWhiteSpace(editingPipe) != string.IsNullOrWhiteSpace(editingToken))
                    throw new ArgumentException("--editingPipe and --editingToken must be provided together.");
                var editing = string.IsNullOrWhiteSpace(editingPipe) ? null : new EditingPipeEndpoint(editingPipe, editingToken!);
#if HEADLESS
                var pipe = editing is null ? RenderProtocol.AdditionalPipePrefix + token : GetOption(args, "pipe") ?? string.Empty;
                if (editing is null && (token.Length != 64 || !token.All(Uri.IsHexDigit)))
                {
                    Console.Error.WriteLine("rpc_server requires --token=<64 hexadecimal characters>.");
                    return InvalidCommandExitCode;
                }
#else
                var pipe = GetOption(args, "pipe") ?? string.Empty;
#endif
                var parentPid = GetOption(args, "parentPid", required: false);
                var previewAcceleratorDeviceName = GetOption(args, "previewAcceleratorDeviceName", required: false);
                var dataRoot = GetOption(args, "dataRoot");
                if (string.IsNullOrWhiteSpace(pipe) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(dataRoot))
                {
#if HEADLESS
                    Console.Error.WriteLine("rpc_server requires --token=<64 hexadecimal characters> and --dataRoot=<path>.");
#else
                    Console.Error.WriteLine("rpc_server requires --pipe=<pipe-name> and --token=<token> and --dataRoot=<path>.");
#endif
                    return InvalidCommandExitCode;
                }

                Uri? httpListenUri = null;
                string? httpToken = null;
                // --projectRoot is accepted regardless of --http. Only the optional
                // HTTP RPC server consumes it: it preloads the project so clients do
                // not hit a "server has no project" error. Without it the HTTP server
                // starts with no preloaded project and clients open projects on demand.
                string? httpProjectRoot = GetOption(args, "projectRoot", required: false);
                var httpListen = GetOption(args, "http", required: false);
                if (!string.IsNullOrWhiteSpace(httpListen))
                {
                    if (!Uri.TryCreate(httpListen, UriKind.Absolute, out httpListenUri))
                    {
                        Console.Error.WriteLine("rpc_server --http requires an absolute <http[s]://host:port> listen address.");
                        return InvalidCommandExitCode;
                    }

                    httpToken = GetOption(args, "httpToken", required: false);
                    if (string.IsNullOrWhiteSpace(httpToken)) httpToken = token;
                    try
                    {
                        IntegratedApiServer.ValidateRpcToken(httpToken);
                    }
                    catch (ArgumentException)
                    {
                        Console.Error.WriteLine("rpc_server --http requires an RPC token with at least 32 non-whitespace characters; supply a longer --token or a separate --httpToken=<token>.");
                        return InvalidCommandExitCode;
                    }
                }

                using var cancellation = new CancellationTokenSource();
#if WINDOWS || LINUX || HEADLESS
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    cancellation.Cancel();
                };
#endif
                return RunRpcServerAsync(pipe, token, parentPid, dataRoot, httpListenUri, httpToken, httpProjectRoot,
                    previewAcceleratorDeviceName, editing, args.Contains("--privateRender"),
                    args.Contains("--confirmExternalSources", StringComparer.OrdinalIgnoreCase), cancellation.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return SuccessExitCode;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Render RPC server failed: {ex}");
                return 1;
            }
        }

        private static async Task<int> RunRpcServerAsync(
            string pipe,
            string token,
            string? parentPid,
            string dataRoot,
            Uri? httpListenUri,
            string? httpToken,
            string? httpProjectRoot,
            string? previewAcceleratorDeviceName,
            EditingPipeEndpoint? editing,
            bool privateRender,
            bool confirmExternalSources,
            CancellationToken cancellationToken)
        {
#if HEADLESS
            if (editing is null) ExternalRpcPipeSettings.EnsureAllowed(dataRoot);
#endif
            InitializeRenderRuntime(dataRoot);
#if WINDOWS || LINUX || (HEADLESS && !ANDROID_WORKER)
            if (!string.IsNullOrWhiteSpace(previewAcceleratorDeviceName))
            {
                var accelerators = AcceleratorsManager.GetConfiguration();
                AcceleratorsManager.ConfigureDevices(previewAcceleratorDeviceName, accelerators.RenderingAcceleratorNames, accelerators.EnableMultiAccel);
            }
            AcceleratorsManager.IsRendering = false;
#endif
            // The named-pipe server and the optional HTTP RPC endpoint share this
            // render backend, so sessions opened through either channel are
            // visible to clients of the other one.
            await using var editingState = editing is null ? null : new EditingStateClient(EditingClient.Connect(editing, "projectFrameCut-render"));
            await using var service = new RenderBackendService(
                stateRoot: privateRender ? null : dataRoot,
                completionSink: RenderCompletionNotifier.Notify,
                progressSink: RenderCompletionNotifier.NotifyProgress,
                previewAudioSinkFactory: PreviewAudioSinkFactory.Instance, editing: editingState);
#if HEADLESS
            if (editing is null)
            {
                await using var headlessService = new HeadlessProjectService(service,
                    EditingEffectRuntime.Instance,
                    Path.Combine(dataRoot, "My Assets", ".database", "database.json"));
                if (!string.IsNullOrWhiteSpace(httpProjectRoot))
                    await headlessService.InitializeAsync(httpProjectRoot, cancellationToken).ConfigureAwait(false);
                service.ExternalSourceAuthorizer = ProjectExternalSourceSystemAuthorization.AuthorizeAsync;
                await using var headlessHttpHost = httpListenUri is null
                    ? null
                    : await StartHttpRpcServerAsync(service, httpListenUri, httpToken!, httpProjectRoot, dataRoot, cancellationToken, headlessService, editing).ConfigureAwait(false);
                Console.WriteLine($"projectFrameCut external RPC server listening on {pipe}");
                await new NamedPipeRenderServer(headlessService,
                    additionalPipeFactory: OperatingSystem.IsWindows()
                        ? (name, _) => ExternalRpcPipePermissions.CreatePipe(name, dataRoot, maxInstances: System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances)
                        : null,
                    externalPipeSingleConnection: OperatingSystem.IsWindows()
                        ? () => ExternalRpcPipePermissions.LoadSingleConnection(dataRoot)
                        : null,
                    externalRpcAllowed: () => ExternalRpcPipeSettings.Load(dataRoot).AllowExternalRPC,
                    externalSourcesAllowed: () => ExternalSourceSettings.Load(dataRoot).AllowRpcSources)
                    .RunExternalAsync(token, parentPid, cancellationToken).ConfigureAwait(false);
                return SuccessExitCode;
            }
#endif
            if (confirmExternalSources || httpListenUri is not null || string.IsNullOrWhiteSpace(parentPid))
                service.ExternalSourceAuthorizer = ProjectExternalSourceSystemAuthorization.AuthorizeAsync;
            await using var httpHost = httpListenUri is null
                ? null
                : await StartHttpRpcServerAsync(service, httpListenUri, httpToken!, httpProjectRoot, dataRoot, cancellationToken, editingEndpoint: editing).ConfigureAwait(false);
            await new NamedPipeRenderServer(service, allowAdditionalPipes: !privateRender || editing is not null, requestDirectory: Path.Combine(dataRoot, "RpcRequest"),
                externalRpcAllowed: () => ExternalRpcPipeSettings.Load(dataRoot).AllowExternalRPC,
                externalSourcesAllowed: () => ExternalSourceSettings.Load(dataRoot).AllowRpcSources,
#if WINDOWS
                additionalPipeFactory: (name, isolated) => Platforms.Windows.WindowsPluginIsolationPlatform.CreateRpcPipe(name, isolated, dataRoot),
                externalRequestPipeFactory: (name, sids) => ExternalRpcPipePermissions.CreatePipe(name, dataRoot, additionalSids: sids),
                externalPipeSingleConnection: () => ExternalRpcPipePermissions.LoadSingleConnection(dataRoot),
                unauthorizedStaticIdPipeFactory: name => ExternalRpcPipePermissions.CreatePipe(name, dataRoot,
                    maxInstances: System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances, allowAnyUser: true, ignorePolicy: true))
#else
                additionalPipeFactory: null)
#endif
            { AllowTestingBackendCrash = !string.IsNullOrWhiteSpace(parentPid) }
                .RunAsync(pipe, token, parentPid, cancellationToken).ConfigureAwait(false);
            return SuccessExitCode;
        }

        private static async Task<IAsyncDisposable> StartHttpRpcServerAsync(
            RenderBackendService renderService,
            Uri listenUri,
            string token,
            string? projectRoot,
            string dataRoot,
            CancellationToken cancellationToken,
            HeadlessProjectService? sharedHeadlessService = null,
            EditingPipeEndpoint? editingEndpoint = null)
        {
            var headlessService = sharedHeadlessService ?? new HeadlessProjectService(
                renderService,
                projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance,
                Path.Combine(dataRoot, "My Assets", ".database", "database.json"));
            EditingProxyDispatcher? editingDispatcher = editingEndpoint is null
                ? null
                : new EditingProxyDispatcher(editingEndpoint, "editing-http");
            var server = new IntegratedApiServer();
            try
            {
                await server.StartHeadlessAsync(new IntegratedApiServerOptions
                {
                    ListenUri = listenUri,
                    RpcToken = token,
                    ProjectRoot = projectRoot,
                    DataRoot = dataRoot,
                    EditingDispatcher = editingDispatcher,
                    WarningSink = warning => Console.Error.WriteLine($"Warning: {warning}"),
                }, headlessService, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (editingDispatcher is not null) await editingDispatcher.DisposeAsync().ConfigureAwait(false);
                await headlessService.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            Console.WriteLine($"projectFrameCut HTTP RPC server listening at {listenUri.AbsoluteUri.TrimEnd('/')}/render/rpc and /editing/rpc");
            return new HttpRpcServerHost(server, headlessService, editingDispatcher);
        }

        /// <summary>
        /// Owns the HTTP RPC server and its headless project service. The shared
        /// render backend is deliberately left alive; the caller disposes it.
        /// </summary>
        private sealed class HttpRpcServerHost(IntegratedApiServer server, HeadlessProjectService headlessService,
            EditingProxyDispatcher? editingDispatcher) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (editingDispatcher is not null) await editingDispatcher.DisposeAsync().ConfigureAwait(false);
                await headlessService.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static int RunPluginWorker(string[] args, bool externalSource = false)
        {
            try
            {
#if HEADLESS
                var androidPort = externalSource ? null : GetAndroidPluginPort(args);
#endif
#if WINDOWS
                if (args.Contains("--appContainer"))
                {
                    Platforms.Windows.WindowsPluginIsolationPlatform.ValidateWorkerProcess(GetOption(args, "instancePackageName", true)!);
                }
#endif
                var pluginIdParam = args.FirstOrDefault(arg => arg.StartsWith("--pluginId="));
                if (!string.IsNullOrWhiteSpace(pluginIdParam))
                {
                    var pluginId = pluginIdParam.Substring("--pluginId=".Length);
                    if (string.IsNullOrWhiteSpace(pluginId))
                    {
                        Console.Error.WriteLine("Invalid --pluginId parameter: cannot be empty.");
                        return InvalidCommandExitCode;
                    }
                    var logRoot = args.Contains("--appContainer") ? GetOption(args, "sessionRoot") : null;
#if HEADLESS
                    if (androidPort is not null) logRoot = GetOption(args, "sessionRoot", required: false);
#endif
                    StartLog($"plugin_worker_{pluginId}", logRoot);
                }
                if (externalSource)
                    projectFrameCut.Render.PluginIsolation.ProjectExternalSourceWorker.RunAsync(args).GetAwaiter().GetResult();
#if HEADLESS
                else if (androidPort is int port)
                    PluginIsolationWorker.RunAndroidAsync(args, port, GetOption(args, AndroidWorkerProtocol.PluginDataRootOption)!)
                        .GetAwaiter().GetResult();
#endif
                else
                    projectFrameCut.Render.PluginIsolation.PluginIsolationWorker.RunAsync(args).GetAwaiter().GetResult();
                return SuccessExitCode;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[PluginWorker/error] {ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

#if HEADLESS
        private static int RunExternalPluginBackend(string[] args)
        {
            if (args.Any(IsHelpOption))
            {
                WriteExternalPluginBackendHelp();
                return SuccessExitCode;
            }

            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler? cancel = null;
            try
            {
                var androidPort = GetAndroidPluginPort(args);
                if (androidPort is null)
                {
                    cancel = (_, e) =>
                    {
                        e.Cancel = true;
                        cancellation.Cancel();
                    };
                    Console.CancelKeyPress += cancel;
                }
                var sessionRoot = GetOption(args, "sessionRoot", required: false);
                StartLog("external_plugin_backend", androidPort is not null || MauiProgram.BasicDataPath is null ? sessionRoot : null);
                Platforms.Headless.HeadlessExternalPluginBackend.RunAsync(args, GetOption(args, "pluginAssembly", required: false), cancellation.Token,
                    androidPort, androidPort is null ? null : GetOption(args, AndroidWorkerProtocol.PluginDataRootOption))
                    .GetAwaiter().GetResult();
                return SuccessExitCode;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return SuccessExitCode;
            }
            catch (Exception ex)
            {
                Log(ex, "run the external plugin backend");
                Console.Error.WriteLine($"External plugin backend failed: {ex.Message}");
                return 1;
            }
            finally
            {
                if (cancel is not null) Console.CancelKeyPress -= cancel;
            }
        }

        private static int? GetAndroidPluginPort(string[] args)
        {
            if (GetOption(args, AndroidWorkerProtocol.PluginPortOption, required: false) is not { } value) return null;
            if (!int.TryParse(value, out var port) || port is < 1024 or > 65535)
                throw new ArgumentException($"--{AndroidWorkerProtocol.PluginPortOption} is invalid.");
            return port;
        }
#endif

        #endregion

        #region render

        private static int RunRender(string[] args)
        {
            try
            {
                var switches = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var arg in args)
                {
                    var pair = arg.Split('=', 2);
                    if (pair.Length == 2) switches[pair[0].TrimStart('-', '/')] = pair[1];
                }

                var dataRoot = switches.TryGetValue("dataRoot", out var specifiedDataRoot)
                    ? Path.GetFullPath(specifiedDataRoot)
                    : switches.TryGetValue("assetDbFile", out var db)
                    ? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(db) ?? Environment.CurrentDirectory, "..", ".."))
                    : AppDataPath;
                ProjectCachePaths.Configure(switches.GetValueOrDefault("projectCacheRoot", Environment.GetEnvironmentVariable(ProjectCachePaths.EnvironmentKey) ?? string.Empty), MauiProgram.DataPath);
                if (!TryGetRenderRpcOptions(switches, out var rpcOptions))
                {
                    Console.Error.WriteLine("Error: 'render' mode was designed for internal use only.");
                    Console.Error.WriteLine("For per-frame previews, use projectFrameCut.PowerShell preview cmdlets; for automatic video delivery, use 'pjfc gui --render <project> --output=<file>'.");

                    return InvalidCommandExitCode;
                }
                return RunRpcRenderAsync(switches, dataRoot, rpcOptions).GetAwaiter().GetResult();

            }
            catch (OperationCanceledException) { return 255; }
            catch (Exception ex)
            {
                Log(ex, "CLI render failed");
                return 1;
            }
        }

        private static void InitializeCliRenderRuntime(string dataRoot, ConcurrentDictionary<string, string> switches)
        {
            InitializeRenderRuntime(dataRoot, switches.GetValueOrDefault("FFmpegLibraryPath", string.Empty));
#if WINDOWS || LINUX || (HEADLESS && !ANDROID_WORKER)
            if (switches.ContainsKey("acceleratorDeviceName") || switches.ContainsKey("acceleratorDeviceNames") || switches.ContainsKey("multiAccelerator"))
            {
                var accelerators = AcceleratorsManager.GetConfiguration();
                if (switches.TryGetValue("acceleratorDeviceName", out var main))
                    accelerators.MainAcceleratorName = main;
                if (switches.TryGetValue("acceleratorDeviceNames", out var names))
                    accelerators.RenderingAcceleratorNames = names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (switches.TryGetValue("multiAccelerator", out var multi))
                {
                    if (!bool.TryParse(multi, out var enabled))
                        throw new ArgumentException("-multiAccelerator must be true or false.");
                    accelerators.EnableMultiAccel = enabled;
                }
                AcceleratorsManager.ConfigureDevices(accelerators.MainAcceleratorName, accelerators.RenderingAcceleratorNames, accelerators.EnableMultiAccel);
            }
            AcceleratorsManager.IsRendering = true;
            if (!AcceleratorsManager.Accelerators.Any())
                throw new InvalidOperationException("No valid rendering accelerator is available.");
#endif
        }

        private static async Task<int> RunRenderPipelineAsync(
            ConcurrentDictionary<string, string> switches,
            CancellationToken cancellationToken,
            Action<double, TimeSpan, double, long, long>? progress = null,
            Action<string>? stageChanged = null,
            Action<long, long>? hashPreparationProgress = null)
        {
            using var sleepRequest = RenderSleepRequest.Acquire();
            if (!switches.TryGetValue("project", out var projectRoot) || !Directory.Exists(projectRoot))
                throw new DirectoryNotFoundException("-project must point to a project directory.");
            projectRoot = Path.GetFullPath(projectRoot);
            if (!switches.TryGetValue("output", out var outputPath) || string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("-output is required.");
            if (!switches.TryGetValue("output_options", out var outputSpec))
                throw new ArgumentException("-output_options is required.");
            if (!switches.TryGetValue("temp_path", out var tempPath))
            {
                tempPath = MauiProgram.CachePath;
                Directory.CreateDirectory(tempPath);
            }

            var output = outputSpec.Split(',', StringSplitOptions.TrimEntries);
            if (output.Length != 5 || !int.TryParse(output[0], out var width) || !int.TryParse(output[1], out var height) || !int.TryParse(output[2], out var fps))
                throw new ArgumentException("-output_options must be width,height,fps,pixel format,encoder.");
            if (!Enum.TryParse(output[3], true, out AVPixelFormat pixelFormat) || pixelFormat == AVPixelFormat.AV_PIX_FMT_NONE)
                throw new ArgumentException($"Unknown pixel format '{output[3]}'.");

            outputPath = outputPath.Replace("{CurrentTime}", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            var bpp = FFmpegHelper.GetAVPixelFormatBitsPerPixel(pixelFormat) > 8
                ? IPicture.PicturePixelMode.UShortPicture : IPicture.PicturePixelMode.BytePicture;
            var jsonOptions = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
            var projectFile = File.Exists(Path.Combine(projectRoot, "project.pjfc")) ? "project.pjfc" : "project.json";
            var project = JsonSerializer.Deserialize<ProjectJSONStructure>(File.ReadAllText(Path.Combine(projectRoot, projectFile)), jsonOptions) ?? new();
            if (switches.TryGetValue("projectCacheDirectory", out var cacheDirectory)) ProjectCachePaths.Bind(projectRoot, cacheDirectory, project.ProjectName);
            else ProjectCachePaths.Initialize(projectRoot, project.ProjectName);
            if (!switches.ContainsKey("temp_path")) tempPath = ProjectCachePaths.GetTemporaryRoot(projectRoot, tempPath);
            Directory.CreateDirectory(tempPath);
            bool useHdr = project.Properties.TryGetValue("EnableHDR", out var enableHdrText)
                && bool.TryParse(enableHdrText, out var enableHdr)
                && enableHdr;
            bool preferHdrHardware = bool.TryParse(
                switches.GetValueOrDefault("preferHwAccelEncoder", "false"),
                out var preferHdrHardwareValue) && preferHdrHardwareValue;
            int maximumHdrBrightness = project.Properties.TryGetValue("HdrMaximumBrightness", out var maximumHdrBrightnessText)
                && int.TryParse(maximumHdrBrightnessText, out var parsedMaximumHdrBrightness)
                    ? parsedMaximumHdrBrightness
                    : 1000;
            int sdrBrightnessInHdr = project.Properties.TryGetValue("SdrClipBrightness", out var sdrBrightnessText)
                && int.TryParse(sdrBrightnessText, out var parsedSdrBrightness)
                    ? parsedSdrBrightness
                    : project.Properties.TryGetValue("sdrClipBrightness", out var legacySdrBrightnessText)
                        && int.TryParse(legacySdrBrightnessText, out var parsedLegacySdrBrightness)
                            ? parsedLegacySdrBrightness
                            : 203;
            if (project.ProjectPlugins?.Any(x => x.Enabled) == true)
            {
                var projectPluginLoad = await ProjectPluginService.LoadProjectPluginsAsync(projectRoot, project, _ => Task.FromResult(false), cancellationToken);
                if (projectPluginLoad.Failed.Count > 0)
                    throw new InvalidOperationException("Project plugins failed to load: " + string.Join("; ", projectPluginLoad.Failed.Select(x => $"{x.Key}: {x.Value}")));
            }
            var (timeline, projectAssets) = ProjectHistoryStore.ReadForRender(projectRoot, project, jsonOptions,
                switches.GetValueOrDefault("timelineSource", "timeline"));
            await using var externalSources = await ProjectExternalSourceRuntime.OpenAsync(projectRoot,
                switches.TryGetValue("externalSourceApprovals", out var sourceApprovals)
                    ? RenderRpcSerializer.Deserialize<SetProjectExternalSourcesRequest>(Convert.FromBase64String(sourceApprovals)).AllowedSources
                    : projectFrameCut.Render.PluginIsolation.ProjectExternalSourceDatabase.ParseApprovals(projectRoot, switches.GetValueOrDefault("allowExternalSources")), cancellationToken);

            var assetDbPath = switches.GetValueOrDefault("assetDbFile");
            var userDataRoot = switches.GetValueOrDefault("userDataRoot")
                ?? (string.IsNullOrWhiteSpace(assetDbPath) ? MauiProgram.DataPath
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(assetDbPath))!, "..", "..")));
            await using var assetLibrary = new EditingServerHost(userDataRoot: userDataRoot, globalAssetsDatabasePath: assetDbPath);
            await using var assetClient = assetLibrary.ConnectGui("cli-assets");
            var assets = new ConcurrentDictionary<string, AssetItem>(LocalAssetLibrary.ToIndex(
                await LocalAssetLibrary.ListAsync(assetClient, project: false, cancellationToken)));
            var remoteAssets = new RemoteAssetCache(userDataRoot);
            var usedAssetIds = ProjectAssetFile.ReferencedAssetIds(timeline);
            foreach (var asset in projectAssets.Where(a => !string.IsNullOrWhiteSpace(a.AssetId)))
            {
                if (asset.RemoteSource is { } reference && usedAssetIds.Contains(asset.AssetId!))
                    asset.Path = remoteAssets.FindCompleted(reference) ?? throw new FileNotFoundException($"Remote asset '{asset.Name}' has no completed download.");
                assets[asset.AssetId!] = asset;
            }
            Environment.CurrentDirectory = projectRoot;

            var target = switches.GetValueOrDefault("target", "all").ToLowerInvariant();
            var gcOption = int.TryParse(switches.GetValueOrDefault("GCOptions", "0"), out var gc) ? Math.Clamp(gc, 0, 2) : 0;
            if (gcOption == 2) GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            var reuseDynamicPreviewCache = bool.TryParse(switches.GetValueOrDefault("reuseDynamicPreviewCache", "false"), out var reusePreview) && reusePreview;
            var deferredComposition = bool.TryParse(switches.GetValueOrDefault("incrementalRendering",
                switches.GetValueOrDefault("deferredComposition", "false")), out var deferred) && deferred;

            var renderResumeSignature = deferredComposition ? FrameHashHelper.CreateRenderResumeSignature(project, timeline, assets.Values) : null;
            if (!bool.TryParse(switches.GetValueOrDefault("allowWorkerOversubscription", "true"), out var allowWorkerOversubscription)) allowWorkerOversubscription = true;
            var affinity = bool.TryParse(switches.GetValueOrDefault("enableThreadAffinity", "true"), out var threadAffinity) && threadAffinity;
            var maxThreads = int.TryParse(switches.GetValueOrDefault("maxParallelThreads", Environment.ProcessorCount.ToString()), out var mt) ? Math.Max(1, mt) : Environment.ProcessorCount;
            switches.TryGetValue("diagReportPath", out var diagReportPathArg);
            bool dumpDiagData = (bool.TryParse(switches.GetValueOrDefault("dumpDiagData", "false"), out var dumpDiagFlag) && dumpDiagFlag)
                || !string.IsNullOrWhiteSpace(diagReportPathArg);
            string? diagRoot = null;
            if (dumpDiagData)
            {
                if (!string.IsNullOrWhiteSpace(diagReportPathArg))
                {
                    var trimmed = diagReportPathArg.Trim().Trim('"');
                    diagRoot = trimmed.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(Path.GetFullPath(trimmed))
                        : Path.GetFullPath(trimmed);
                }
                else
                {
                    diagRoot = RenderDiagnostics.GetDefaultRoot(userDataRoot);
                }
            }

            var duration = Math.Max(timeline.Duration, timeline.AudioDuration);
            progress?.Invoke(0, TimeSpan.Zero, 0, 0, duration);
            var chunkOptions = ParseChunkRenderOptions(switches, fps);
            if (deferredComposition && chunkOptions.Enabled)
            {
                Log("Deferred composition and chunk rendering cannot be enabled together.", "error");
                return 1;
            }
            long? requestedBitRate = switches.TryGetValue("bitRate", out var bitRateText)
                && long.TryParse(bitRateText, out var parsedBitRate) && parsedBitRate > 0
                    ? parsedBitRate
                    : null;
            long? finalVideoBitRate = switches.TryGetValue("finalVideoBitRate", out var finalBitRateText)
                && long.TryParse(finalBitRateText, out var parsedFinalBitRate) && parsedFinalBitRate > 0
                    ? parsedFinalBitRate
                    : null;
            IReadOnlyDictionary<Guid, RenderOutputRequest>? renderOutputOverrides = ParseRenderOutputs(switches);
            using var consoleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var completedChunkCleanup = new ConcurrentDictionary<int, Action>();
#if WINDOWS || LINUX || HEADLESS
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; consoleCancellation.Cancel(); };
#endif
            IVideoWriter CreateConfiguredWriter(string path, bool intermediateChunk)
            {
                IVideoWriter writer = useHdr
                    ? new HDRVideoWriterFP16 { PreferHardwareAcceleration = preferHdrHardware }
                    : PluginManager.CreateVideoWriter(output[4]);
                writer.Width = width;
                writer.Height = height;
                writer.FramePerSecond = fps;
                writer.PixelFormat = pixelFormat.ToString();
                writer.OutputPath = path;
                if (string.IsNullOrWhiteSpace(writer.CodecName)) writer.CodecName = output[4];
                if (requestedBitRate.HasValue) writer.BitRate = requestedBitRate.Value;
                if (intermediateChunk && finalVideoBitRate.HasValue) writer.BitRate = finalVideoBitRate.Value;
                return writer;
            }

            async Task RenderVideoRange(
                string path,
                uint startFrame,
                uint frameCount,
                int renderThreads,
                Action<double, TimeSpan, double, long, long>? rangeProgress = null,
                bool writeToVoid = false,
                int chunkIndex = 0,
                int chunkCount = 1,
                bool intermediateChunk = false,
                RenderClipSession? clipSession = null,
                AudioSampleSource? audioSamples = null)
            {
                var draftClips = clipSession?.Clips ?? DraftImportAndExportHelper.JSONToIClips(timeline, false, bpp);
                var clips = clipSession?.Clips ?? draftClips.Where(c => c.ClipType != ClipMode.AudioClip).ToArray();
                var audioTracks = clipSession is null ? DraftImportAndExportHelper.JSONToISoundTracks(timeline, false).ToList() : new List<ISoundTrack>();
                if (clipSession is null)
                    SoundTrackMetadata.AddMissingLegacyTracks(timeline, draftClips, audioTracks, log: message => Log(message, "warn"), initialize: false);
                if (clips.Length == 0) throw new InvalidOperationException("No video clips in the project.");
                if (clipSession is null)
                    foreach (var clip in clips) clip.ReInit(bpp);
                if (!writeToVoid)
                    Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Environment.CurrentDirectory);
                var builder = writeToVoid
                    ? null
                    : new VideoBuilder(CreateConfiguredWriter(path, intermediateChunk))
                    {
                        EnablePreview = true,
                        minFrameCountToGeneratePreview = 60,
                        PreviewPath = switches.GetValueOrDefault("preview_path"),
                        StartFrame = startFrame,
                        Duration = frameCount,
                        BlockWrite = true,
                        DoGCAfterEachWrite = gcOption > 0,
                        DisposeFrameAfterEachWrite = true
                    };
                if (builder is not null)
                    builder.DiskCacheDirectory = Path.Combine(ProjectCachePaths.GetTemporaryRoot(projectRoot, MauiProgram.CachePath), "RenderingCache");
                var renderer = new Renderer
                {
                    builder = builder,
                    Clips = clips,
                    ClipSession = clipSession,
                    RenderOutputBaseDirectory = projectRoot,
                    EnableRenderOutputs = !writeToVoid,
                    RenderOutputOverrides = renderOutputOverrides,
                    AudioSamples = audioSamples ?? new AudioSampleSource(draftClips, audioTracks.ToArray(), fps, 96000),
                    TargetWidth = width,
                    TargetHeight = height,
                    ProjectRelativeWidth = project.RelativeWidth,
                    ProjectRelativeHeight = project.RelativeHeight,
                    StartFrame = startFrame,
                    Duration = frameCount,
                    SourceFrameRate = Math.Max(1u, project.TargetFrameRate),
                    OutputFrameRate = fps,
                    RenderSkippedFrames = bool.TryParse(switches.GetValueOrDefault("renderSkippedFrames"), out var renderSkippedFrames) && renderSkippedFrames,
                    ChunkIndex = chunkIndex,
                    ChunkCount = Math.Max(1, chunkCount),
                    CompletedFramesBeforeChunk = startFrame,
                    TotalProjectFrames = duration,
                    Use16Bit = bpp == IPicture.PicturePixelMode.UShortPicture,
                    UseHDR = useHdr,
                    MaximumHDRBrightness = maximumHdrBrightness,
                    SDRClipsBrightnessInHDRMode = sdrBrightnessInHdr,
                    GCOption = gcOption,
                    MaxThreads = Math.Max(1, renderThreads),
                    AllowWorkerOversubscription = allowWorkerOversubscription,
                    RenderAheadFrames = int.TryParse(switches.GetValueOrDefault("renderAheadFrames"), out var ahead) ? Math.Max(0, ahead) : 0,
                    EnableMemoryBudget = bool.TryParse(switches.GetValueOrDefault("enableMemoryBudget"), out var budget) && budget,
                    EnableGpuBufferPoolLimit = !bool.TryParse(switches.GetValueOrDefault("enableGpuBufferPoolLimit",
                        RenderSchedulingSettings.EnableGpuBufferPoolLimit.ToString()), out var poolLimit) || poolLimit,
                    GpuBufferPoolMaxBytes = long.TryParse(switches.GetValueOrDefault("gpuBufferPoolMaxBytes"), out var poolBytes)
                        && poolBytes > 0 ? poolBytes : RenderSchedulingSettings.GpuBufferPoolMaxBytes,
                    MaxBufferedBytes = long.TryParse(switches.GetValueOrDefault("maxBufferedBytes"), out var bytes) ? Math.Max(0, bytes) : 0,
                    ReuseDynamicPreviewCache = reuseDynamicPreviewCache,
                    EnableDeferredComposition = deferredComposition,
                    ResumeInterruptedRender = chunkOptions.Resume,
                    RenderResumeSignature = renderResumeSignature,
                    DynamicPreviewCacheProjectRoot = projectRoot,
                    DynamicPreviewCacheProjectWidth = Math.Max(1, project.RelativeWidth),
                    DynamicPreviewCacheProjectHeight = Math.Max(1, project.RelativeHeight),
                    EnableThreadAffinity = affinity,
                    WorkerCPUCoreIndexs = switches.GetValueOrDefault("coreAffinityOverride", "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(c => int.TryParse(c, out var index) && index >= 0).Select(int.Parse).Distinct().ToArray(),
                };
                renderer.OnProgressChanged += (value, eta) =>
                {
                    uint totalOutputFrames = renderer.OutputDuration;
                    rangeProgress?.Invoke(value, eta, renderer.CurrentFps,
                        Math.Clamp((long)renderer.CurrentFinished, 0, totalOutputFrames), totalOutputFrames);
                };
                if (hashPreparationProgress is not null)
                    renderer.OnHashPreparationProgressChanged += hashPreparationProgress;
                RenderDiagnosticSession? diagnosticSession = null;
                RenderDiagnosticOutcome diagnosticOutcome = RenderDiagnosticOutcome.Completed;
                if (!string.IsNullOrWhiteSpace(diagRoot))
                {
                    diagnosticSession = RenderDiagnostics.Start(renderer, new RenderDiagnosticsOptions
                    {
                        ProjectName = project.ProjectName,
                        OutputPath = writeToVoid ? null : path,
                        CaptureFrameStages = true,
                        CaptureProcessStacks = true,
                        CapturePictureLifecycle = true,
                        CaptureLogs = true,
                        ApplicationVersion = Assembly.GetExecutingAssembly()?.GetName()?.Version?.ToString(),
                    });
                }
                try
                {
                    diagnosticSession?.AddMilestone("PrepareRender_Start");
                    renderer.PrepareRender(consoleCancellation.Token);
                    diagnosticSession?.AddMilestone("PrepareRender_End");
                    diagnosticSession?.AddMilestone("GoRender_Start");
                    await renderer.GoRender(consoleCancellation.Token).ConfigureAwait(false);
                    diagnosticSession?.AddMilestone("GoRender_End");
                    if (renderer.Composer is DeferredRenderComposer deferred)
                    {
                        await deferred.WriteVideoAsync(builder, consoleCancellation.Token).ConfigureAwait(false);
                        diagnosticSession?.AddMilestone("DeferredWriteVideo_End");
                    }
                    consoleCancellation.Token.ThrowIfCancellationRequested();
                    if (builder is not null)
                    {
                        builder.Writer.Finish();
                        diagnosticSession?.AddMilestone("WriterFinish_End");
                        builder.Dispose();
                        if (intermediateChunk && renderer.EnableDeferredComposition)
                            completedChunkCleanup[chunkIndex] = renderer.CleanupCreatedDeferredCache;
                    }
                }
                catch (OperationCanceledException) when (consoleCancellation.IsCancellationRequested)
                {
                    diagnosticOutcome = RenderDiagnosticOutcome.Cancelled("Render was canceled.");
                    if (builder is { Disposed: false }) builder.Interrupt();
                    throw;
                }
                catch (Exception ex)
                {
                    diagnosticOutcome = RenderDiagnosticOutcome.Failed(ex);
                    if (builder is { Disposed: false }) builder.Interrupt();
                    throw;
                }
                finally
                {
                    if (diagnosticSession is not null && !string.IsNullOrWhiteSpace(diagRoot))
                    {
                        try
                        {
                            await diagnosticSession.CompleteAsync(diagRoot, diagnosticOutcome).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Log(ex, "Save render diagnostics", nameof(CLIProgram));
                        }
                    }
                    if (clipSession is null)
                        foreach (var clip in draftClips) clip.Dispose();
                    renderer.Composer?.Dispose();
                    renderer.builder = null;
                    foreach (var track in audioTracks) track.Dispose();
                    Console.WriteLine();
                }
            }

            async Task<ChunkRenderCoordinator?> RenderVideo(string path, bool writeToVoid = false)
            {
                bool hasRenderOutputs = timeline.Clips.Any(RenderOutputClip.IsRenderOutput);
                if (!chunkOptions.Enabled || writeToVoid || hasRenderOutputs)
                {
                    if (hasRenderOutputs && chunkOptions.Enabled)
                        Log("Render-output markers disable chunk rendering for this job; falling back to a single render.", "warn");
                    await RenderVideoRange(path, 0, duration, maxThreads,
                        (value, eta, currentFps, completedFrames, totalFrames) => progress?.Invoke(
                            target == "all" ? value * 0.9 : value, eta, currentFps, completedFrames, totalFrames),
                        writeToVoid).ConfigureAwait(false);
                    return null;
                }
                int lastChunkCount = 0;
                var assetFingerprint = FrameHashHelper.CreateRenderResumeSignature(project, timeline,
                    assets.Values.Where(a => a.AssetId is { } id && usedAssetIds.Contains(id)));
                var coordinator = new ChunkRenderCoordinator(
                    projectRoot,
                    duration,
                    fps,
                    Path.GetExtension(path),
                    $"{width}x{height}|{fps}|{pixelFormat}|{output[4]}|bpp={bpp}|bitrate={requestedBitRate}|merge=streamcopy|finalBitrate={finalVideoBitRate}|render=clip-cache|reusePreview={reuseDynamicPreviewCache}|assets={assetFingerprint}|externalSources={projectFrameCut.Render.RPCProtocol.ProjectExternalSourceRuntime.Current.CacheToken}",
                    maxThreads,
                    chunkOptions);
                await coordinator.InitializeAsync(consoleCancellation.Token).ConfigureAwait(false);
                coordinator.OnChunkCompleted += segment =>
                {
                    if (completedChunkCleanup.TryRemove(segment.Index, out var cleanup)) cleanup();
                };
                RenderClipSession? clipSession = null;
                List<ISoundTrack> chunkAudioTracks = [];
                IClip[] chunkAudioClips = [];
                AudioSampleSource? chunkAudioSamples = null;
                try
                {
                    await coordinator.RenderPendingChunksAsync(
                        async (segment, chunkPath, chunkThreads, report, token) =>
                        {
                            if (clipSession is null)
                            {
                                var allClips = DraftImportAndExportHelper.JSONToIClips(timeline, false, bpp);
                                clipSession = new RenderClipSession(allClips.Where(c => c.ClipType != ClipMode.AudioClip).ToArray());
                                chunkAudioClips = allClips.Where(c => c.ClipType == ClipMode.AudioClip).ToArray();
                                chunkAudioTracks = DraftImportAndExportHelper.JSONToISoundTracks(timeline, false).ToList();
                                SoundTrackMetadata.AddMissingLegacyTracks(timeline, allClips, chunkAudioTracks, log: message => Log(message, "warn"), initialize: false);
                                chunkAudioSamples = new AudioSampleSource(allClips, chunkAudioTracks.ToArray(), fps, 96000);
                            }
                            await RenderVideoRange(chunkPath, segment.StartFrame, segment.Duration, chunkThreads,
                                (value, eta, currentFps, _, _) => report(value, eta, currentFps),
                                chunkIndex: segment.Index, chunkCount: coordinator.ChunkCount, intermediateChunk: true,
                                clipSession: clipSession, audioSamples: chunkAudioSamples).ConfigureAwait(false);
                        },
                        state =>
                        {
                            double value = state.GlobalProgress * (target == "all" ? 0.8 : 0.85);
                            progress?.Invoke(value, state.EstimatedRemaining, state.FramesPerSecond, state.CompletedFrames, duration);
                            if (lastChunkCount != state.ChunkCount)
                            {
                                lastChunkCount = state.ChunkCount;
                                Console.WriteLine($"Rendering finished {state.ChunkCount} chunk(s).");
                            }
                        },
                        consoleCancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    clipSession?.Dispose();
                    foreach (var track in chunkAudioTracks) track.Dispose();
                    foreach (var clip in chunkAudioClips) clip.Dispose();
                }
                stageChanged?.Invoke("MergeChunks");
                IClip[] audioClips = [];
                List<ISoundTrack> tracks = [];
                try
                {
                    if (target == "all")
                    {
                        audioClips = DraftImportAndExportHelper.JSONToIClips(timeline, false, IPicture.PicturePixelMode.BytePicture);
                        tracks = DraftImportAndExportHelper.JSONToISoundTracks(timeline).ToList();
                        SoundTrackMetadata.AddMissingLegacyTracks(timeline, audioClips.Where(c => c.ClipType is ClipMode.AudioClip or ClipMode.VideoClip).ToArray(),
                            tracks, log: message => Log(message, "warn"));
                    }
                    string merged = await coordinator.MergeAsync(
                        (mergeProgress, mergeEta) => progress?.Invoke(
                            (target == "all" ? 0.8 : 0.85) + mergeProgress * (target == "all" ? 0.2 : 0.15), mergeEta, 0, duration, duration),
                        consoleCancellation.Token,
                        tracks.Count > 0 ? new AudioComposer<float> { Clips = audioClips, SoundTracks = tracks.ToArray() } : null).ConfigureAwait(false);
                    await ChunkRenderCoordinator.PublishAsync(merged, path, consoleCancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    foreach (var clip in audioClips) clip.Dispose();
                    foreach (var track in tracks) track.Dispose();
                }
                return coordinator;
            }

            void RenderAudio(string path)
            {
                var clips = DraftImportAndExportHelper.JSONToIClips(timeline, false, IPicture.PicturePixelMode.BytePicture);
                var tracks = DraftImportAndExportHelper.JSONToISoundTracks(timeline).ToList();
                SoundTrackMetadata.AddMissingLegacyTracks(timeline, clips, tracks, log: message => Log(message, "warn"));
                if (tracks.Count == 0)
                {
                    foreach (var clip in clips) clip.Dispose();
                    return;
                }
                using var writer = new AudioWriter(path, 96000, 2, "pcm_s16le");
                new AudioComposer<float> { Clips = clips, SoundTracks = tracks.ToArray(), Writer = writer }.Compose(fps, 96000, 2, 4096, consoleCancellation.Token);
                writer.Finish();
                foreach (var clip in clips) clip.Dispose();
                foreach (var track in tracks) track.Dispose();
            }

            switch (target)
            {
                case "video":
                    {
                        var chunkJob = await RenderVideo(outputPath);
                        if (chunkJob is null && finalVideoBitRate is long bitRate)
                            VideoResizer.ReencodeToBitRate(outputPath, outputPath, output[4], bitRate, consoleCancellation.Token);
                        if (chunkJob is not null && !chunkOptions.KeepChunkFiles) chunkJob.Cleanup();
                        break;
                    }
                case "void": await RenderVideo(outputPath, writeToVoid: true); break;
                case "audio": RenderAudio(outputPath); break;
                case "all":
                    if (chunkOptions.Enabled)
                    {
                        var job = await RenderVideo(outputPath);
                        if (job is not null && !chunkOptions.KeepChunkFiles) job.Cleanup();
                        break;
                    }
                    var video = Path.Combine(tempPath, $"{project.ProjectName}_Intermediate_{DateTime.Now:yyyyMMdd_HHmmss}{Path.GetExtension(outputPath)}");
                    var audio = Path.Combine(tempPath, $"{project.ProjectName}_Intermediate_{DateTime.Now:yyyyMMdd_HHmmss}.wav");
                    await RenderVideo(video);
                    progress?.Invoke(0.92, TimeSpan.Zero, 0, duration, duration);
                    stageChanged?.Invoke("ComposeAudio");
                    RenderAudio(audio);
                    progress?.Invoke(0.97, TimeSpan.Zero, 0, duration, duration);
                    stageChanged?.Invoke("FinalEncoding");
                    if (File.Exists(audio) || finalVideoBitRate.HasValue)
                        VideoAudioMuxer.MuxFromFiles(video, audio, outputPath, true,
                            finalVideoBitRate: finalVideoBitRate, videoEncoder: output[4], cancellationToken: consoleCancellation.Token);
                    else
                        await ChunkRenderCoordinator.PublishAsync(video, outputPath, consoleCancellation.Token).ConfigureAwait(false);
                    File.Delete(video);
                    File.Delete(audio);
                    break;
                default: throw new ArgumentException($"Unknown target '{target}'.");
            }
            Environment.SetEnvironmentVariable("projectFrameCut_LastOutput", outputPath, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("projectFrameCut_RenderFinished", "1", EnvironmentVariableTarget.Process);
            return 0;
        }

        private static ChunkRenderOptions ParseChunkRenderOptions(ConcurrentDictionary<string, string> switches, int frameRate)
        {
            bool enabled = bool.TryParse(switches.GetValueOrDefault("chunkRender", "false"), out var chunkRender) && chunkRender;
            bool resume = !bool.TryParse(switches.GetValueOrDefault("chunkResume", "true"), out var chunkResume) || chunkResume;
            bool keepFiles = bool.TryParse(switches.GetValueOrDefault("chunkKeepFiles", "false"), out var chunkKeepFiles) && chunkKeepFiles;
            uint? frames = null;
            double? seconds = null;
            if (switches.TryGetValue("chunkFrames", out var chunkFramesText))
            {
                if (!uint.TryParse(chunkFramesText, out var parsedFrames) || parsedFrames == 0)
                    throw new ArgumentException("-chunkFrames must be a positive integer.");
                frames = parsedFrames;
            }
            if (switches.TryGetValue("chunkSeconds", out var chunkSecondsText))
            {
                if (!double.TryParse(chunkSecondsText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedSeconds)
                    || parsedSeconds <= 0 || double.IsNaN(parsedSeconds) || double.IsInfinity(parsedSeconds))
                    throw new ArgumentException("-chunkSeconds must be a positive finite number.");
                seconds = parsedSeconds;
            }
            if (frames.HasValue && seconds.HasValue)
                throw new ArgumentException("Specify only one of -chunkFrames and -chunkSeconds.");
            if (enabled && !frames.HasValue && !seconds.HasValue)
                frames = checked((uint)Math.Max(1, frameRate) * 60u);
            return new ChunkRenderOptions
            {
                Enabled = enabled,
                ChunkFrames = frames,
                ChunkSeconds = seconds,
                Resume = resume,
                KeepChunkFiles = keepFiles
            };
        }

        private static IReadOnlyDictionary<Guid, RenderOutputRequest>? ParseRenderOutputs(
            ConcurrentDictionary<string, string> switches)
        {
            if (!switches.TryGetValue("outputs", out var encoded) || string.IsNullOrWhiteSpace(encoded)) return null;
            string json;
            try { json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
            catch (FormatException) { json = encoded; }
            var outputs = JsonSerializer.Deserialize<List<RenderOutputRequest>>(json)
                ?? throw new ArgumentException("-outputs contains invalid JSON.");
            var result = new Dictionary<Guid, RenderOutputRequest>();
            foreach (var output in outputs)
            {
                if (output.OutputId == Guid.Empty) throw new ArgumentException("-outputs entries require a non-empty output id.");
                if (string.IsNullOrWhiteSpace(output.OutputPath)) throw new ArgumentException($"-outputs entry {output.OutputId} requires an output path.");
                if (!result.TryAdd(output.OutputId, output))
                    throw new ArgumentException($"-outputs contains duplicate output id {output.OutputId}.");
            }
            return result;
        }

        private static void ConfigureHardwareAcceleration(ConcurrentDictionary<string, string> switches)
        {
            bool hwAccelDecode = bool.TryParse(
                switches.GetValueOrDefault("preferHwAccelDecoder", "false"),
                out var hwAccelDecodeValue) && hwAccelDecodeValue;
            bool hwAccelEncode = bool.TryParse(
                switches.GetValueOrDefault("preferHwAccelEncoder", "false"),
                out var hwAccelEncodeValue)
                && hwAccelEncodeValue
                && !OperatingSystem.IsAndroid()
                && !OperatingSystem.IsIOS();

            InternalPluginBase.HWAccelDecodeOptionGetter = new(() => hwAccelDecode);
            InternalPluginBase.HWAccelEncodeOptionGetter = new(() => hwAccelEncode);
        }

        private static bool TryGetRenderRpcOptions(
            ConcurrentDictionary<string, string> switches,
            out CliRenderRpcOptions options)
        {
            options = default;
            var transport = "named-pipe";
            if (!switches.TryGetValue("rpcPipe", out var endpoint) || string.IsNullOrWhiteSpace(endpoint))
            {
                if (switches.TryGetValue("rpcSocket", out endpoint) && !string.IsNullOrWhiteSpace(endpoint))
                    transport = "unix-socket";
                else if (switches.TryGetValue("rpcLoopbackReadyFile", out endpoint) && !string.IsNullOrWhiteSpace(endpoint))
                    transport = "loopback";
                else return false;
            }
            if (!switches.TryGetValue("rpcToken", out var token) || string.IsNullOrWhiteSpace(token)) return false;
            if (!switches.TryGetValue("jobId", out var jobText) || !Guid.TryParse(jobText, out var jobId)) return false;
            options = new CliRenderRpcOptions(endpoint, token, jobId, transport);
            return true;
        }

        private static async Task<int> RunRpcRenderAsync(
            ConcurrentDictionary<string, string> switches,
            string dataRoot,
            CliRenderRpcOptions options)
        {
            ConfigureHardwareAcceleration(switches);
            var projectRoot = switches.GetValueOrDefault("project", string.Empty);
            var outputPath = switches.GetValueOrDefault("output", string.Empty);
            var projectName = switches.GetValueOrDefault("projectName", Path.GetFileName(projectRoot));
            var background = bool.TryParse(switches.GetValueOrDefault("background", "false"), out var parsedBackground) && parsedBackground;
            using var renderCancellation = new CancellationTokenSource();
            using var serverCancellation = new CancellationTokenSource();
            var service = new CliRenderJobRpcService(
                options.JobId, projectRoot, projectName, outputPath, background,
                dataRoot, renderCancellation, serverCancellation);
            var serverTask = options.Transport switch
            {
                "unix-socket" => new UnixSocketRenderServer(service).RunAsync(options.Endpoint, options.Token, serverCancellation.Token),
                "loopback" => new UnixSocketRenderServer(service).RunLoopbackAsync(options.Token, port =>
                {
                    File.WriteAllText(options.Endpoint + ".tmp", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    File.Move(options.Endpoint + ".tmp", options.Endpoint, overwrite: true);
                }, serverCancellation.Token),
                _ => new NamedPipeRenderServer(service).RunAsync(options.Endpoint, options.Token, cancellationToken: serverCancellation.Token),
            };
            if (serverTask.IsFaulted) await serverTask.ConfigureAwait(false);

            var exitCode = await service.RunAsync(async (progress, stageChanged, hashPreparationProgress, cancellationToken) =>
            {
                InitializeCliRenderRuntime(dataRoot, switches);
                return await RunRenderPipelineAsync(switches, cancellationToken, progress, stageChanged, hashPreparationProgress).ConfigureAwait(false);
            }).ConfigureAwait(false);

            // Give the GUI enough time to observe the terminal state. A foreground
            // client asks the service to stop immediately after receiving it; a
            // detached background render exits on its own after the grace period.
            try { await Task.Delay(TimeSpan.FromSeconds(30), serverCancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            serverCancellation.Cancel();
            try { await serverTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            return exitCode;
        }

        private readonly record struct CliRenderRpcOptions(string Endpoint, string Token, Guid JobId, string Transport);

        private sealed class CliRenderJobRpcService : IRenderService
        {
            private static readonly long ProgressPublishIntervalTicks = Math.Max(1, Stopwatch.Frequency / 4);
            private readonly object _gate = new();
            private readonly object _persistGate = new();
            private readonly string _statePath;
            private readonly CancellationTokenSource _renderCancellation;
            private readonly CancellationTokenSource _serverCancellation;
            private RenderJob _job;
            private long _nextProgressPublishTimestamp;
            private long _jobRevision;
            private long _lastPersistedRevision;
            private int _progressPublishInProgress;

            public CliRenderJobRpcService(
                Guid jobId, string projectRoot, string projectName, string outputPath,
                bool background, string dataRoot, CancellationTokenSource renderCancellation,
                CancellationTokenSource serverCancellation)
            {
                _renderCancellation = renderCancellation;
                _serverCancellation = serverCancellation;
                _statePath = Path.Combine(dataRoot, "RenderJobs", $"cli-{jobId:N}.json");
                _job = new RenderJob
                {
                    JobId = jobId,
                    State = RenderJobState.Queued,
                    ProjectRoot = projectRoot,
                    ProjectName = projectName,
                    OutputPath = outputPath,
                    Background = background,
                    Stage = "Render",
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow,
                };
                _jobRevision = 1;
                Persist(CaptureForPersistence());
            }

            public async Task<int> RunAsync(Func<Action<double, TimeSpan, double, long, long>, Action<string>, Action<long, long>, CancellationToken, Task<int>> render)
            {
                Update(job => job.State = RenderJobState.Running);
                PublishProgress(force: true);
                try
                {
                    var result = await render((progress, eta, fps, completedFrames, totalFrames) =>
                    {
                        if (!UpdateProgress(progress, eta, fps, completedFrames, totalFrames)) return;
                        if (!TryReserveProgressPublish()) return;
                        QueueProgressPublish();
                    }, UpdateStage, UpdateHashPreparationProgress, _renderCancellation.Token).ConfigureAwait(false);
                    if (result != 0) throw new InvalidOperationException($"CLI renderer exited with code {result}.");
                    Update(job =>
                    {
                        job.State = RenderJobState.Completed;
                        job.Progress = 1;
                        job.CompletedFrames = job.TotalFrames;
                        job.EstimatedRemainingTicks = 0;
                    });
                    PublishCompletion();
                    return 0;
                }
                catch (OperationCanceledException)
                {
                    Update(job => job.State = RenderJobState.Canceled);
                    PublishCompletion();
                    return 255;
                }
                catch (Exception ex)
                {
                    Log(ex, $"CLI render job {_job.JobId}");
                    Update(job =>
                    {
                        job.State = RenderJobState.Failed;
                        job.Error = new RemoteError(ex);
                    });
                    PublishCompletion();
                    return 1;
                }
            }

            public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
            {
                if (request.ProtocolVersion < RenderProtocol.MinimumSupportedVersion || request.ProtocolVersion > RenderProtocol.CurrentVersion)
                    return ValueTask.FromResult(Failure(request, RenderErrorCode.ProtocolMismatch, $"Unsupported render protocol version {request.ProtocolVersion}."));

                try
                {
                    var response = request.Operation switch
                    {
                        RenderOperation.GetCapabilities => Success(request, new RenderCapabilities
                        {
                            ProtocolVersion = RenderProtocol.CurrentVersion,
                            MinimumProtocolVersion = RenderProtocol.MinimumSupportedVersion,
                            BackendVersion = typeof(CLIProgram).Assembly.GetName().Version?.ToString() ?? "unknown",
                            Operations = [nameof(RenderOperation.GetCapabilities), nameof(RenderOperation.GetJobStatus), nameof(RenderOperation.CancelJob), nameof(RenderOperation.ListRenderJobs), nameof(RenderOperation.CloseProject)],
                            Features = ["cli-render", "named-pipe", "render-jobs"],
                        }),
                        RenderOperation.GetJobStatus => GetJobResponse(request),
                        RenderOperation.CancelJob => CancelJobResponse(request),
                        RenderOperation.ListRenderJobs => Success(request, new List<RenderJob> { Snapshot() }),
                        RenderOperation.CloseProject => CloseResponse(request),
                        _ => Failure(request, RenderErrorCode.Unsupported, $"Operation '{request.Operation}' is not supported by a CLI render worker."),
                    };
                    return ValueTask.FromResult(response);
                }
                catch (Exception ex)
                {
                    return ValueTask.FromResult(Failure(request, RenderErrorCode.BackendFailure, ex));
                }
            }

            private RenderResponseEnvelope GetJobResponse(RenderRequestEnvelope request)
            {
                var requested = RenderRpcSerializer.Deserialize<JobRequest>(request.Payload);
                return requested.JobId == _job.JobId
                    ? Success(request, Snapshot())
                    : Failure(request, RenderErrorCode.SessionNotFound, $"Render job '{requested.JobId}' was not found.");
            }

            private RenderResponseEnvelope CancelJobResponse(RenderRequestEnvelope request)
            {
                var requested = RenderRpcSerializer.Deserialize<JobRequest>(request.Payload);
                if (requested.JobId != _job.JobId)
                    return Failure(request, RenderErrorCode.SessionNotFound, $"Render job '{requested.JobId}' was not found.");
                _renderCancellation.Cancel();
                return Success(request, Snapshot());
            }

            private RenderResponseEnvelope CloseResponse(RenderRequestEnvelope request)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    _serverCancellation.Cancel();
                });
                return Success(request, new EmptyResponse());
            }

            private void Update(Action<RenderJob> update)
            {
                lock (_gate)
                {
                    update(_job);
                    _job.UpdatedAtUtc = DateTime.UtcNow;
                    _jobRevision++;
                }
            }

            private bool UpdateProgress(double progress, TimeSpan eta, double fps, long completedFrames, long totalFrames)
            {
                lock (_gate)
                {
                    if (_job.State != RenderJobState.Running) return false;
                    _job.Progress = Math.Clamp(progress, 0, 1);
                    _job.EstimatedRemainingTicks = Math.Max(0, eta.Ticks);
                    _job.CurrentFps = Math.Max(0, fps);
                    _job.TotalFrames = Math.Max(0, totalFrames);
                    _job.CompletedFrames = Math.Clamp(completedFrames, 0, _job.TotalFrames);
                    _job.UpdatedAtUtc = DateTime.UtcNow;
                    _jobRevision++;
                    return true;
                }
            }

            private void UpdateHashPreparationProgress(long completed, long total)
            {
                Update(job =>
                {
                    job.HashPreparationCompleted = completed;
                    job.HashPreparationTotal = total;
                });
                if (completed == 0 || completed >= total)
                    PublishProgress(force: true);
                else if (TryReserveProgressPublish())
                    QueueProgressPublish();
            }

            private void UpdateStage(string stage)
            {
                Update(job => job.Stage = stage);
                PublishProgress(force: true);
            }

            private RenderJob Snapshot()
            {
                lock (_gate) return RenderRpcSerializer.Clone(_job);
            }

            private PersistedJobSnapshot CaptureForPersistence()
            {
                lock (_gate) return new(RenderRpcSerializer.Clone(_job), _jobRevision);
            }

            private bool TryReserveProgressPublish()
            {
                var now = Stopwatch.GetTimestamp();
                var next = Volatile.Read(ref _nextProgressPublishTimestamp);
                if (now < next) return false;
                return Interlocked.CompareExchange(
                    ref _nextProgressPublishTimestamp,
                    now + ProgressPublishIntervalTicks,
                    next) == next;
            }

            private void Persist(PersistedJobSnapshot snapshot)
            {
                lock (_persistGate)
                {
                    // A slower, older write must never overwrite a newer terminal
                    // state when progress callbacks overlap on render workers.
                    if (snapshot.Revision < _lastPersistedRevision) return;
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
                        var temp = _statePath + ".tmp";
                        File.WriteAllText(temp, JsonSerializer.Serialize(snapshot.Job));
                        File.Move(temp, _statePath, overwrite: true);
                        _lastPersistedRevision = snapshot.Revision;
                    }
                    catch (Exception ex) { Log(ex, "Persist CLI render job"); }
                }
            }

            private void PublishProgress(bool force)
            {
                var snapshot = CaptureForPersistence();
                Persist(snapshot);
                try { RenderCompletionNotifier.NotifyProgress(snapshot.Job, force); }
                catch (Exception ex) { Log(ex, "CLI render progress notification"); }
            }

            private void QueueProgressPublish()
            {
                if (Interlocked.CompareExchange(ref _progressPublishInProgress, 1, 0) != 0) return;
                _ = Task.Run(() =>
                {
                    try { PublishProgress(force: false); }
                    catch (Exception ex) { Log(ex, "Publish CLI render progress"); }
                    finally { Volatile.Write(ref _progressPublishInProgress, 0); }
                });
            }

            private void PublishCompletion()
            {
                var snapshot = CaptureForPersistence();
                Persist(snapshot);
                try { RenderCompletionNotifier.Notify(snapshot.Job); }
                catch (Exception ex) { Log(ex, "CLI render completion notification"); }
            }

            private readonly record struct PersistedJobSnapshot(RenderJob Job, long Revision);

            private static RenderResponseEnvelope Success<T>(RenderRequestEnvelope request, T payload) => new()
            {
                RequestId = request.RequestId,
                Payload = RenderRpcSerializer.Serialize(payload),
            };

            private static RenderResponseEnvelope Failure(RenderRequestEnvelope request, RenderErrorCode code, string message, string details = "") => new()
            {
                RequestId = request.RequestId,
                Error = new RemoteError { Code = code, Message = message, Details = details },
            };

            private static RenderResponseEnvelope Failure(RenderRequestEnvelope request, RenderErrorCode code, Exception exception) => new()
            {
                RequestId = request.RequestId,
                Error = new RemoteError(exception, code),
            };
        }

        #endregion

        #region rpc
        private static async Task<int> RunRpcRequestAsync(string[] args)
        {
            if (args.Any(IsHelpOption)) { WriteRpcRequestHelp(); return 0; }
            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += cancel;
            string? path = null;
            ExternalRpcRequest? request = null;
            Exception? readError = null;
            var stage = "load_key";
            var wait = args.Any(a => a.Equals("--wait", StringComparison.OrdinalIgnoreCase));

            int WriteFailure(string status, int exitCode, RemoteError error)
            {
                Console.Error.WriteLine(JsonSerializer.Serialize(new
                {
                    status,
                    stage,
                    requestId = request?.RequestId,
                    clientId = request?.ClientId,
                    serviceId = request?.ServiceId,
                    requestPath = path,
                    expiresAt = request?.ExpiresAt,
                    error,
                    responseReadError = readError is null ? null : new RemoteError(readError),
                }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
                return exitCode;
            }

            try
            {
                using var rsa = RSA.Create();
                var publicKeyPath = GetOption(args, "publicKey", false);
                var privateKeyPath = GetOption(args, "privateKey", false);
                var clientIdText = GetOption(args, "clientId", false);
                var persistent = clientIdText is not null;
                if (persistent)
                {
                    if (!Guid.TryParse(clientIdText, out _)) throw new ArgumentException("--clientId must be a GUID.");
                    if (privateKeyPath is null) throw new ArgumentException("Persistent RPC requests require --privateKey=<private PEM file>.");
                    if (publicKeyPath is not null) throw new ArgumentException("Do not supply --publicKey with --privateKey.");
                    rsa.ImportFromPem(File.ReadAllText(privateKeyPath));
                }
                else
                {
                    if (privateKeyPath is not null) throw new ArgumentException("--privateKey requires --clientId.");
                    if (wait && publicKeyPath is not null) throw new ArgumentException("One-time --wait generates its own in-memory key; do not supply --publicKey.");
                    if (!wait && publicKeyPath is null) throw new ArgumentException("Supply --publicKey=<public PEM file> or --wait.");
                    if (publicKeyPath is null) rsa.KeySize = 3072;
                    else rsa.ImportFromPem(File.ReadAllText(publicKeyPath));
                }
                stage = "validate_request";
                var seconds = int.Parse(GetOption(args, "timeout", false) ?? "300");
                if (seconds < 5 || seconds > 3600) throw new ArgumentException("--timeout must be 5-3600 seconds.");
                request = new ExternalRpcRequest
                {
                    Version = persistent ? 2 : 1,
                    Mode = persistent ? "persistent" : "one-time",
                    ClientId = persistent ? Guid.Parse(clientIdText!) : Guid.Empty,
                    ServiceId = persistent ? GetOption(args, "service", false) ?? "rpc" : "",
                    LaunchClient = persistent && args.Any(a => a.Equals("--launch", StringComparison.OrdinalIgnoreCase)),
                    AppName = GetOption(args, "name", false) ?? "",
                    Author = GetOption(args, "author", false) ?? "",
                    Purpose = GetOption(args, "purpose", false) ?? "",
                    PublicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()),
                    AdditionalSids = args.Where(a => a.StartsWith("--addSID=", StringComparison.OrdinalIgnoreCase)).Select(a => a[9..]).ToArray(),
                    ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds),
                };
                if (persistent) request.Sign(rsa);
                request.Validate();
                stage = "check_project";
                var directory = Path.GetFullPath(GetOption(args, "requestDir", false) ?? Path.Combine(AppDataPath, "RpcRequest"));
                path = Path.Combine(directory, $"{request.RequestId:N}.json");
                var dataRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory))!;
                ExternalRpcPipeSettings.EnsureAllowed(dataRoot);
#if WINDOWS
                if (WinUI.App.IsPackaged())
                {
                    var currentProjectPath = Platforms.Windows.WindowsPluginIsolationPlatform.CurrentProjectDirectory;
                    if (!Directory.Exists(currentProjectPath))
                        return WriteFailure("failed", 1, new RemoteError
                        {
                            Code = RenderErrorCode.ProjectNotFound,
                            Message = "No local project is open in projectFrameCut. Open a local project before requesting external RPC authorization.",
                            Details = $"Current project directory does not exist: {currentProjectPath}",
                            Retryable = true,
                        });
                }
#endif
                stage = "submit_request";
                Directory.CreateDirectory(directory);
                var temporary = path + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(request), cancellation.Token).ConfigureAwait(false);
                    File.Move(temporary, path);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                if (!wait)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { request.RequestId, Path = path }));
                    return 0;
                }
                stage = "wait_for_response";
                while (DateTimeOffset.UtcNow < request.ExpiresAt)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    ExternalRpcRequest? response = null;
                    try
                    {
                        response = ExternalRpcRequest.ReadFile(path, maxLength: 1024 * 1024);
                        readError = null;
                    }
                    catch (Exception ex) when (ex is IOException or JsonException) { readError = ex; }
                    if (response is not null)
                    {
                        if (response.RequestId != request.RequestId || response.PublicKey != request.PublicKey)
                            throw new ArgumentException("RPC response does not match the request.");
                        if (response.Status == "approved")
                        {
                            stage = "decrypt_response";
                            var connection = JsonSerializer.Deserialize<ExternalRpcConnection>(rsa.Decrypt(
                                Convert.FromBase64String(response.EncryptedConnection), RSAEncryptionPadding.OaepSHA256))
                                ?? throw new ArgumentException("Empty RPC connection.");
                            static string PipeToken(string name)
                            {
                                if (!name.StartsWith(RenderProtocol.AdditionalPipePrefix, StringComparison.Ordinal)) return "";
                                var value = name[RenderProtocol.AdditionalPipePrefix.Length..];
                                foreach (var suffix in new[] { RenderProtocol.EditingPipeSuffix, RenderProtocol.RenderingPipeSuffix })
                                    if (value.EndsWith(suffix, StringComparison.Ordinal))
                                    {
                                        value = value[..^suffix.Length];
                                        break;
                                    }
                                return value;
                            }
                            var pipeToken = connection.Token;
                            bool oneTimeRenderingOnly = request.ServiceId == "" && connection.ServiceId == "rendering";
                            if (connection.RequestId != request.RequestId || pipeToken.Length != 64 ||
                                !pipeToken.All(Uri.IsHexDigit) || PipeToken(connection.PipeName) != pipeToken ||
                                connection.ClientId != request.ClientId ||
                                connection.ServiceId != request.ServiceId && !oneTimeRenderingOnly)
                                throw new ArgumentException("Invalid RPC connection response.");
                            Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "success", connection }));
                            return 0;
                        }
                        if (response.Status != "pending")
                        {
                            return WriteFailure(response.Status, response.Status == "denied" ? 3 : response.Status == "expired" ? 4 : 1,
                                response.Error ?? new RemoteError
                                {
                                    Code = response.Status is "denied" or "disabled" ? RenderErrorCode.Unauthorized
                                        : response.Status == "expired" ? RenderErrorCode.Canceled : RenderErrorCode.BackendFailure,
                                    Message = $"RPC request ended with status '{response.Status}', but the server did not provide error details.",
                                });
                        }
                    }
                    await Task.Delay(250, cancellation.Token).ConfigureAwait(false);
                }
                return WriteFailure("timeout", 4, new RemoteError
                {
                    Code = RenderErrorCode.Canceled,
                    Message = "Timed out waiting for RPC authorization. Open a local project in projectFrameCut and ensure it uses the same request directory.",
                    Retryable = true,
                });
            }
            catch (OperationCanceledException ex) { return WriteFailure("canceled", 130, new RemoteError(ex, RenderErrorCode.Canceled)); }
            catch (Exception ex)
            {
                Log(ex, $"External RPC request failed at {stage}");
                return WriteFailure("failed", ex is ArgumentException or FormatException ? 2 : 1,
                    new RemoteError(ex, ex is ArgumentException or FormatException ? RenderErrorCode.InvalidRequest
                        : ex is UnauthorizedAccessException ? RenderErrorCode.Unauthorized : RenderErrorCode.BackendFailure));
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
                if (wait && path is not null)
                {
                    try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        #endregion

        #region misc

        private static readonly object RenderRuntimeInitialization = new();

        internal static void InitializeRenderRuntime(string dataRoot, string ffmpegRoot = "", bool loadRenderPlugins = true,
            bool requireFFmpeg = false)
        {
            lock (RenderRuntimeInitialization)
                InitializeRenderRuntimeCore(dataRoot, ffmpegRoot, loadRenderPlugins, requireFFmpeg);
        }

        private static void InitializeRenderRuntimeCore(string dataRoot, string ffmpegRoot, bool loadRenderPlugins, bool requireFFmpeg)
        {
            projectFrameCut.Render.Text.TextStylePronunciation.DictionaryDirectory = Path.Combine(dataRoot, "JapaneseDictionary");
            SettingsManager.InitializeReadOnly(dataRoot);
            ProjectExternalSourceService.InitializeRuntime(dataRoot);
            PluginManager.ProjectPluginLoader = async (projectRoot, project, cancellationToken) =>
            {
                var result = await ProjectPluginService.LoadProjectPluginsAsync(projectRoot, project, _ => Task.FromResult(false), cancellationToken);
                if (result.Failed.Count > 0)
                    throw new InvalidOperationException("Project plugins failed to load: " + string.Join("; ", result.Failed.Select(x => $"{x.Key}: {x.Value}")));
            };
            PluginManager.ProjectPluginUnloader = ProjectPluginService.UnloadProjectPluginsAsync;
            bool initializePlugins = !PluginManager.Inited;
            if (initializePlugins)
            {
                MauiProgram.SetRenderDataRoot(dataRoot);
                if (GlobalPluginHelper.PluginsDataRootPath is null)
                    GlobalPluginHelper.PluginsDataRootPath = Path.Combine(dataRoot, "Plugins");
                if (GlobalPluginHelper.CacheRootPath is null)
                    GlobalPluginHelper.CacheRootPath = AppCachePath;
                if (GlobalPluginHelper.PluginGetter is null)
                    PluginManager.InitGlobalGetter();
                Log($"[Render] Plugin data directory: '{GlobalPluginHelper.PluginsDataRootPath}'.");
                PluginManager.Init(
                [
#if !WINDOWS || HEADLESS
                    new InternalPluginBase(),
#elif WINDOWS // TTS requires the Windows application plugin, which inherits the internal plugin.
                    new projectFrameCut.ApplicationPluginBase.InternalApplicationPluginBase(),
#endif
#if WINDOWS || ANDROID || iDevices || LINUX
                    new projectFrameCut.Render.HwAccelEngine.HwAccelEnginePlugin(),
#elif ANDROID_WORKER
                    new Platforms.Headless.AndroidGpu.AndroidWorkerGpuPlugin(),
#elif HEADLESS
                    new Platforms.Headless.ILGPUPlugin(),
#endif
                ]);
            }
            EffectHelper.ForcePreferToType = SettingsManager.IsBoolSettingTrue("render_forceImpType_ForceHwAccel")
                ? EffectImplementType.HwAcceleration
                : SettingsManager.IsBoolSettingTrue("render_forceImpType_ForceIPicture") ? EffectImplementType.IPicture : null;
            EffectHelper.DefaultImplementsType = new();
            try
            {
                var path = Path.Combine(dataRoot, "EffectImplement.json");
                if (File.Exists(path))
                    EffectHelper.DefaultImplementsType = JsonSerializer.Deserialize<Dictionary<string, EffectImplementType>>(File.ReadAllText(path)) ?? new();
            }
            catch (Exception ex) { Log(ex, "Load render effect implementation preferences"); }
            var resizeType = EffectHelper.ForcePreferToType
                ?? (SettingsManager.IsBoolSettingTrueOrDefault("render_preferHwAccelResizeProvider", true)
                    ? EffectImplementType.HwAcceleration : EffectImplementType.IPicture);
            Drawing.Processing.Resizing.PictureResizer.Default = new EffectPictureResizer(resizeType);
            IPicture.AllowPixelModeDowngrade = !SettingsManager.IsBoolSettingTrue("render_DisallowPictureModeDowngrade");
            ClassicOverlayMixture.EnableApproximatePath = SettingsManager.IsBoolSettingTrue("render_preferApproximateMixture");
            HwAccelPictureSession.DefaultEnableBufferPoolLimit = RenderSchedulingSettings.EnableGpuBufferPoolLimit;
            HwAccelPictureSession.DefaultBufferPoolMaxBytes = RenderSchedulingSettings.GpuBufferPoolMaxBytes;
            IVectorContentClip.GlobalDefaultAntiAliasMode = SettingsManager.GetSetting("render_preferredAntiAliasMode", "ssaa4x") switch
            {
                "ssaa8x" => AntiAliasMode.SSAA8x,
                "ssaa4x" => AntiAliasMode.SSAA4x,
                "ssaa2x" => AntiAliasMode.SSAA2x,
                _ => AntiAliasMode.None,
            };
            IVectorContentClip.GlobalDefaultRasterizer = SettingsManager.IsBoolSettingTrueOrDefault("render_enableHwAccelRasterizer", true)
                ? new Render.HwAccelEngine.VectorRasterizer.VectorToPictureHwAccel()
                : new Render.RenderAPIBase.VectorContent.CpuVectorPictureRasterizer();
            EffectHelper.InvalidateImplementations();
            Log($"[Render] Effect preference: {EffectHelper.ForcePreferToType?.ToString() ?? "per effect"}, configured defaults: {EffectHelper.DefaultImplementsType.Count}, resize: {resizeType}, vector rasterizer: {IVectorContentClip.GlobalDefaultRasterizer.GetType().Name}.");
            FFmpeg.AutoGen.DynamicallyLoadedBindings.EnableAutoInitialization = false;
            if (!ffmpeg.Ready)
            {
                try
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(ffmpegRoot) && Directory.Exists(ffmpegRoot))
                        {
                            ffmpeg.RootPath = ffmpegRoot;
                            Log($"Using FFmpeg libraries from command line argument, path:{ffmpegRoot}");
                        }
#if WINDOWS || ANDROID
                        else if (SettingsManager.IsBoolSettingTrue("PluginProvidedFFmpeg_Enable"))
                        {

#if WINDOWS
                            string? nativeLibDirOverride = null;
                            var pluginId = SettingsManager.GetSetting("PluginProvidedFFmpeg_PluginID", "");
                            if (pluginId == "external")
                            {
                                var ffmpegPath = SettingsManager.GetSetting("PluginProvidedFFmpeg_LibPath", "");
                                if (!string.IsNullOrWhiteSpace(ffmpegPath) && Directory.Exists(ffmpegPath))
                                {
                                    Log($"Using external FFmpeg libraries, path:{ffmpegPath}");
                                    nativeLibDirOverride = ffmpegPath;
                                }
                                else
                                {
                                    Log($"PluginProvidedFFmpeg_Enable is true, but invalid path provided:{ffmpegPath}");
                                }
                            }
                            else if (!PluginManager.LoadedPlugins.TryGetValue(pluginId, out var value))
                            {
                                Log($"PluginProvidedFFmpeg_Enable is true, but plugin {pluginId} is not loaded.");
                            }
                            else
                            {
                                var ffmpegPath = Path.Combine(AppDataPath, "Plugins", value.PluginID, "FFmpeg", "windows");
                                if (!string.IsNullOrWhiteSpace(ffmpegPath) && Directory.Exists(ffmpegPath))
                                {
                                    Log($"Using FFmpeg libraries provided by plugin {pluginId}, path:{ffmpegPath}");
                                    nativeLibDirOverride = ffmpegPath;
                                }
                                else
                                {
                                    Log($"PluginProvidedFFmpeg_Enable is true, but plugin {pluginId} provided invalid path:{ffmpegPath}");
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(nativeLibDirOverride) && Directory.Exists(nativeLibDirOverride))
                            {
                                ffmpeg.RootPath = nativeLibDirOverride;
                            }
                            else
                            {
                                ffmpeg.RootPath = Path.Combine(AppContext.BaseDirectory, "FFmpeg", "8.x_internal");
                            }
#elif ANDROID
                            ffmpeg.RootPath = Path.Combine(FileSystem.AppDataDirectory, "ffmpeg_plugin_libs");
#endif
                        }
#endif
                        else if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                            ffmpeg.RootPath = Path.Combine(AppContext.BaseDirectory, "FFmpeg", "8.x_internal");
                    }
                    catch { }
                    Log($"FFmpeg library root path: {ffmpeg.RootPath}");
                    FFmpeg.AutoGen.DynamicallyLoadedBindings.ThrowErrorIfFunctionNotFound = true;

                    FFmpeg.AutoGen.DynamicallyLoadedBindings.Initialize(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), true);
                    FFmpegHelper.SetupFFmpegLogging();
                    Log($"internal FFmpeg library: version {ffmpeg.av_version_info()}");

                }
                catch (Exception ex)
                {
                    if (requireFFmpeg)
                        throw new InvalidOperationException(
                            $"Could not load FFmpeg libraries from '{ffmpeg.RootPath}'. {ex.GetBaseException().Message} Set --ffmpegRoot on the headless server to select an FFmpeg library directory.", ex);
                    Log(ex, "Load internal FFmpeg library");
                }

            }
            if (!loadRenderPlugins) return;
            if (initializePlugins) PluginService.LoadRenderPlugins();
        }

        private static string ResolveDataRoot(string? dataRoot)
        {
            if (!string.IsNullOrWhiteSpace(dataRoot)) return dataRoot;

            string overridePathFile = Path.Combine(AppDataPath, "OverrideUserDataPath.txt");
            return File.Exists(overridePathFile)
                ? File.ReadAllText(overridePathFile).Trim()
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "projectFrameCut");
        }

        internal static string? GetOption(string[] args, string name, bool required = true)
        {
            var prefix = $"--{name}=";
            var value = args.FirstOrDefault(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?.Substring(prefix.Length);
            if (required && string.IsNullOrWhiteSpace(value))
            {
                Console.Error.WriteLine($"ERROR: Missing --{name}=... option.");
                Environment.Exit(InvalidCommandExitCode);
            }
            return value;
        }

        private static int RunPublicResourceAccessRepair()
        {
#if WINDOWS
            try
            {
                Platforms.Windows.WindowsPublicResourcePermissions.Repair();
                return SuccessExitCode;
            }
            catch (Exception ex)
            {
                Log(ex, "repair public resource access permissions", typeof(CLIProgram));
                Console.Error.WriteLine($"ERROR: {ex.Message}");
                return 1;
            }
#else
            Console.Error.WriteLine("ERROR: repair_public_resource_access is only available on Windows.");
            return InvalidCommandExitCode;
#endif
        }

        private static int RunPluginNetworkPolicy(string[] args)
        {
#if WINDOWS
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    Console.Error.WriteLine("ERROR: plugin_network_policy requires administrator privileges.");
                    return 1;
                }

                var target = GetOption(args, "target", false);
                var enabledText = GetOption(args, "enabled", false);
                var packageFamilyName = GetOption(args, "packageFamilyName", false);
                if (!string.Equals(target, "loopback", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(packageFamilyName)
                    || !bool.TryParse(enabledText, out var enabled))
                {
                    Console.Error.WriteLine("ERROR: Required options are --target=loopback, --enabled=true|false, and --packageFamilyName=<PFN>.");
                    return InvalidCommandExitCode;
                }

                Setting.SettingPages.SecuritySettingPage.ConfigureIsolatedPluginNetworkPolicy(target, enabled, packageFamilyName);
                Console.WriteLine($"Configured isolated plugin loopback exemption to '{enabled}'.");
                return SuccessExitCode;
            }
            catch (Exception ex)
            {
                Log(ex, "configure the isolated plugin loopback exemption", typeof(CLIProgram));
                Console.Error.WriteLine($"ERROR: {ex.Message}");
                return 1;
            }
#else
            Console.Error.WriteLine("ERROR: plugin_network_policy is only available on Windows.");
            return InvalidCommandExitCode;
#endif
        }

        private static string GetUiVersionInfo() =>
#if ANDROID_WORKER
            "Android worker (Vulkan/OpenGL ES)";
#elif HEADLESS
            "Headless client (ILGPU)";
#else
    $".NET MAUI version:    {typeof(View).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? "10.0.?"}";
#endif

        private static string GetApplicationPluginVersionInfo() =>
#if HEADLESS
            "Application-level plugins: unavailable";
#else
            $"IApplicationPluginBase API:   v{IApplicationPluginBase.CurrentAppLevelPluginAPIVersion}";
#endif

        #endregion

        #region help
        private static void WriteGeneralHelp()
        {
#if !HEADLESS
            Console.WriteLine(
@"projectFrameCut command-line interface

Usage:
  pjfc <command> [arguments] [options]
  pjfc help [command]

Commands:
  gui         Launch the projectFrameCut graphical interface.
  server      Serve projects, shared assets and multiple project sessions.
  headless    Start the headless backend for remote access and automation.
  daemon      Start the desktop background project daemon.
  rpc_request Request a one-time or persistent-client external RPC pipe.
  help        Show general help or detailed help for a command.
  about       Show version and build information.

Commands provided by instance manager (installed separately):   
  instance   Launch the instance manager CLI. 
  shell      Execute PowerShell commands or create a PowerShell session within a projectFrameCut.PowerShell environment.

Global options:
  --quiet             Suppress all console outputs, include logs, version/copyright banner, and diagnostic messages.

  --consoleLog        Write application logs to the console. Mutually exclusive with with --quiet flag. 

  --logDiagnostic     Include diagnostic-level log messages to be announced in logger system.
                      Not applicable to gui mode because of user configuration.
                      Note that this option only affects the logger system and does not change the console output behavior.

  --noLog             Disable logging file writing. This does not affect 'gui' mode or console logging.
                      Set environment variable PJFC_NO_LOG to achieve the same effect.

  --loadPlugins       Load all enabled User-level plugin(s) which has been enabled.
                      Not applicable to gui mode because GUI will handle plugin by itself.

  --ffmpegRoot=...    Sets the root path for FFmpeg binaries. 
                      If not specified, defaults to the internal FFmpeg path, or the user configured 
                      path/plugin in the GUI settings when in gui mode.

  --dataRoot=...      Optional user-data directory used for assets and rendering.
                      If not specified, defaults to the path defined in <App Data>\OverrideUserDataPath.txt 
                      or %USERPROFILE%\Documents\projectFrameCut by default.

  --forceRouteToCLI   Force the application to route to the CLI mode, bypassing the GUI launch.
                      can be used to start the application in CLI mode without a console window.
                      Set environment variable PJFC_FORCE_CLI to achieve the same effect.

Help options:
  -h, --help, /?    Show this help text.
");
#else
            Console.WriteLine(
@"projectFrameCut headless server

Usage:
  pjfc <command> [arguments] [options]
  pjfc help [command]

Commands:
  server      Serve projects, shared assets and multiple project sessions.
  headless    Serve a single project for remote access and automation.
  external_plugin_backend  Serve a managed plugin over the external backend RPC protocol.
  help        Show general help or detailed help for a command.
  about       Show version and build information.

Global options:
  --quiet             Suppress all console outputs, include logs, version/copyright banner, and diagnostic messages.

  --consoleLog        Write application logs to the console. Mutually exclusive with with --quiet flag. 

  --logDiagnostic     Include diagnostic-level log messages to be announced in logger system.
                      Not applicable to gui mode because of user configuration.
                      Note that this option only affects the logger system and does not change the console output behavior.

  --noLog             Disable logging file writing. This does not affect 'gui' mode or console logging.
                      Set environment variable PJFC_NO_LOG to achieve the same effect.

  --loadPlugins       Load all enabled User-level plugin(s) which has been enabled.
                      Not applicable to gui mode because GUI will handle plugin by itself.

  --ffmpegRoot=...    Sets the root path for FFmpeg binaries. 
                      If not specified, defaults to the internal FFmpeg path, or the user configured 
                      path/plugin in the GUI settings when in gui mode.

Help options:
  -h, --help, /?    Show this help text.
");
#endif
        }

#if HEADLESS
        private static void WriteExternalPluginBackendHelp()
        {
            Console.WriteLine(
"""
Usage: pjfc external_plugin_backend [--pluginAssembly=<path>] --pipe=<name> --token=<token>
       --sessionRoot=<path> --parentPid=<pid> --pluginId=<id> --pluginRoot=<path> --instancePackageName=<name>

Connects to the host pipe and serves the managed render plugin after authorization.
--pluginAssembly defaults to <pluginId>.dll. Relative paths are resolved from --pluginRoot.
An external backend host can also start this mode using its standard plugin_worker arguments.
""");
        }
#endif

        private static void WriteBackendHelp()
        {
            Console.WriteLine(
@"Start the projectFrameCut single-project backend

Usage:
  pjfc headless --listen=<http[s]://host:port> --token=<token> --projectRoot=<path> [--dataRoot=<path>]

Options:
  --listen      HTTP or HTTPS listen address.
  --token       Bearer token used by RPC clients. It must contain at least 32
                non-whitespace characters.
  --projectRoot Project directory to load before the RPC server starts.
  --projectCacheRoot
                Root directory for this project's caches. For server mode, each project uses a subdirectory named after the project.
  --allowExternalSources=all|<ImportId,ImportId,...>
                Load the listed project external sources for this run. Default: none.
  --dataRoot    projectFrameCut's User Data directory. If not specified, default to the path defined in
                <App Data>\OverrideUserDataPath.txt's path or %USERPROFILE%\Documents\projectFrameCut by default.
");
        }

        private static void WriteProjectServerHelp()
        {
            Console.WriteLine(
@"Start the projectFrameCut server

Usage:
  pjfc server --listen=<http[s]://host:port> --token=<token> --dataRoot=<path> [--projectCacheRoot=<path>] [--sessionTimeoutSeconds=120]

Options:
  --listen                 HTTP or HTTPS listen address. Use 0.0.0.0 to bind all IPv4 interfaces.
  --token                  Bearer token with at least 32 non-whitespace characters.
  --dataRoot               Data directory containing pjfcServer.json server identify file, and assets/drafts/templates.
  --projectCacheRoot       Root directory for per-project caches. Each project uses a subdirectory named after the project.
  --allowExternalSources   Load all or a comma-separated list of external source import IDs.
  --sessionTimeoutSeconds  Idle session timeout in seconds. Defaults to 120.
  --enableRemoteRender     Accept project packages uploaded for remote rendering. The server
                           advertises the capability in its manifest and keeps rendered
                           results under <dataRoot>/RemoteRenderData.

pjfcServer.json was required in dataRoot. see documentation for the full format. 
example:
{
  ""serverId"": ""01234567-0123-4123-0123-0123456789ab"",
  ""displayName"": ""test server 1"",
  ""addresses"": [
    ""https://pjfc.server.local:32123/production/group1"",
    ""http://192.168.10.20:32123/"",
    ""http://10.10.0.20:32123/"",
  ]
}
");
        }


        private static void WriteRpcRequestHelp()
        {
            Console.WriteLine(
"""
Usage:
    pjfc rpc_request --name=<app> --author=<author> --purpose=<purpose> --wait [--addSID=<SID>]...
    pjfc rpc_request --name=<app> --author=<author> --purpose=<purpose> --publicKey=<public.pem>
    pjfc rpc_request --clientId=<id> --service=<service> --privateKey=<private.pem> [--wait]

--wait          Generate an ephemeral private key, wait for approval, and print connection JSON.
--publicKey     Submit using the caller's RSA public PEM key; print request ID and file path.
--clientId      Use an authorized persistent client ID without another approval prompt.
--service       Request one authorized service (default: rpc).
--privateKey    Persistent client's RSA private PEM key, used to sign and decrypt the request.
--launch        Start the authorized client executable after the request is accepted.
--addSID        Grant an extra SID read/write access to this one-time pipe (Windows; repeatable).
--timeout       Request lifetime in seconds (5-3600; default 300).
--requestDir    Override the default AppData/RpcRequest directory (must match the target app).

Open a local project in projectFrameCut to authorize. Packaged Windows clients fail immediately if CurrentProject is missing.
No callback command is executed.
Responses replace the request file; EncryptedConnection uses RSA-OAEP-SHA256.
--wait prints the encrypted connection information for the calling program only.
Failures on stderr include status, stage, request context, and error details (including exception type and stack trace when available).
Exit codes: 0 success/submitted, 1 failure, 2 invalid arguments, 3 denied, 4 expired, 130 canceled.
""");
        }

        private static void WriteGuiHelp()
        {
            Console.WriteLine(
$@"
Launch the {MauiProgram.AssemblyName}

Usage:
  pjfc gui [target] [options]

Examples:
  pjfc gui <project path> [options]

  pjfc gui <server>@<project id> [options]

  pjfc gui --continue [options]

  pjfc gui --render {{<target>|--continue}} [options]

  pjfc gui --remote=<address>[?token=<RPC_TOKEN>] [--remoteToken=<RPC_TOKEN>] [options]

  pjfc gui --localRpc=<RPC_TOKEN|pipe_or_socket_template> [--rpcToken=<RPC_TOKEN>] [options]

  pjfc gui --rpcAuthorize --rpcAppName=<name> --rpcAuthor=<author> --rpcPublicKey=<key> [options]

  pjfc:[<target>][?<option>[&<option>...]] 

Target:
  <target>                         Item to open after the GUI starts. Supported
                                   targets are a .pjfc project/package, a project
                                   directory, or a .pjfcPlugin package. Quote paths
                                   containing spaces.

  <server>@<project id>            Project to launch from local or a saved projectFrameCut server. 
                                   for '<server>', use 'local' for local project, or serverId from pjfcServer.json for remote projects.
                                   for '<project id>', use the guid defined in project manifest.

  --continue                       Open the last project when <target> is omitted.
                                   An explicit target takes precedence.

  --render                         Load project and directly open the render page. 
                                   This option requires <target> is specified 
                                   or --continue is used. When --continue is used, the last
                                   project will be opened and directly open the render page.
                                   Remote project identifiers (<server>@<project id>)
                                   cannot be used with --render.

                                   Render parameters below override preferences for this launch.
                                   Without --output, rendering is started manually in the UI.

  --remote                         Enter remote access mode. The GUI will connect to the specified 
                                   HTTP/HTTPS RPC server, local RPC token, or named-pipe/Unix-socket
                                   path template containing <server>.
                                   The <target> is ignored in this mode.

  --localRpc                       Connect directly to a local RPC server using either a 64-character
                                   RPC token (such as one created by DraftPage) or a full named-pipe
                                   or Unix-socket path template where <server> is replaced with the
                                   service name (such as editing and render).
                                   The <target> is ignored in this mode.

  --rpcAuthorize                   Enter RPC authorization mode. The GUI will request a persistent client authorization 
                                   from the specified RPC server. The <target> is ignored in this mode.
                                   
                                   After authorization, the GUI will generate a 'client ID' and output it into stderr.
                                   You'll need this, with the pairing private key to connect later on without user interaction.
                                   output is like this: {{""status"":""granted"",""clientId"":""19f846b5-2cc1-4f96-bd63-53f2867eb716""}}

Application options:
  --noSplash                           Do not display the startup splash screen.
  --noCrashHandler                     Disable crash handlers and let all unhandled exceptions reach the runtime.
  --noWelcome                          Disable the welcome page on first launch. Define this means you agreed to the EULA.
  --noDaemon                           Ignore and disable the background project daemon for this run. Existing daemon processes will not be affected.

  --allowUnauthorizedRPCStaticIDPipe   Allow connecting to a RPC pipe with a known ID without authorization. 
                                       If present, the GUI will create a static RPC pipe with a ID of project
                                       manifest's path SHA256 hash while any project launch in that run. 

                                       This is not recommended for general users, and should only be used for 
                                       testing or automation purposes.
                                       UI will prompt a warning if this option is used.

  --overrideCulture=<culture>          Override the application culture for this run.
                                       <culture> is a BCP-47 tag such as zh-CN, en-US, or ja-JP.

  --userData=<path>                    Override the user-data directory for one run
                                       (include your projects, assets, templates, 
                                       skills, and render cache).

                                       To change the user-data directory permanently, 
                                       use the Settings in the GUI or edit the config file.

  --cachesRoot=<path>                  Override the cache directory used for render and other temporary files in one run.
                                       
                                       To change the cache directory permanently, 
                                       use the Settings in the GUI or edit the config file.

  --basicUserData=<path>               Override the application-data directory used
                                       for settings and other internal state in one run.

                                       Internal usage only and not recommended for general users.

Platform-specific options:
  gtkArg:<argument for GTK>        Linux only: pass an argument to the GTK runtime. For example, 
                                   gtkArg:--enable-animations=false disables GTK animations.

  --log                            Windows only: Open the dedicated log window. 

Advandced option:
  --noSettings                     Do not persist setting changes automatically
                                   made during this run. The setting changes will 
                                   be committed to the file only when this app closes 
                                   normally.

  --disablePlugins                 Disable plugin-engine startup for this run.

  --allowCtrlCExit                 Allow use Ctrl+C (or SIGINT in Linux) to exit the GUI application.
                                   Note that the exit for Ctrl+C may cause data loss 
                                   if the project was not saved properly.

Remote access:
  --remote=<address>?token=<RPC_TOKEN>
  --remote=<address> --remoteToken=<RPC_TOKEN>
                                  Connect to the specified one-project RPC Server.
                                  You can either provide the token in the remote url,
                                  or provide it separately.

  --localRpc=<RPC_TOKEN>
  --localRpc=\\.\pipe\my-pjfc-<server> --rpcToken=<RPC_TOKEN>
  --localRpc=/tmp/pjfc-<server>.sock --rpcToken=<RPC_TOKEN>
                                  Connect to a local RPC server by RPC token or by a full
                                  named-pipe / Unix-socket path template containing <server>
                                  (replaced with editing / render). Also accepted by --remote=.

                                  In this case, --continue and target will be ignored.


Persistent external RPC authorization:
  --rpcAuthorize                  Request a persistent client authorization.
  --rpcAppName=<name>             Client display name.
  --rpcAuthor=<author>            Client author.
  --rpcPurpose=<purpose>          Requested purpose.
  --rpcPublicKey=<base64>         RSA SubjectPublicKeyInfo public key.
  --rpcExecutable=<path>          Optional executable used by rpc_request --launch.
  --rpcArguments=<arguments>      Optional fixed executable arguments.
  --rpcResponse=<path>            Optional new response file inside AppData/RpcRequest.

Render options (with --render):
  --width=<pixels>                 Positive integer output width.
  --height=<pixels>                Positive integer output height.
  --fps=<fps>                      Positive integer output frame rate.
  --encoder=<name>                 auto, a codec family (h264/hevc/av1), or an FFmpeg
                                   encoder name such as libx264 or hevc_nvenc.
  --bitDepth=<bits>                8, 10, or 12. HDR projects require 10.
  --bitRate=<Mbps|auto>            Final video bitrate in Mbps; auto uses encoder defaults.
  --maxParallelThreads=<count>     Number of parallel render workers, from 1 to 64.
  --incrementalRendering=<bool>    true or false. Enable or disable incremental rendering.

  --output=<file>                  Write to this file without a save dialog, automatically
                                   start the full-project render after the page loads, and
                                   exit the app after successful completion. Failed or canceled
                                   renders keep the app open. Relative paths resolve from the
                                   launch working directory. Parent directories are created.
                                   Status changes write progress, FPS, completed/total frames,
                                   stage, and ETA to stderr as [RenderStatus] lines.
  --overwrite=<bool>               Allow replacing an existing --output file. Default: false.

  Omitted render parameters retain the current defaults. Overrides do not update
  saved preferences.

Protocol URI:
  pjfc:file:///C:/path/to/project.pjfc[?option[&option...]]

  A file URI can be passed through the registered pjfc: protocol. Each decoded
  query segment becomes one normal command-line argument. For example,
  ?--noSplash supplies --noSplash, while ?--overrideCulture=en-US supplies
  --overrideCulture=en-US.

Examples:
  pjfc gui
  pjfc gui ""D:\Video Projects\demo.pjfc""
  pjfc gui --render ""D:\Video Projects\demo.pjfc""
  pjfc gui --render ""D:\Video Projects\demo.pjfc"" --width=1920 --height=1080 --fps=30 --encoder=libx264 --bitRate=20
  pjfc gui --render --continue --width=1920 --height=1080 --fps=30 --encoder=libx264 --output=""D:\Exports\demo.mp4""
  pjfc gui --continue --noSplash
  pjfc gui ""D:\Video Projects\demo.pjfc"" --consoleLog --logDiagnostic
  pjfc gui --overrideCulture=en-US --userData=""D:\pjfc-data""
");
        }

        public static void WriteAbout()
        {
            var ProgramConfig = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown config";
            var ProgramCommit = (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.2+unknown commit").Split('+').Last();
            var renderType = typeof(Renderer).Assembly;
            var drawingType = typeof(Drawing.Base.IPicture).Assembly;
            string renderHash = "", drawingHash = "", drawingCommit = "unknown", programDate = "?";
            try
            {
#pragma warning disable IL3000 // we have already detected that the assembly is not dynamic, so it's safe to get the location
                renderHash = !renderType.IsDynamic && Path.Exists(renderType.Location) ? HashServices.ComputeFileHash(renderType.Location) : "unknown";
                drawingHash = !drawingType.IsDynamic && Path.Exists(drawingType.Location) ? HashServices.ComputeFileHash(drawingType.Location) : "unknown";
                try
                {
                    var appType = Assembly.GetExecutingAssembly();
                    programDate = !appType.IsDynamic && Path.Exists(appType.Location) ? $"on {File.GetLastWriteTime(appType.Location):yyyy-MM-dd HH:mm:ss}" : "";
                }
                catch
                {
                    programDate = "?";
                }
#pragma warning restore IL3000
                drawingCommit = (drawingType.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.2+unknown commit").Split('+').Last();

            }
            catch { renderHash = "unknown"; }
            Console.WriteLine(
$"""
{ProgramConfig}@{ProgramCommit} build {programDate}
https://github.com/hexadecimal0x12e/projectFrameCut

.NET CoreCLR version: {Environment.Version}
{GetUiVersionInfo()}
IPluginBase API:      v{IPluginBase.CurrentPluginAPIVersion} 
{GetApplicationPluginVersionInfo()}
{renderType.GetName().Name}:  v{renderType.GetName().Version} {renderHash}
{drawingType.GetName().Name}: v{drawingType.GetName().Version} {drawingHash}

This project is licensed under the Apache License, Version 2.0 for personal/educational and non-commercial use ONLY.
See the LICENSE and license.md file in the project root for more information.
""");
        }


        #endregion
    }

}
