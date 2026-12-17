using projectFrameCut.Editing;
using LocalizedResources;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Platform;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Plugins;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.Asset;
using projectFrameCut.DraftStuff;
using projectFrameCut.InteractableEditor;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Rpc;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.Text;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Setting.SettingPages;
using projectFrameCut.Shared;
using projectFrameCut.Template;
using projectFrameCut.ViewModels;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using Application = Microsoft.Maui.Controls.Application;

using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Drawing.Text.Typology;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Effect;
using Microsoft.Win32;
using System.Runtime;
using projectFrameCut.Controls;

#if WINDOWS
using projectFrameCut.Platforms.Windows;
using System.Security.Cryptography;
using System.Text;
using Windows.ApplicationModel.UserActivities;
using Windows.Graphics.Imaging;
using Microsoft.UI.Xaml.Media;
using winui = Microsoft.UI.Xaml.Controls;
#endif

namespace projectFrameCut;

public partial class HomePage : ContentPage
{
    private static int _openingLocalProject;
    private static int _openingDaemonProject;
    private readonly ProjectsListViewModel _viewModel = new();
    private RemoteSource? _projectSource;
    private CancellationTokenSource? _projectListLoad;
    private bool _openingRemoteProject;

    private string _lastSelectedItemName = string.Empty;

    public static bool HasAlreadyLaunchedFromFile = false;
    public static bool IsFontLoaded = false;
    public static bool IsWelcomePageShown = false;
    public static bool IsUserDataFailed = false;


    public HomePage()
    {
        InitializePage();
        if (DateTime.Now.Month == 4 && DateTime.Now.Day == 1 && int.TryParse(Preferences.Get("LastAprilFoolsDayEasterEggTriggerYear", "0000"), out var y) && y != DateTime.Now.Year) EasterEgg();
        BindingContext = _viewModel;
        Loaded += async (s, e) =>
        {
#if WINDOWS
            if (projectFrameCut.Helper.HelperProgram.SplashShowing)
            {
                projectFrameCut.Helper.HelperProgram.CloseSplash();
            }
            await projectFrameCut.WinUI.App.BringToForeground();

#endif
            if (VersionTracking.Default.IsFirstLaunchEver)
            {
                SettingsManager.WriteSetting("ui_ShowWelcomePage", "True");
            }
            if (SettingsManager.IsBoolSettingTrue("ui_ShowWelcomePage") && !IsWelcomePageShown)
            {
                IsWelcomePageShown = true;
                var p = new SetupPage();
                await Navigation.PushAsync(p);
                return;
            }
            await ShowManyAlertsAsync();
            try
            {
                if (!HasAlreadyLaunchedFromFile)
                {
                    HasAlreadyLaunchedFromFile = true;
                    if (MauiProgram.CmdlineArgs.Any(c => c.Equals("--render", StringComparison.OrdinalIgnoreCase))
                        || !await TryRestoreActiveRenderAsync()) await LaunchFromFile();
                }
            }
            catch (Exception ex)
            {
                Log(ex, "post-dialogue init", this);
            }

            try
            {
                var defaultWidthOfCont = SettingsManager.GetSetting("ui_defaultWidthOfContent", "-1");
                if (!double.TryParse(defaultWidthOfCont, out var widthOfCont)) widthOfCont = -1d;
                if (widthOfCont <= 0)
                {
                    PropertyPanelBuilder.DefaultWidthOfContent = DeviceInfo.Idiom switch
                    {
                        var d when d == DeviceIdiom.Phone => 1,
                        var d when d == DeviceIdiom.Tablet => 3,
                        _ => 3

                    };
                }
                else
                {
                    PropertyPanelBuilder.DefaultWidthOfContent = widthOfCont;
                }

            }
            catch { }

#if WINDOWS
            try
            {
                if (SettingsManager.GetSetting("ui_defaultTheme", "default") != "default")
                {
                    MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        WinUI.App.Instance?.RequestedTheme = SettingsManager.GetSetting("ui_defaultTheme", "default") switch
                        {
                            "dark" => Microsoft.UI.Xaml.ApplicationTheme.Dark,
                            _ => Microsoft.UI.Xaml.ApplicationTheme.Light,
                        };
                    });
                }

            }
            catch { }
#endif
        };


    }

    private static bool HasProjectJsonHeader(string path)
    {
        using var reader = new StreamReader(path);
        int c;
        do { c = reader.Read(); } while (c >= 0 && char.IsWhiteSpace((char)c));
        return c == '{';
    }

    public HomePage(string path, bool skipAskForRecover = false)
    {
        InitializePage();
        BindingContext = _viewModel;
        Loaded += async (s, e) =>
        {
            if (HasProjectJsonHeader(path))
            {
                try
                {
                    if (Path.GetDirectoryName(path) is string p)
                    {
                        await using var projects = LocalProjectManagement.Connect();
                        var draft = await projects.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.ReadProject, new() { LocalPath = p });
                        await GoDraft(p, draft.Name, isReadonly: false, throwOnException: false, skipAskForRecover: skipAskForRecover);
                        return;

                    }
                }
                catch
                {

                }

            }
        };


    }

    internal HomePage(ProjectsViewModel project)
    {
        InitializePage();
        BindingContext = _viewModel;
        Loaded += OpenProject;

        async void OpenProject(object? sender, EventArgs e)
        {
            Loaded -= OpenProject;
            await GoDraft(project);
        }
    }

    private void InitializePage()
    {
        InitializeComponent();
        WelcomeLabel.Text = Localized.HomePage_Welcome();
        if (!MauiProgram.ShowRemoteSources)
        {
            ToolbarItems.Remove(ConnectRemoteButton);
            ToolbarItems.Remove(ProjectSourceButton);
        }
    }

    private async void ProjectSourceButton_Clicked(object? sender, EventArgs e)
    {
        ProjectSourceButton.IsEnabled = false;
        RemoteSource? source;
        try
        {
            var sources = RemoteSources.Read();
            var local = Localized.TemplateViewPage_TemplateTag_Local;
            var cancel = Localized._Cancel;
            var names = sources.Select(item => item.Name).Append(local).Append(cancel).ToLookup(name => name, StringComparer.CurrentCultureIgnoreCase);
            var options = sources.Select(item => names[item.Name].Count() > 1 ? $"{item.Name} ({item.Server})" : item.Name)
                .Prepend(local).ToArray();
            var result = await DisplayActionSheetAsync(SettingsManager.SettingLocalizedResources.RemoteSources_Source, cancel, null, options);
            var index = Array.IndexOf(options, result);
            if (index < 0) return;
            source = index == 0 ? null : RemoteSources.Read().Find(item => item.Id == sources[index - 1].Id);
        }
        catch (Exception ex)
        {
            Log(ex, "Select project source", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
            return;
        }
        finally { ProjectSourceButton.IsEnabled = true; }

        RemoteSources.SelectedSourceId = source?.Id;
        if (source == _projectSource) return;
        _projectSource = source;
        await LoadProjectsAsync(sourceChanged: true);
    }

    private async Task LoadProjectsAsync(bool sourceChanged = false)
    {
        _projectListLoad?.Cancel();
        using var lifetime = new CancellationTokenSource();
        _projectListLoad = lifetime;
        var source = _projectSource;
        ProjectSourceButton.Text = source?.Name ?? Localized.TemplateViewPage_TemplateTag_Local;
        if (sourceChanged)
        {
            ProjectsCollection.SelectedItem = null;
            _lastSelectedItemName = string.Empty;
            _viewModel.Projects.Clear();
        }
        NoContentLayout.IsVisible = false;
        NoRemoteProjectsLabel.IsVisible = false;

        try
        {
            await _viewModel.LoadProjectsAsync(source, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (source is not null && RemoteSources.Read().Find(current => current.Id == source.Id && current.Server == source.Server) is { } refreshed)
            {
                _projectSource = refreshed;
                ProjectSourceButton.Text = refreshed.Name;
            }
            NoContentLayout.IsVisible = source is null && _viewModel.Projects.Count == 0;
            NoRemoteProjectsLabel.IsVisible = source is not null && _viewModel.Projects.Count == 0;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log(ex, "Load projects", this);
            if (!lifetime.IsCancellationRequested)
            {
                NoContentLayout.IsVisible = source is null && _viewModel.Projects.Count == 0;
                await DisplayAlertAsync(Localized._Error, source is null ? Localized.HomePage_DraftLoadFailed() : RemoteProjectError(ex), Localized._OK);
            }
        }
        finally { if (ReferenceEquals(_projectListLoad, lifetime)) _projectListLoad = null; }
    }

    private Task RefreshLocalProjectsAsync() => _projectSource is null ? LoadProjectsAsync() : Task.CompletedTask;

    public static void HandleAppActionLaunch(AppAction appAction)
    {
        App.Current?.Dispatcher?.Dispatch(async () =>
        {
            if (Application.Current.Windows?[0]?.Page is HomePage p)
            {
                await p.LaunchFromFile([appAction.Id]);
            }
        });
    }

    public async Task LaunchFromFile(string[]? argsOverride = null)
    {
        HasAlreadyLaunchedFromFile = true;
        var origCont = Content;
        Dispatcher.Dispatch(() =>
        {
            Content = new ActivityIndicator
            {
                IsRunning = true,
                WidthRequest = 200,
                HeightRequest = 200
            };
        });
        try
        {
            string path = "";

            var args = argsOverride ?? MauiProgram.CmdlineArgs.ToArray();
            if (string.Equals(args.FirstOrDefault(), "gui", StringComparison.OrdinalIgnoreCase))
                args = args.Skip(1).ToArray();
            if (args.Any(c => c.Equals("--rpcAuthorize", StringComparison.OrdinalIgnoreCase)))
            {
                await AuthorizeExternalRpcClientAsync(args);
                return;
            }
            bool continueRequested = args.Any(c => c.Equals("--continue", StringComparison.OrdinalIgnoreCase));
            bool openRenderPage = args.Any(c => c.Equals("--render", StringComparison.OrdinalIgnoreCase));
            var renderOptions = openRenderPage ? GuiRenderOptions.Parse(args) : null;
            var remoteArg = args.FirstOrDefault(c => c.StartsWith("--remote=", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(remoteArg))
            {
                string remoteValue = remoteArg[(remoteArg.IndexOf('=') + 1)..];
                if (!Uri.TryCreate(remoteValue, UriKind.Absolute, out var remoteUri))
                {
                    await Dispatcher.DispatchAsync(async () =>
                    {
                        await DisplayAlertAsync(Localized._Info, "--remote must contain an absolute HTTP or HTTPS RPC server URL.", Localized._OK);
                    });
                    return;
                }

                string token = GetCommandLineOption(args, "--remoteToken")
                    ?? GetRemoteUriValue(remoteUri, "token")
                    ?? SettingsManager.GetSetting("RemoteRpcToken", string.Empty);
                remoteUri = RemoveRemoteCredentials(remoteUri);
                if (string.IsNullOrWhiteSpace(token))
                {
                    await Dispatcher.DispatchAsync(async () =>
                    {
                        token = await DisplayPromptAsync(Localized._Info, "Input the RPC token below:", Localized._OK, Localized._Cancel);
                    });
                    if (string.IsNullOrWhiteSpace(token)) return;
                }
                await Dispatcher.DispatchAsync(() => OpenRemoteProjectAsync(remoteUri.Host, remoteUri.Host,
                    ct => RemoteProjectSession.OpenAsync(remoteUri, token, cancellationToken: ct)));
                return;
            }

            if (string.IsNullOrWhiteSpace(path) && args.ArrayAny())
            {
                //Only treat non-option arguments as path candidates, so switches like --log won't be mistaken as a path.
                var maybePath = args.Where(c => !c.StartsWith("--", StringComparison.OrdinalIgnoreCase)).OrderByDescending(s => s.Length).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(maybePath))
                {
                    if (maybePath.Contains(':') && maybePath.Count(c => c == ':') >= 2)
                    {
                        path = maybePath.Split(":", 2, StringSplitOptions.RemoveEmptyEntries)[1] ?? maybePath;
                    }
                    else
                    {
                        path = maybePath;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(path) && Preferences.ContainsKey("LaunchedPJFCUri"))
            {
                path = Preferences.Get("LaunchedPJFCUri", "");
            }

            //--continue: directly resume to the last opened project when no explicit path is given.
            if (string.IsNullOrWhiteSpace(path) && continueRequested)
            {
                if (SettingsManager.IsSettingExists("General_LastOpenedProject"))
                {
                    path = SettingsManager.GetSetting("General_LastOpenedProject", "");
                }
                LogDiagnostic($"--continue requested, last opened project: {path}");
            }
            if (string.IsNullOrWhiteSpace(path)) return;
            if (TryParseProjectIdentifier(path, out var server, out var projectId))
            {
                LogDiagnostic($"Launch target from project identifier: {path}");
                await LaunchProjectIdentifierAsync(server, projectId, openRenderPage, renderOptions, args, loadingText: continueRequested ? Localized.HomePage_Continue_Opening : null);
                return;
            }
            if (openRenderPage) path = Path.GetFullPath(path, MauiProgram.LaunchWorkingDirectory);
            switch (Path.GetExtension(path))
            {
                case ".pjfc":
                    {
                        if (Path.Exists(path))
                        {
                            if (Directory.Exists(path))
                            {
                                if (File.Exists(Path.Combine(path, "project.pjfc")))
                                {
                                    path = Path.Combine(path, "project.pjfc");
                                }
                                else if (File.Exists(Path.Combine(path, "project.json")))
                                {
                                    path = Path.Combine(path, "project.json");
                                }
                                else
                                {
                                    var dirName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
                                    if (File.Exists(Path.Combine(path, $"{dirName}.pjfc")))
                                    {
                                        path = Path.Combine(path, $"{dirName}.pjfc");
                                    }
                                    else
                                    {
                                        await DisplayAlertAsync(Localized._Error, $"Cannot find a valid project file in the directory '{path}'.", Localized._OK);
                                        return;
                                    }
                                }
                            }

                            if (HasProjectJsonHeader(path))
                            {
                                try
                                {
                                    if (Path.GetDirectoryName(path) is string p)
                                    {
                                        LogDiagnostic($"Launch target from cli args:{path}");
                                        if (openRenderPage)
                                        {
                                            await GoRender(p, launchOptions: renderOptions);
                                        }
                                        else
                                        {
                                            await using var projects = LocalProjectManagement.Connect();
                                            var draft = await projects.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.ReadProject, new() { LocalPath = p });
                                            if (!openRenderPage && await TryOpenLocalViaDaemonAsync(draft.Name, null, p)) return;
                                            await GoDraft(p, draft.Name, skipAskForRecover: args.Any(c => c.StartsWith("--fromCrashHandler")));
                                        }
                                        return;

                                    }
                                }
                                catch
                                {

                                }

                            }
                            else
                            {
                                await ImportDraft(path, renderOptions);
                            }
                        }
                        break;
                    }
                case ".pjfcPlugin":
                    {
                        if (File.Exists(path))
                        {
                            try
                            {
                                await DisplayAlertAsync(Localized._Warn, SettingsManager.SettingLocalizedResources.Plugin_LoadWarn, Localized._OK);
                                await PluginService.AddAPlugin(path, this);
                            }
                            catch (Exception ex)
                            {
                                await DisplayAlertAsync(Localized._Error, $"{Localized.HomePage_Import_CannotAddPlugin}\r\n({Localized._ExceptionTemplate(ex)})", Localized._OK);
                            }
                        }
                        break;
                    }

                default:
                    {
                        if (Directory.Exists(path))
                        {
                            if (File.Exists(Path.Combine(path, "project.json")) || File.Exists(Path.Combine(path, "project.pjfc")))
                            {
                                if (openRenderPage)
                                {
                                    await GoRender(path, launchOptions: renderOptions);
                                }
                                else
                                {
                                    if (!await TryOpenLocalViaDaemonAsync(Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)), null, path))
                                        await GoDraft(path, (Path.GetDirectoryName(path) ?? "Project").Split('.')?.FirstOrDefault("Project")!, false, false);
                                }

                            }
                        }
                        else
                        {
                            //await DisplayAlertAsync(Localized._Error, $"Cannot launch from the file '{path}' because of it's invalid.", Localized._OK);
                        }
                        break;
                    }


            }

        }
        catch (Exception ex)
        {
            Log(ex, "Launch from file", this);
            await DisplayAlertAsync(Localized._Error, $"Cannot launch from file.\r\n{ex.Message}", Localized._OK);
        }
        finally
        {
            Dispatcher.Dispatch(() =>
            {
                Content = origCont;
            });
        }
    }

    private static bool TryParseProjectIdentifier(string value, out string server, out string projectId)
    {
        server = projectId = string.Empty;
        var separator = value.IndexOf('@');
        if (separator <= 0 || separator == value.Length - 1) return false;
        var serverPart = value[..separator];
        var projectPart = value[(separator + 1)..];
        if (serverPart.Any(c => c is '/' or '\\' or ':') || projectPart.Any(c => c is '/' or '\\'))
            return false;
        if (!serverPart.Equals("local", StringComparison.OrdinalIgnoreCase) && !Guid.TryParse(serverPart, out _))
            return false;
        if (!Guid.TryParse(projectPart, out _) && !(projectPart.Length == 64 && projectPart.All(Uri.IsHexDigit)))
            return false;
        server = serverPart;
        projectId = projectPart;
        return true;
    }

    private async Task LaunchProjectIdentifierAsync(string server, string projectId, bool openRenderPage,
        GuiRenderOptions? renderOptions, string[] args, string? loadingText = null)
    {
        if (server.Equals("local", StringComparison.OrdinalIgnoreCase))
        {
            await using var projects = LocalProjectManagement.Connect();
            var draft = await projects.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.ReadProject, new() { ProjectId = projectId });
            var path = draft.LocalPath;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                throw new DirectoryNotFoundException($"The local project '{projectId}' was not found.");
            LogDiagnostic($"Launch local project '{draft.Name}' ({path}) from identifier 'local@{projectId}'.");
            if (openRenderPage)
            {
                await GoRender(path, launchOptions: renderOptions);
                return;
            }
            if (await TryOpenLocalViaDaemonAsync(draft.Name, null, path, loadingText)) return;
            await GoDraft(path, draft.Name, skipAskForRecover: args.Any(c => c.StartsWith("--fromCrashHandler")), loadingText: loadingText);
            return;
        }

        if (openRenderPage)
            throw new NotSupportedException("--render cannot be used with a remote project identifier.");
        if (!Guid.TryParse(server, out var serverId))
            throw new ArgumentException($"'{server}' is neither 'local' nor a valid project server ID.");
        var source = RemoteSources.Read().Find(item => item.ServerId == serverId || item.Id == serverId)
            ?? throw new InvalidOperationException($"The project server '{server}' was not found. Add it as a remote source first.");
        var connection = await RemoteSources.ConnectAsync(source);
        var title = projectId;
        try
        {
            await using var manager = new ProjectManagementClient(connection.Connect("projects", "cli-launch"));
            var catalog = await manager.SendAsync<ProjectCatalog>(ProjectManagementOperation.ListProjects);
            if (catalog.Projects.Find(item => item.Id.Equals(projectId, StringComparison.OrdinalIgnoreCase)) is { } entry)
                title = entry.Name;
        }
        catch (Exception ex)
        {
            Log(ex, "Read remote project list", this);
        }
        LogDiagnostic($"Launch remote project '{projectId}' from server {source.ServerId:D}.");
        await OpenRemoteProjectAsync(title, source.Name, ct => RemoteProjectSession.OpenManagedAsync(connection, projectId, ct),
            managed: true, lastOpenedServer: source.ServerId.ToString("D"), loadingText);
    }

    private async Task AuthorizeExternalRpcClientAsync(string[] args)
    {
        try
        {
            ExternalRpcPipeSettings.EnsureAllowed(MauiProgram.BasicDataPath);
            var appName = GetCommandLineOption(args, "--rpcAppName") ?? "";
            var author = GetCommandLineOption(args, "--rpcAuthor") ?? "";
            var purpose = GetCommandLineOption(args, "--rpcPurpose") ?? "";
            var publicKey = GetCommandLineOption(args, "--rpcPublicKey") ?? "";
            var executable = GetCommandLineOption(args, "--rpcExecutable");
            var launchArguments = GetCommandLineOption(args, "--rpcArguments");
            if (string.IsNullOrWhiteSpace(appName)) throw new ArgumentException("--rpcAppName is required.");
            if (appName.Length > 2048) throw new ArgumentException("--rpcAppName cannot exceed 2048 characters.");
            if (string.IsNullOrWhiteSpace(author)) throw new ArgumentException("--rpcAuthor is required.");
            if (author.Length > 2048) throw new ArgumentException("--rpcAuthor cannot exceed 2048 characters.");
            if (string.IsNullOrWhiteSpace(purpose)) throw new ArgumentException("--rpcPurpose is required.");
            if (purpose.Length > 2048) throw new ArgumentException("--rpcPurpose cannot exceed 2048 characters.");
            using (var requestKey = new ExternalRpcRequest { PublicKey = publicKey }.OpenPublicKey()) { }
            if (!string.IsNullOrWhiteSpace(executable))
            {
                executable = Path.GetFullPath(executable);
                if (!File.Exists(executable)) throw new FileNotFoundException("External RPC client executable was not found.", executable);
            }

            var requestDirectory = Path.Combine(CLIProgram.AppDataPath, "RpcRequest");
            var storePath = ExternalRpcAuthorizationStore.GetPath(requestDirectory);
            var existing = ExternalRpcAuthorizationStore.Read(storePath)
                .FirstOrDefault(c => !c.Revoked && c.PublicKey == publicKey);
            var client = existing ?? new ExternalRpcClientAuthorization
            {
                AppName = appName,
                Author = author,
                Purpose = purpose,
                PublicKey = publicKey,
                PublicKeyFingerprint = ExternalRpcAuthorizationStore.Fingerprint(publicKey),
                ExecutablePath = executable,
                LaunchArguments = launchArguments,
            };
            if (existing is null)
            {
                var approved = await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    ExternalRpcPipeSettings.EnsureAllowed(MauiProgram.BasicDataPath);
                    return DisplayAlertAsync(
                        Localized.DraftPage_ExternalRpcAuthorization_Title(appName),
                        Localized.DraftPage_ExternalRpcAuthorization_Presist(appName, author, purpose),
                        Localized._Confirm, Localized._Cancel);
                });
                if (!approved)
                {
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "denied" }));
                    Environment.Exit(255);
                    return;
                }
                ExternalRpcPipeSettings.EnsureAllowed(MauiProgram.BasicDataPath);
                ExternalRpcAuthorizationStore.Add(storePath, client);
                Log($"Persistent external RPC client authorized: {client.ClientId} ({client.PublicKeyFingerprint}).");
                Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "granted", clientId = client.ClientId }));
                Environment.Exit(0);
            }
            else
            {
                Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "already_granted", clientId = client.ClientId }));
                Environment.Exit(0);
            }
        }
        catch (Exception ex)
        {
            Log(ex, "grant external RPC");
            Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "fail", error = ex.ToString() }));
            Environment.Exit(65535);
        }
    }

    private async void CollectionView_SelectionChanged(object? sender, Microsoft.Maui.Controls.SelectionChangedEventArgs e)
    {
        try
        {
            var selected = e.CurrentSelection?.FirstOrDefault() as ProjectsViewModel;
            if (selected is null)
            {
                return;
            }
            else
            {
#if WINDOWS || MACCATALYST
                if (_lastSelectedItemName == selected._projectPath)
                {
                    ProjectsCollection.SelectedItem = null;
                    if (selected.IsCreateButton)
                    {
                        await Dispatcher.DispatchAsync(CreateDraft);
                    }
                    else
                    {
                        await Dispatcher.DispatchAsync(async () => await GoDraft(selected));
                    }
                    _lastSelectedItemName = string.Empty;

                }
                else
                {
                    _lastSelectedItemName = selected._projectPath;
                    ProjectsCollection.SelectedItem = null;
                }

#else
                if (selected.IsCreateButton)
                {
                    await CreateDraft();
                }
                else
                {
                    await GoDraft(selected);
                }

                ProjectsCollection.SelectedItem = null;

#endif
            }
        }
        catch (Exception ex)
        {
            Log(ex, "open draft", this);
        }
        finally
        {
        }
    }

    private async Task CreateDraft()
    {
        await Navigation.PushAsync(new CreatePage());
        return;

    }

    public static string GetInvalidFileNameWarn()
    {
        if (OperatingSystem.IsWindows())
        {
            return Localized.HomePage_CreateAProject_InvalidName_Windows;
        }
        else
        {
            return Localized.HomePage_CreateAProject_InvalidName_Linux;
        }
    }

    public static int GetMaxPathLength()
    {
#if WINDOWS
        try
        {
            var k = Registry.LocalMachine.OpenSubKey("SYSTEM\\CurrentControlSet\\Control\\FileSystem");
            if (Convert.ToBoolean(k.GetValue("LongPathsEnabled"))) return 65535;
            return 260;
        }
        catch { }
        return 65535;
#else
        return 65535;
#endif
    }


    private async Task CloneDraft(ProjectsViewModel viewModel)
    {
        var name = await DisplayPromptAsync(Localized._Info, Localized.HomePage_CreateAProject_InputName, Localized._OK, Localized._Cancel, viewModel.Name + " (2)", 1024, null, viewModel.Name + " (2)");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            await using var client = LocalProjectManagement.Connect();
            var project = await client.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.CloneProject, new() { ProjectId = viewModel.ProjectId, Name = name });
            DraftImportAndExportHelper.EnsureProjectDirectoryShellIntegration(project.LocalPath);
            await RefreshLocalProjectsAsync();
        }
        catch (Exception ex)
        {
            Log(ex, "clone project", this);
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
    }

    public static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);

        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string targetFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, targetFile, overwrite: true);
        }

        foreach (string directory in Directory.GetDirectories(sourceDir))
        {
            string targetSubDir = Path.Combine(destDir, Path.GetFileName(directory));
            CopyDirectory(directory, targetSubDir);
        }
    }

    CancellationTokenSource globalLaunchCTS = new();

    private static void ApplyRenderLaunchEnvironment(DraftLaunchEnvironment? launchEnvironment)
    {
        RenderServerProcessManager.UseCliRenderProcessOverride = launchEnvironment?.UseExternalBackend;
        RenderServerProcessManager.ShowBackendConsoleOverride = launchEnvironment?.ShowBackendConsole;
        EditingServerProcessManager.UseCliEditingProcessOverride = launchEnvironment?.UseIndependentEditingService;
    }

    private async Task GoDraft(ProjectsViewModel pvm, bool isReadonly = false, bool throwOnException = false,
        DraftLaunchEnvironment? launchEnvironment = null)
    {
        if (pvm.RemoteSource is not { } source)
        {
            ApplyRenderLaunchEnvironment(launchEnvironment);
            if (!isReadonly && !pvm.IsCreateButton && (launchEnvironment?.UseDaemon ?? true)
                && await TryOpenLocalViaDaemonAsync(pvm.Name, pvm.ProjectId, pvm._projectPath, launchEnvironment: launchEnvironment))
                return;
            await GoDraft(pvm._projectPath, pvm.Name, isReadonly, throwOnException, launchEnvironment: launchEnvironment);
            return;
        }

        try
        {
            await OpenManagedRemoteProjectAsync(pvm.Name, source.Name, async (split, ct) => await RemoteProjectSession.OpenManagedAsync(
                await RemoteSources.ConnectAsync(source, ct), pvm.ProjectId, ct, split), lastOpenedServer: source.ServerId.ToString("D"));
        }
        catch (Exception ex)
        {
            Log(ex, "Open remote project", this);
            await DisplayAlertAsync(Localized._Error, RemoteProjectError(ex), Localized._OK);
        }
    }

    internal Task OpenTemplateProjectAsync(string path, string title, Func<DraftPage, Task> configure) =>
        GoDraft(path, title, throwOnException: true, configure: configure);

    /// <summary>Opens the render page of a project hosted on a remote server without opening its editor.</summary>
    private async Task RenderRemoteProjectAsync(ProjectsViewModel pvm)
    {
        if (pvm.RemoteSource is not { } source) return;
        var originalContent = Content;
        RemoteProjectSession? session = null;
        try
        {
            Content = new VerticalStackLayout
            {
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new ActivityIndicator { IsRunning = true },
                    new Label { Text = Localized.LandingPage_TakingToDraft(pvm.Name) }
                }
            };
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            var connection = await RemoteSources.ConnectAsync(source, startup.Token);
            session = await RemoteProjectSession.OpenManagedAsync(connection, pvm.ProjectId, startup.Token);
            var state = session.State;
            var project = JsonSerializer.Deserialize<ProjectJSONStructure>(state.ProjectJson, DraftPage.DraftJSONOption)
                ?? throw new InvalidDataException("The remote project metadata is invalid.");
            var draft = JsonSerializer.Deserialize<DraftStructureJSON>(state.TimelineJson, DraftPage.DraftJSONOption)
                ?? throw new InvalidDataException("The remote project timeline is invalid.");
            var assets = JsonSerializer.Deserialize<List<AssetItem>>(state.AssetsJson, DraftPage.DraftJSONOption) ?? [];
            var page = new RenderPage(session.ProjectRoot, Math.Max(draft.Duration, draft.AudioDuration), project, draft, null, assets, true)
            {
                RemoteSession = session,
                CanSwitchRenderMode = true
            };
            Log($"Opening remote render page for '{pvm.Name}' on '{source.Name}'.");
            await Dispatcher.DispatchAsync(async () =>
            {
                App.Current?.Windows?[0]?.Title = $"{Localized.AppBrand} - {project.ProjectName}";
                Shell.SetTabBarIsVisible(page, false);
                Shell.SetNavBarIsVisible(page, true);
#if WINDOWS
                AppShell.instance.CollapseNavView();
                AppShell.instance.HideNavView();
#endif
                await Navigation.PushAsync(page);
            });
            session = null; // The render page closes the session when it is left.
        }
        catch (Exception ex)
        {
            Log(ex, "Open remote render page", this);
            await DisplayAlertAsync(Localized._Error, RemoteProjectError(ex), Localized._OK);
        }
        finally
        {
            Content = originalContent;
            if (session is not null)
            {
                try { await session.CloseAsync(); }
                catch (Exception ex) { Log(ex, "Close remote render session", this); }
            }
        }
    }

    private async Task<bool> TryOpenLocalViaDaemonAsync(string title, string? projectId, string path, string? loadingText = null,
        DraftLaunchEnvironment? launchEnvironment = null)
    {
        if (!LocalDaemon.IsEnabled) return false;
        if (Interlocked.CompareExchange(ref _openingDaemonProject, 1, 0) != 0) return true;
        LogDiagnostic($"Loading draft {projectId}, {title}, \r\n{Environment.StackTrace}");
        try
        {
            await OpenRemoteProjectAsync(title, null, async ct =>
            {
                var server = await LocalDaemon.EnsureStartedAsync(ct);
                return await RemoteProjectSession.OpenManagedAsync(server, projectId ?? "", ct,
                    splitRendering: true, localPath: projectId is null ? path : null);
            }, managed: true, lastOpenedServer: "local", loadingText: loadingText, launchEnvironment: launchEnvironment);
            return true;
        }
        catch (Exception ex)
        {
            Log(ex, "Open local project through daemon", this);
            return false;
        }
        finally { Volatile.Write(ref _openingDaemonProject, 0); }
    }

    private async Task WarmDaemonAsync()
    {
        try { await LocalDaemon.EnsureStartedAsync(); }
        catch (Exception ex) { Log(ex, "Start local daemon", this); }
    }

    private async Task GoDraft(string draftSourcePath, string title, bool isReadonly = false, bool throwOnException = false, bool? skipAskForRecover = null, bool? overrideLayoutOption = null, Func<DraftPage, Task>? configure = null, string? loadingText = null, DraftLaunchEnvironment? launchEnvironment = null)
    {
        ApplyRenderLaunchEnvironment(launchEnvironment);
        if (Interlocked.CompareExchange(ref _openingLocalProject, 1, 0) != 0)
        {
            if (throwOnException) throw new InvalidOperationException("A local project is already opening.");
            return;
        }

        try
        {
            await Dispatcher.DispatchAsync(() =>
            {
                foreach (var b in ToolbarItems) b.IsEnabled = false;
            });
            await LoadDraftAsync(draftSourcePath, title, isReadonly, throwOnException, skipAskForRecover, overrideLayoutOption, configure, loadingText, launchEnvironment);
        }
        finally
        {
            try
            {
                await Dispatcher.DispatchAsync(() =>
                {
                    foreach (var b in ToolbarItems) b.IsEnabled = true;
                });
            }
            finally { Volatile.Write(ref _openingLocalProject, 0); }
        }
    }

    private async Task LoadDraftAsync(string draftSourcePath, string title, bool isReadonly, bool throwOnException, bool? skipAskForRecover, bool? overrideLayoutOption, Func<DraftPage, Task>? configure = null, string? loadingText = null, DraftLaunchEnvironment? launchEnvironment = null)
    {
        LogDiagnostic($"Loading draft {draftSourcePath}, {title}, \r\n{Environment.StackTrace}");
        Stopwatch initTimer = Stopwatch.StartNew();
        bool cancelled = false;
        if (!Directory.Exists(draftSourcePath))
        {
            await Dispatcher.DispatchAsync(async () => await DisplayAlertAsync(Localized._Warn, "Draft not found.", Localized._OK));
            return;
        }
        DraftPage? page = null;
        var origContent = Content;
        using var loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(globalLaunchCTS.Token);
        var cancelButton = new Button
        {
            Text = Localized._Cancel
        };
        cancelButton.Clicked += async (s, e) =>
        {
            cancelled = true;
            loadCancellation.Cancel();
            await Dispatcher.DispatchAsync(() =>
            {
                AppShell.instance?.ShowNavView();
                Content = origContent;
            });
        };
        //TODO: Do you know
        /*
        string doyouknowText = "";
        try
        {
            if (File.Exists(Path.Combine(MauiProgram.DataPath, "DoYouKnow.txt")))
            {
                using var lines = new StreamReader(Path.Combine(MauiProgram.DataPath, "DoYouKnow.txt"));
                doyouknowText = (await lines.ReadToEndAsync())?.Split("\r\n")?.PickRandom(1)?.FirstOrDefault()?.Trim() ?? "";
            }
            else
            {
                using var lines = new StreamReader(await FileSystem.OpenAppPackageFileAsync($"DoYouKnow/{Localized._LocaleId_}.txt"));
                doyouknowText = (await lines.ReadToEndAsync())?.Split("\r\n")?.PickRandom(1)?.FirstOrDefault()?.Trim() ?? "";
            }
        }
        catch { }
        */
        await Dispatcher.DispatchAsync(() =>
        {
            AppShell.instance?.HideNavView();
            Content = new VerticalStackLayout
            {
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                Spacing = 8,
                Children =
                {
                    new ActivityIndicator
                    {
                        IsRunning = true
                    },
                    new Label
                    {
                        Text = loadingText ?? Localized.LandingPage_TakingToDraft(title),
                        HorizontalTextAlignment = Microsoft.Maui.TextAlignment.Center,
                        Margin = new Microsoft.Maui.Thickness(0.0, 8.0, 0.0, 8.0)
                    },
                    cancelButton,
                    /*
                    new Label
                    {
                        Text = doyouknowText,
                        TextColor = Colors.Gray,
                        HorizontalTextAlignment = Microsoft.Maui.TextAlignment.Center,
                        Margin = new Microsoft.Maui.Thickness(0.0, 12.0, 0.0, 0.0),
                        FontSize = 24
                    },
                    */
                }
            };
        });
        await Task.Delay(50);
        ProjectJSONStructure project;
        OpenEditingProjectResponse editingOpened;
        try
        {
            Stopwatch? initWaitTimer = null;
            while (!MauiProgram.IsAppReady)
            {
                initTimer ??= Stopwatch.StartNew();
                Log("Waiting for app ready; BackgroundInit may stucks somewhere", "warn");
                await Task.Delay(500, loadCancellation.Token);
                if (initWaitTimer?.ElapsedMilliseconds > 30 * 1000) // 30 seconds
                {
                    throw new TimeoutException("App initialization is taking too long. Check the logs for potential issues.");
                }
            }
            await using var projects = LocalProjectManagement.Connect();
            editingOpened = await projects.SendAsync<OpenEditingProjectResponse>(ProjectManagementOperation.OpenProjectSession,
                new() { LocalPath = draftSourcePath, ReadOnly = isReadonly }, loadCancellation.Token);
            draftSourcePath = editingOpened.State.ProjectRoot;
            project = JsonSerializer.Deserialize<ProjectJSONStructure>(editingOpened.State.ProjectJson, DraftPage.DraftJSONOption)!;
        }
        catch (OperationCanceledException ex) when (loadCancellation.IsCancellationRequested
#if ANDROID
            || ex is Platforms.Android.AndroidWorkerLaunchCanceledException
#endif
            || globalLaunchCTS.IsCancellationRequested
            )
        {
            await EditingRpcBootstrap.DisposeAsync(draftSourcePath);
            await Dispatcher.DispatchAsync(() => Content = origContent);
            return;
        }
        catch (Exception ex)
        {
            Log(ex, "Open editing project", this);
            await EditingRpcBootstrap.DisposeAsync(draftSourcePath);
            await Dispatcher.DispatchAsync(() =>
            {
                Content = origContent;
                AppShell.instance?.ShowNavView();
            });
            if (throwOnException) throw;
            var message = ex is RenderRpcException { Error.Code: RenderErrorCode.ProjectInUse } ? Localized.HomePage_ProjectInUse : $"{Localized.HomePage_GoDraft_DraftBroken_EarlyFail}{Environment.NewLine}{Environment.NewLine}{ex}";
#if DEBUG
            if (await MainThread.InvokeOnMainThreadAsync(async () => await DisplayAlertAsync(Localized._Error, message, "Throw", Localized._OK))) throw;
#else
            await Dispatcher.DispatchAsync(async () => await DisplayAlertAsync(Localized._Error, message, Localized._OK));
#endif
            return;
        }

#if WINDOWS
        bool currentProjectLinkCreated = false;
        void ClearCurrentProjectLink()
        {
            if (!currentProjectLinkCreated) return;
            try { WindowsPluginIsolationPlatform.ClearCurrentProjectLink(draftSourcePath); }
            catch (Exception ex) { Log(ex, "remove current project directory link", this); }
        }
        if (WinUI.App.IsPackaged())
        {
            try
            {
                await Task.Run(() => WindowsPluginIsolationPlatform.PrepareCurrentProjectAccess(draftSourcePath));
                currentProjectLinkCreated = true;
            }
            catch (Exception ex)
            {
                Log(ex, "prepare current project access for AppContainer plugins", this);
            }
        }
#endif

        if (launchEnvironment?.LoadProjectPlugins == false)
            await ProjectPluginService.UnloadProjectPluginsAsync();
        else if (!await LoadProjectPluginsForProjectAsync(draftSourcePath, project))
        {
#if WINDOWS
            ClearCurrentProjectLink();
#endif
            await EditingRpcBootstrap.DisposeAsync(draftSourcePath);
            await Dispatcher.DispatchAsync(async () => Content = origContent);
            return;
        }

        if (!await CheckProjectVersionCompatibility(project))
        {
            await ProjectPluginService.UnloadProjectPluginsAsync();
#if WINDOWS
            ClearCurrentProjectLink();
#endif
            await EditingRpcBootstrap.DisposeAsync(draftSourcePath);
            await Dispatcher.DispatchAsync(async () => Content = origContent);
            return;
        }

        await Task.Run(async () =>
        {
            Task? startRenderRpcTask = null;
            Exception? loadFailure = null;
            try
            {
                loadCancellation.Token.ThrowIfCancellationRequested();
                if (editingOpened.NeedsRecoveryChoice)
                {
                    string Reason(DraftStructureJSON tml) => string.IsNullOrWhiteSpace(tml.ChangeReason)
                        ? string.Empty : Localized.HomePage_GoDraft_Recovery_Reason(tml.ChangeReason);
                    DateTime SavedAt(DraftStructureJSON tml) => tml.SavedAt.Kind == DateTimeKind.Utc ? tml.SavedAt.ToLocalTime() : tml.SavedAt;
                    var root = editingOpened.SavedTimeline is { } saved
                        ? JsonSerializer.Deserialize<DraftStructureJSON>(saved.TimelineJson, DraftPage.DraftJSONOption) : null;
                    var latest = editingOpened.LatestSnapshot is { } snapshot
                        ? JsonSerializer.Deserialize<DraftStructureJSON>(snapshot.TimelineJson, DraftPage.DraftJSONOption) : null;
                    var rootOption = root is null ? null : Localized.HomePage_GoDraft_Recovery_LastSaved(SavedAt(root), Reason(root));
                    var latestOption = latest is null ? null : Localized.HomePage_GoDraft_Recovery_LatestSnapshot(SavedAt(latest), Reason(latest));
                    string? choice = null;
                    await Dispatcher.DispatchAsync(async () =>
                        choice = await DisplayActionSheetAsync(Localized.HomePage_GoDraft_Recovery_Select, Localized._Cancel, null,
                            new[] { rootOption, latestOption }.OfType<string>().ToArray()));
                    if (choice is null || (choice != rootOption && choice != latestOption)) return;
                    editingOpened = await EditingRpcBootstrap.Client.OpenProjectAsync(new()
                    {
                        ProjectRoot = draftSourcePath,
                        ReadOnly = isReadonly,
                        ConfirmRecovery = true,
                        UseSavedTimeline = choice == rootOption,
                        RecoverySnapshotId = latest?.SnapshotID ?? Guid.Empty
                    }, loadCancellation.Token);
                    project = JsonSerializer.Deserialize<ProjectJSONStructure>(editingOpened.State.ProjectJson, DraftPage.DraftJSONOption)!;
                }

                var timeline = JsonSerializer.Deserialize<DraftStructureJSON>(editingOpened.State.TimelineJson, DraftPage.DraftJSONOption)!;
                var assets = JsonSerializer.Deserialize<List<AssetItem>>(editingOpened.State.AssetsJson, DraftPage.DraftJSONOption)!;
                var (recoveredClips, recoveredTrackCount) = DraftImportAndExportHelper.ImportFromJSON(timeline, project);
                await Task.Run(() => projectFrameCut.Render.ProjectReferences.ProjectReferenceStore.RefreshLinked(timeline, draftSourcePath, project.ProjectUniqueId));
                foreach (var reference in timeline.Clips.Where(c => c.ClipType == ClipMode.ProjectReferenceClip))
                    if (recoveredClips!.TryGetValue(reference.Id, out var c))
                    {
                        c.ExtraData = reference.MetaData ?? new();
                        c.SourcePath = reference.FilePath;
                    }
                await Dispatcher.DispatchAsync(async () =>
                {
                    if (timeline.Clips.Any(c => c.EffectBundles?.Any() ?? false))
                    {
                        if (!await DisplayAlertAsync(Localized._Info, Localized.HomePage_GoDraft_OneWayUpdateWarn("- EffectBundle"), Localized._Confirm, Localized._Cancel))
                        {
                            return;
                        }
                    }
                    if (!(skipAskForRecover ?? false) && timeline.Clips.Any(c => c.Effects is { Length: > 0 } && (c.Effects?.Any(d => d.IsVariableArgumentEffect) ?? false)))
                    {
                        await DisplayAlertAsync(Localized._Info, Localized.HomePage_GoDraft_OneWayDestructiveUpdateWarn("- BindableEffect"), Localized._Confirm);
                    }
                });
                project.LastSnapshotID = timeline.SnapshotID;
                var dict = recoveredClips!;
                var trackCount = recoveredTrackCount;
                ConcurrentDictionary<string, AssetItem> assetDict = new(assets.ToDictionary((a) => a.AssetId ?? $"unknown+{Random.Shared.Next()}"));
                foreach (var item in dict)
                {
                    if (item.Value.ClipType == ClipMode.ProjectReferenceClip) continue;
                    if (!string.IsNullOrWhiteSpace(item.Value.SourcePath) && !item.Value.SourcePath.StartsWith('#'))
                    {
                        if (item.Value.SourcePath.StartsWith('$') && LocalAssetLibrary.Snapshot.TryGetValue(item.Value.SourcePath.Substring(1), out var a))
                        {
                            _ = LocalAssetLibrary.BuildTimelineThumbnailsAsync(a);
                            continue;
                        }
                        else if (Path.IsPathRooted(item.Value.SourcePath) ? File.Exists(item.Value.SourcePath) : File.Exists(Path.Combine(draftSourcePath, item.Value.SourcePath)))
                        {
                            continue; // draft will handle thumb generation
                        }
                    }
                }
                var startupToken = loadCancellation.Token;
                startRenderRpcTask = Task.Run(async () =>
                {
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            RenderRpcBootstrap.Initialize(draftSourcePath, false, projectName: project?.ProjectName ?? "Project", cancellationToken: startupToken, useEditing: true);
                            return;
                        }
                        catch (RenderWorkerExitedException ex) when (attempt < 3 && !startupToken.IsCancellationRequested)
                        {
                            Log(ex, "Restart render RPC backend after startup exit", this);
                            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(5 * attempt), startupToken).ConfigureAwait(false);
                        }
                    }
                });
#if ANDROID
                if (Platforms.Android.AndroidProjectWorker.Mode == Platforms.Android.AndroidProjectWorkerMode.MultiProcess)
                    await startRenderRpcTask;
#endif
                startupToken.ThrowIfCancellationRequested();
                DraftPage? createdPage = null;
                bool pageCreationCancelled = false;
                await Dispatcher.DispatchAsync(async () =>
                {
                    int maxRetries = 5;
                    int attempt = 0;
                    while (true)
                    {
                        try
                        {
                            var p = new DraftPage(project ?? new ProjectJSONStructure(), dict, assetDict, trackCount, draftSourcePath, project?.ProjectName ?? "?", isReadonly, deferLoadedUiInitialization: true, mutedTracks: timeline.MutedTracks)
                            {
                                ProjectName = project?.ProjectName ?? "?",
                                IsReadonly = isReadonly,
                                Denoise = SettingsManager.IsBoolSettingTrue("Edit_Denoise"),
                                MaximumSaveSlot = int.MaxValue,
                                AlwaysShowToolbarBtns = SettingsManager.IsBoolSettingTrue("Edit_AlwaysShowToolbarButtons"),
                                ShowBackendConsole = SettingsManager.IsBoolSettingTrue("render_ShowBackendConsole"),
                                LiveVideoPreviewBufferLength = int.TryParse(SettingsManager.GetSetting("Edit_LiveVideoPreviewBufferLength", "240"), out var bufferLen) ? bufferLen : 240,
                                LivePreviewResolutionFactor = 1,
                                DynamicPreviewTimeout = SettingsManager.GetSettingAs<int>("Edit_DynamicPreviewTimeout", 5000, 5000),
                                UseDynamicPreview = launchEnvironment?.UseDynamicPreview ?? true,
                                UseLightweightDynamicPreviewHost = launchEnvironment?.UseLightweightDynamicPreviewHost ?? SettingsManager.IsBoolSettingTrueOrDefault("Edit_UseLightweightDynamicPreviewHost", true),
                                ProxyOption = SettingsManager.GetSetting("Edit_ProxyOption", "none"),
                                AutoSavePreviewAreaHeight = SettingsManager.IsBoolSettingTrue("Edit_UpperContentHeight_AutoSave"),
                                LockScrollViewAfterSelection = SettingsManager.IsBoolSettingTrueOrDefault("Edit_LockScrollViewAfterSelection", true),
                                UseCommunityToolkitPopupInsteadOfOverlayLayer = SettingsManager.IsBoolSettingTrue("Edit_UseCommunityToolkitPopupInsteadOfOverlayLayer"),
                                PreviewAreaHeight = double.TryParse(SettingsManager.GetSetting("Edit_UpperContentHeight", "250"), out var upperHeight) ? upperHeight : 250d,
                                UseCompactLayout = overrideLayoutOption,
                                EnableClipInfoPopup = SettingsManager.IsBoolSettingTrue("Edit_EnableClipInfoPopup"),
                                BetterAccessibilityMode = SettingsManager.IsBoolSettingTrue("Edit_BetterAccessibility"),
                                LoadProjectPlugins = launchEnvironment?.LoadProjectPlugins ?? true
                            };
                            p.InitializeEditingVersion(editingOpened.State.Version, timeline.ChangeReason);
                            await p.InitializeLoadedUiAsync(true, loadCancellation.Token);
                            await p.PostInit();
                            loadCancellation.Token.ThrowIfCancellationRequested();
                            bool hasAddItems = false;
                            foreach (var plugin in PluginManager.LoadedPlugins.Values.OfType<IApplicationPluginBase>())
                            {
                                loadCancellation.Token.ThrowIfCancellationRequested();
                                try
                                {
                                    plugin.InjectUI(p);
                                    var name = plugin.ReadLocalizationItem("_PluginBase_Name_", Localized._LocaleId_) ?? plugin.Name;
                                    var items = plugin.GetMenuItems(p);
                                    if (items.Any()) hasAddItems = true;
                                    var sub = new MenuFlyoutSubItem { Text = name, IsEnabled = items.Any() };
                                    items.ForEach(c => sub.Add(c));
                                    p.ExtensionsMenuBar.Add(sub);

                                }
                                catch (Exception ex)
                                {
                                    Log(ex, $"plugin {plugin.Name} InjectUI", this);
                                    if (!await DisplayAlertAsync(Localized._Warn, Localized.HomePage_InitPlugin_Fail(plugin.Name, ex), Localized.HomePage_SourceNotFound_Continue, Localized._Cancel))
                                    {
                                        pageCreationCancelled = true;
                                        return;
                                    }
                                }
                                await Task.Delay(1, loadCancellation.Token);
                            }

                            if (!hasAddItems)
                            {
                                p.MenuBarItems.Remove(p.ExtensionsMenuBar);
                            }

                            createdPage = p;
                            Dispatcher.Dispatch(() =>
                            {
                                Shell.SetTabBarIsVisible(createdPage, false);
                                Shell.SetNavBarIsVisible(createdPage, !p.HasMobileTitleBar);
                            });
                            break;
                        }
                        catch (OperationCanceledException) when (loadCancellation.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            attempt++;
                            Log(ex, $"Exception while loading DraftPage attempt {attempt}", this);
                            if (attempt >= maxRetries)
                            {
                                throw;
                            }
                            await Task.Delay(500, loadCancellation.Token);
                            continue;
                        }
                    }
                });
                await startRenderRpcTask;
                loadCancellation.Token.ThrowIfCancellationRequested();
                if (pageCreationCancelled)
                {
                    page = null;
                    return;
                }
                page = createdPage;

                foreach (var item in PluginManager.LoadedPlugins)
                {
                    loadCancellation.Token.ThrowIfCancellationRequested();
                    try
                    {
                        project = item.Value.OnProjectLoad(project) ?? project;
                    }
                    catch (Exception ex)
                    {
                        Log(ex, $"plugin {item.Value.Name} OnProjectLoad", this);
                        if (!await DisplayAlertAsync(Localized._Warn, Localized.HomePage_InitPlugin_Fail(item.Value.Name, ex), Localized.HomePage_SourceNotFound_Continue, Localized._Cancel))
                        {
                            page = null;
                            return;
                        }

                    }
                }

#if WINDOWS //for recall/timeline

                var projectIdentifier = await GetLocalProjectIdentifierAsync(project, draftSourcePath);
                await Dispatcher.DispatchAsync(async () =>
                {

                    try
                    {
                        await MainThread.InvokeOnMainThreadAsync(async () =>
                        {
                            try
                            {
                                _previousSession?.Dispose();
                                var activity = await UserActivityChannel.GetDefault().GetOrCreateUserActivityAsync($"projectFrameCut_draft_{HashServices.ComputeStringHash(projectIdentifier)}");
                                activity.ActivationUri = new Uri($"pjfc:{projectIdentifier}");
                                activity.VisualElements.DisplayText = project?.ProjectName ?? "Project";
                                activity.VisualElements.Description = Localized.HomePage_Continue(title);
                                await activity.SaveAsync();
                                _previousSession = activity.CreateSession();
                            }
                            catch { }
                        });

                    }
                    catch { }

                    await UpdateJumpListAsync(projectIdentifier, project?.ProjectName ?? "Project", project, draftSourcePath);

                });
#endif
                if (page is null) throw new InvalidOperationException("The project page was not initialized.");
                await page.PrepareRenderBackendAsync(loadCancellation.Token);
            }
            catch (OperationCanceledException ex) when (loadCancellation.IsCancellationRequested
#if ANDROID
                || ex is Platforms.Android.AndroidWorkerLaunchCanceledException
#endif
                )
            {
                page = null;
                LogDiagnostic($"Cancelled loading project {project?.ProjectName}.");
            }
            catch (Exception ex4)
            {
                page = null;
                loadFailure = ex4;
                Log(ex4, $"Load project {project?.ProjectName}", this);
                if (throwOnException)
                {
#if WINDOWS
                    ClearCurrentProjectLink();
#endif
                    throw;
                }
            }
            finally
            {
                if (page is null)
                {
                    if (startRenderRpcTask is not null)
                    {
                        if (!startRenderRpcTask.IsCompleted) loadCancellation.Cancel();
                        try { await startRenderRpcTask; }
                        catch (OperationCanceledException) when (loadCancellation.IsCancellationRequested || startRenderRpcTask.IsCanceled) { }
                        catch (Exception ex)
                        {
                            if (!ReferenceEquals(ex, loadFailure)) Log(ex, "Stop render startup after project load failed", this);
                        }
                        try { await RenderRpcBootstrap.DisposeAsync(); }
                        catch (Exception ex) { Log(ex, "Dispose render RPC after project load failed", this); }
                    }
                    try { await EditingRpcBootstrap.DisposeAsync(draftSourcePath); }
                    catch (Exception ex) { Log(ex, "Dispose editing RPC after project load failed", this); }
                }
            }
            if (loadFailure is not null)
                await Dispatcher.DispatchAsync(() => DisplayAlertAsync(Localized._Warn, Localized.HomePage_GoDraft_FailByException(loadFailure), Localized._OK));
        });
        initTimer.Stop();
        LogDiagnostic($"Initialize project {project?.ProjectName} cost {initTimer.ElapsedMilliseconds} ms.");
        if (initTimer.Elapsed.TotalSeconds < 2) await Task.Delay(2000 - (int)initTimer.Elapsed.TotalMilliseconds);


        if (!cancelled && page != null && project != null)
        {
            //Remember the last opened project so it can be resumed with the --continue command line switch.
            try
            {
                SettingsManager.WriteSetting("General_LastOpenedProject", await GetLocalProjectIdentifierAsync(project, draftSourcePath));
            }
            catch (Exception ex)
            {
                Log(ex, "record last opened project", this);
            }
#if WINDOWS
            TryEnableCrashAutoRestart(draftSourcePath);
#endif
            await Dispatcher.DispatchAsync(async () =>
            {

                try
                {
                    try
                    {
                        lastPage = page;
                        App.Current?.Windows?[0]?.Title = $"{Localized.AppBrand} - {project.ProjectName}";
                        await Navigation.PushAsync(page);
                        if (configure is not null) await configure(page);
                    }
                    catch (Exception ex)
                    {
                        await DisplayAlertAsync(Localized._Warn, Localized.HomePage_GoDraft_FailByException(ex), "OK");
                    }

                }
                catch (Exception ex)
                {
                    if (throwOnException)
                    {
                        throw;
                    }

                    await DisplayAlertAsync(Localized._Warn, Localized.HomePage_GoDraft_FailByException(ex), "OK");
                }
                finally
                {
                    cancelButton.IsVisible = false;
                    Content = origContent;
                }
            });
        }
        else
        {
            await Dispatcher.DispatchAsync(() =>
            {
                AppShell.instance?.ShowNavView();
                cancelButton.IsVisible = false;
                Content = origContent;
            });
            await ProjectPluginService.UnloadProjectPluginsAsync();
#if WINDOWS
            ClearCurrentProjectLink();
#endif
        }
    }

    private async Task<string> GetLocalProjectIdentifierAsync(ProjectJSONStructure? project, string path)
    {
        if (project?.ProjectUniqueId is { } uniqueId && uniqueId != Guid.Empty) return $"local@{uniqueId:D}";
        try
        {
            await using var projects = LocalProjectManagement.Connect();
            var entry = await projects.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.ReadProject, new() { LocalPath = path });
            if (!string.IsNullOrWhiteSpace(entry.Id)) return $"local@{entry.Id}";
        }
        catch (Exception ex)
        {
            Log(ex, "read project identifier", this);
        }
        return path;
    }

#if WINDOWS
    private static async Task<Uri?> CreateJumpListLogoAsync(string identifier, ProjectJSONStructure? project, string projectRoot)
    {
        try
        {
            string? cover = null;
            if (!string.IsNullOrWhiteSpace(project?.ThumbPath))
            {
                var path = Path.GetFullPath(Path.Combine(projectRoot, project.ThumbPath));
                if (File.Exists(path)) cover = path;
            }
            if (cover is null)
            {
                var thumbnail = Path.Combine(projectRoot, "thumbs", "_project.png");
                if (File.Exists(thumbnail)) cover = thumbnail;
            }
            if (cover is null) return null;

            var directory = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "JumpListIcons");
            Directory.CreateDirectory(directory);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identifier)))[..12].ToLowerInvariant();
            var logo = Path.Combine(directory,
                $"{key}-{File.GetLastWriteTimeUtc(cover).Ticks:x}-{new FileInfo(cover).Length:x}.png");
            if (!File.Exists(logo))
            {
                var temp = logo + ".tmp";
                await WriteSquarePngAsync(cover, temp);
                File.Move(temp, logo, true);
                foreach (var stale in Directory.EnumerateFiles(directory, key + "-*.png").ToArray())
                    if (!string.Equals(stale, logo, StringComparison.OrdinalIgnoreCase)) File.Delete(stale);
            }
            return new Uri($"ms-appdata:///local/JumpListIcons/{Path.GetFileName(logo)}");
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Create jump list logo");
            return null;
        }
    }

    private static async Task UpdateJumpListAsync(string identifier, string title, ProjectJSONStructure? project, string projectRoot)
    {
        try
        {
            if (!WinUI.App.IsPackaged()) return;
            var jumpList = await Windows.UI.StartScreen.JumpList.LoadCurrentAsync();
            var group = Localized.AppShell_ProjectsTab;
            foreach (var existing in jumpList.Items
                .Where(item => string.Equals(item.Arguments, identifier, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(item.GroupName, group, StringComparison.Ordinal)
                        && string.Equals(item.DisplayName, title, StringComparison.OrdinalIgnoreCase)))
                .ToArray())
                jumpList.Items.Remove(existing);

            CollapseDuplicateJumpListItems(jumpList);

            var task = Windows.UI.StartScreen.JumpListItem.CreateWithArguments(identifier, title);
            task.GroupName = group;
            task.Logo = await CreateJumpListLogoAsync(identifier, project, projectRoot)
                ?? new Uri("ms-appx:///appiconLogo.png");
            task.Description = Localized.HomePage_Continue(title);

            jumpList.Items.Insert(0, task);
            while (jumpList.Items.Count > 10) jumpList.Items.RemoveAt(jumpList.Items.Count - 1);
            await jumpList.SaveAsync();
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Update jump list");
        }
    }

    private static bool CollapseDuplicateJumpListItems(Windows.UI.StartScreen.JumpList jumpList)
    {
        var group = Localized.AppShell_ProjectsTab;
        HashSet<string> arguments = new(StringComparer.OrdinalIgnoreCase), names = new(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var item in jumpList.Items.ToArray())
        {
            if (!string.Equals(item.GroupName, group, StringComparison.Ordinal)) continue;
            if ((!string.IsNullOrEmpty(item.Arguments) && !arguments.Add(item.Arguments))
                || (!string.IsNullOrEmpty(item.DisplayName) && !names.Add(item.DisplayName)))
            {
                jumpList.Items.Remove(item);
                changed = true;
            }
        }
        return changed;
    }

    private static async Task CollapseDuplicateJumpListItemsAsync()
    {
        try
        {
            var jumpList = await Windows.UI.StartScreen.JumpList.LoadCurrentAsync();
            if (CollapseDuplicateJumpListItems(jumpList)) await jumpList.SaveAsync();
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Dedupe jump list");
        }
    }

    private static async Task WriteSquarePngAsync(string source, string destination)
    {
        const int size = 64;
        using var input = File.OpenRead(source);
        using var inputStream = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(inputStream);

        // Scale to cover a square, then center-crop it so the icon keeps the source aspect ratio.
        double scale = size / (double)Math.Min(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        uint width = Math.Max(size, (uint)Math.Ceiling(decoder.OrientedPixelWidth * scale));
        uint height = Math.Max(size, (uint)Math.Ceiling(decoder.OrientedPixelHeight * scale));
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform
            {
                ScaledWidth = width,
                ScaledHeight = height,
                Bounds = new BitmapBounds { X = (width - size) / 2, Y = (height - size) / 2, Width = size, Height = size },
                InterpolationMode = BitmapInterpolationMode.Fant
            }, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);

        using var output = File.Create(destination);
        using var outputStream = output.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outputStream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, size, size, 96, 96,
            pixels.DetachPixelData());
        await encoder.FlushAsync();
    }

    private void TryEnableCrashAutoRestart(string draftSourcePath)
    {
        try
        {
            if (SettingsManager.IsBoolSettingTrue("General_NoRebootAfterCrash") || Debugger.IsAttached) return;
            if (string.IsNullOrWhiteSpace(draftSourcePath) || !Directory.Exists(draftSourcePath)) return;

            projectFrameCut.Helper.CrashHandler.BootHandler(Path.GetFullPath(draftSourcePath));
        }
        catch (Exception ex)
        {
            Log(ex, "Enable crash auto restart", this);
        }
    }
#endif

    private static string? GetCommandLineOption(IEnumerable<string> args, string optionName)
    {
        string prefix = optionName + "=";
        string? value = args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return value is null ? null : value[prefix.Length..];
    }

    private static string? GetRemoteUriValue(Uri uri, string key)
    {
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0].Equals(key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(pair[1].Replace('+', ' '));
        }

        return string.IsNullOrWhiteSpace(uri.UserInfo)
            ? null
            : Uri.UnescapeDataString(uri.UserInfo);
    }

    private static Uri RemoveRemoteCredentials(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
        };
        var query = uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("token=", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        builder.Query = string.Join('&', query);
        return builder.Uri;
    }

#if WINDOWS
    UserActivitySession? _previousSession;
    private static bool _jumpListResetDone;
#endif
    DraftPage? lastPage = null;

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (globalLaunchCTS.IsCancellationRequested)
        {
            globalLaunchCTS.Dispose();
            globalLaunchCTS = new();
        }
        App.Current?.Windows?[0]?.Title = Localized.AppBrand;
        RenderServerProcessManager.UseCliRenderProcessOverride = null;
        RenderServerProcessManager.ShowBackendConsoleOverride = null;
        EditingServerProcessManager.UseCliEditingProcessOverride = null;
        if (LocalDaemon.IsEnabled) _ = WarmDaemonAsync();

        try
        {
            Environment.CurrentDirectory = MauiProgram.DataPath;
        }
        catch
        {
            // iOS blocks chdir() through the app container root.
            // We use absolute paths throughout, so CurrentDirectory is unnecessary.
        }
        try
        {
            if (lastPage is not null && Window is not null)
            {
                Window?.SizeChanged -= lastPage.Window_SizeChanged;
            }
        }
        catch { }
        var previousSource = _projectSource;
        _projectSource = MauiProgram.ShowRemoteSources && RemoteSources.SelectedSourceId is { } id
            ? RemoteSources.Read().Find(item => item.Id == id)
            : null;
        var loadProjects = LoadProjectsAsync(sourceChanged: _projectSource != previousSource);

        try
        {
            DynamicPreview.DiskCacheRoot = Path.Combine(MauiProgram.DataPath, "RenderCache", "clipLocalFallback");
        }
        catch (Exception ex)
        {
            Log(ex, "set DiskCache root", this);
        }

#if WINDOWS
        await projectFrameCut.WinUI.App.BringToForeground();
        if (WinUI.App.IsPackaged())
        {
            // The first launch after an update drops the jump list, but OnAppearing runs again when returning home.
            if (!_jumpListResetDone && VersionTracking.Default.IsFirstLaunchForCurrentVersion)
            {
                _jumpListResetDone = true;
                try
                {
                    var jumpList = await Windows.UI.StartScreen.JumpList.LoadCurrentAsync();
                    jumpList.Items.Clear();
                    await jumpList.SaveAsync();
                }
                catch (Exception ex)
                {
                    Log(ex, "Reset jump list", this);
                }
            }
            else
            {
                _ = CollapseDuplicateJumpListItemsAsync();
            }
        }
        AppShell.instance.ShowNavView();
        try
        {
            if (!Helper.CrashHandler.Handler?.HasExited ?? false)
            {
                Helper.CrashHandler.Handler?.Kill();
            }
        }
        catch { }
#elif iDevices

#endif
        await loadProjects;
    }

    protected override void OnDisappearing()
    {
        _projectListLoad?.Cancel();
        globalLaunchCTS?.Cancel();
        base.OnDisappearing();
    }

    private async Task<bool> TryRestoreActiveRenderAsync()
    {
        var job = await TryGetActiveRenderJobAsync();
        if (job is null) return false;
        Log($"Restoring render job {job.JobId} for project '{job.ProjectRoot}'.");
        if (await GoRender(job.ProjectRoot, job)) return true;
        RenderRpcBootstrap.DetachActiveCliRender();
        return false;
    }

    internal static async Task<RenderJob?> TryGetActiveRenderJobAsync(string? projectRoot = null)
    {
        if (!RenderRpcBootstrap.SupportsCliRenderProcess) return null;
        try
        {
            if (!RenderRpcBootstrap.TryReconnectCliRender(projectRoot, out var jobId)) return null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var job = await RenderRpcBootstrap.Client.GetJobStatusAsync(jobId, timeout.Token);
            if (job.State is RenderJobState.Queued or RenderJobState.Running) return job;

            try { await RenderRpcBootstrap.Client.CloseProjectAsync(Guid.Empty); } catch { }
            await RenderRpcBootstrap.DisposeAsync();
        }
        catch (Exception ex)
        {
            Log(ex, "Restore background render");
            RenderRpcBootstrap.DetachActiveCliRender();
        }
        return null;
    }

    protected override void OnNavigatedTo(NavigatedToEventArgs args)
    {
        base.OnNavigatedTo(args);
#if WINDOWS
        Task.Delay(5000).ContinueWith(async (_) =>
        {
            if (!SettingsManager.IsSettingExists("CreateControlMovedHint") && _viewModel.Projects.Count != 0)
            {
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    var tip = new winui.TeachingTip
                    {
                        Title = Localized.HomePage_CreateControlMovedHint_Title,
                        FontSize = 20,
                        Subtitle = Localized.HomePage_CreateControlMovedHint_SubTitle,
                        CloseButtonContent = Localized._OK,
                        ActionButtonContent = Localized.HomePage_CreateControlMovedHint_DontShowAnymore,
                        IconSource = new winui.SymbolIconSource { Symbol = winui.Symbol.Add },
                        IsOpen = false
                    };
                    tip.ActionButtonClick += (s, e) =>
                    {
                        SettingsManager.WriteSetting("CreateControlMovedHint", true.ToString());
                        tip.IsOpen = false;
                    };
                    (this.Handler?.PlatformView as winui.Panel)?.Children?.Add(tip);
                    if (App.createItem is not null)
                    {
                        tip.Target = App.createItem;
                        if (App.createItem.IsLoaded)
                        {
                            tip.IsOpen = true;
                        }
                        else
                        {
                            void OnLoaded(object s, Microsoft.UI.Xaml.RoutedEventArgs e)
                            {
                                App.createItem!.Loaded -= OnLoaded;
                                tip.IsOpen = true;
                            }
                            App.createItem.Loaded += OnLoaded;
                        }
                    }
                    else
                    {
                        tip.IsOpen = true;
                    }
                });
            }
        });
#endif
    }

    private async Task ShowManyAlertsAsync()
    {
        if (SimpleLocalizer.IsFallbackMatched && !OperatingSystem.IsAndroid())
        {
            List<string> localeDispName = new();
            foreach (var item in ISimpleLocalizerBase.GetMapping().Select(k => k.Value._LocateDisplayName))
            {
                localeDispName.Add(item.Split('/').Last().Trim(' '));
            }
            if (localeDispName.Count > 1)
            {
                localeDispName[localeDispName.Count - 1] = $"and {localeDispName.Last()}";
            }

            await DisplayAlertAsync("Info", $"it seems like projectFrameCut doesn't support your system language ({CultureInfo.CurrentCulture.NativeName}) yet.\r\nwe support {localeDispName.Aggregate((a, b) => $"{a}, {b}")} yet.\r\nIf you'd like to contribute the localization, do it and make a pull request.", "OK");
            SimpleLocalizer.IsFallbackMatched = false;
        }

        //if (!SettingsManager.IsBoolSettingTrue("EULAagreed"))
        //{
        //    var agree = await DisplayAlertAsync(Localized._Info, Localized.HomePage_AgreeEULA(), Localized._OK, Localized.HomePage_AgreeEULA_Disagree);
        //    if (!agree) Environment.Exit(0);
        //    SettingsManager.WriteSetting("EULAagreed", true.ToString());
        //}

        if (SettingsManager.IsBoolSettingTrue("_SettingFailLoad"))
        {
            await DisplayAlertAsync(Localized._Warn, $"{Localized.HomePage_SettingInitFailWarn}\r\n({SettingsManager.GetSetting("_SettingFailLoadMsg", "unknown")})", Localized._OK);

        }

        if (!SettingsManager.IsBoolSettingTrue("AIGeneratedTranslatePromptReaded") && Localized._LocaleId_ != "zh-CN")
        {
            await DisplayAlertAsync(Localized._Info, Localized.HomePage_AIGeneratdTranslationPrompt, Localized._OK);
            SettingsManager.WriteSetting("AIGeneratedTranslatePromptReaded", "true");
        }

        if (AdminServices.IsRunningAsAdministrator())
        {
            await DisplayAlertAsync(Localized._Warn, Localized.HomePage_AdminWarn(), Localized._OK);
        }

        if (!string.IsNullOrWhiteSpace(MauiProgram.ffmpegFailMessage))
        {
            await DisplayAlertAsync(Localized._Warn, Localized.HomePage_FFmpegFailedLoadWarn(MauiProgram.ffmpegFailMessage), Localized._OK);
        }
#if !iDevices
        try
        {
            if (IsUserDataFailed)
            {
                var path = "<unknown>";
                try
                {
                    path = File.ReadAllText(Path.Combine(FileSystem.AppDataDirectory, "OverrideUserDataPath.txt"));
                }
                catch { }
                await DisplayAlertAsync(Localized._Warn, Localized.HomePage_UserdataPathNotFoundWarn(path), Localized._OK);
            }
        }
        catch { }
#endif
        MainSettingsPage.SyncSettingToModules();
    }

    private async void MenuOpen_Clicked(object? sender, EventArgs e)
    {
        ProjectsViewModel? pvm = null;
        if (sender is Microsoft.Maui.Controls.VisualElement ve && ve.BindingContext is ProjectsViewModel pv3) pvm = pv3;

        if (pvm is null) return;

        try
        {
            await GoDraft(pvm);
        }
        catch (Exception ex)
        {
            Log(ex, "open from menu", this);
        }
    }

    private async Task DeleteProject(ProjectsViewModel pvm)
    {
        try
        {
            var confirm0 = await DisplayAlertAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm0(pvm.Name), Localized._Confirm, Localized._Cancel);
            if (!confirm0) return;
            var confirm1 = await DisplayAlertAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm1(pvm.Name), Localized._Confirm, Localized._Cancel);
            if (!confirm1) return;
            var confirm2 = await DisplayPromptAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm2Input(pvm.Name), Localized.HomePage_ProjectContextMenu_Delete_Confirm3(pvm.Name), Localized._Cancel, "no");

            if (confirm2 != "yes") return;

            await using var client = LocalProjectManagement.Connect();
            await client.SendAsync<EmptyResponse>(ProjectManagementOperation.DeleteProject, new() { ProjectId = pvm.ProjectId });
            await RefreshLocalProjectsAsync();
            await DisplayAlertAsync(Localized._Info, Localized.HomePage_ProjectContextMenu_Delete_Deleted(pvm.Name), Localized._OK);

        }
        catch (Exception ex)
        {
            Log(ex, "delete project", this);
            await DisplayAlertAsync(Localized._Error, Localized.HomePage_ProjectContextMenu_Delete_Fail(pvm.Name, ex), Localized._OK);
        }
    }


    private async Task ExportToTemplate(ProjectsViewModel vmItem)
    {
        try
        {
            var page = new TemplateExtractPage(vmItem);
            await Navigation.PushAsync(page);
        }
        catch (Exception ex)
        {
            Log(ex, "export to template", this);
            await DisplayAlertAsync(Localized._Error, $"???????{ex.Message}", Localized._OK);
        }
    }
    private async Task ExportProject(ProjectsViewModel vmItem)
    {
        var origCont = Content;
        Content = new ActivityIndicator
        {
            IsRunning = true,
            WidthRequest = 200,
            HeightRequest = 200
        };
        var fileName = $"{new string(vmItem.Name.Select(s => char.IsAsciiLetterOrDigit(s) ? s : '_').ToArray())}_{Guid.NewGuid()}.pjfc";
        var tmpPath = Path.Combine(MauiProgram.CachePath, fileName);
        try
        {
            await using var client = LocalProjectManagement.Connect();
            await client.SendAsync<EmptyResponse>(ProjectManagementOperation.ExportProject, new() { ProjectId = vmItem.ProjectId, LocalPath = tmpPath });
        }
        catch (Exception ex)
        {
            Log(ex, "Export project", this);
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
            return;
        }
        finally { Content = origCont; }
        await Share.RequestAsync(new ShareFileRequest()
        {
            File = new ShareFile(tmpPath),
            Title = fileName
        });
    }

    private async Task ImportDraft(string path, GuiRenderOptions? renderOptions = null)
    {
        var origCont = Content;
        Content = new ActivityIndicator
        {
            IsRunning = true,
            WidthRequest = 200,
            HeightRequest = 200
        };
        string? importedPath = null;
        try
        {
            await using var client = LocalProjectManagement.Connect();
            importedPath = (await client.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.ImportProject, new() { LocalPath = path })).LocalPath;
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync(Localized._Error, $"{Localized.HomePage_Import_CannotImportFraft}\r\n({Localized._ExceptionTemplate(ex)})", Localized._OK);
        }
        Content = origCont;
        await RefreshLocalProjectsAsync();
        if (importedPath is not null && renderOptions is not null)
            await GoRender(importedPath, launchOptions: renderOptions);

    }


    private async Task GoRender(ProjectsViewModel vmItem)
    {
        await GoRender(vmItem._projectPath);
    }

    private async Task<bool> GoRender(string draftSourcePath, RenderJob? renderJob = null, GuiRenderOptions? launchOptions = null)
    {
        try
        {
            ApplyRenderLaunchEnvironment(null);
            draftSourcePath = Path.GetFullPath(draftSourcePath);
            await using var client = LocalProjectManagement.Connect();
            var snapshot = await client.SendAsync<EditingProjectState>(ProjectManagementOperation.ReadRenderSnapshot, new() { LocalPath = draftSourcePath });
            var project = JsonSerializer.Deserialize<ProjectJSONStructure>(snapshot.ProjectJson, DraftPage.DraftJSONOption)!;
            var tml = JsonSerializer.Deserialize<DraftStructureJSON>(snapshot.TimelineJson, DraftPage.DraftJSONOption)!;
            var assets = JsonSerializer.Deserialize<List<AssetItem>>(snapshot.AssetsJson, DraftPage.DraftJSONOption)!;
            if (!await LoadProjectPluginsForProjectAsync(draftSourcePath, project)) return false;
            foreach (var clip in tml.Clips)
                DraftImportAndExportHelper.MigrateLegacyPlaceResizeToTargetRect(clip, project);
            if (Directory.Exists(draftSourcePath)) Environment.CurrentDirectory = draftSourcePath;
            Log($"Project loaded: {draftSourcePath}, {tml.Clips.Length} clips, {tml.SoundTracks.Length} soundtracks.");
            renderJob ??= await TryGetActiveRenderJobAsync(draftSourcePath);
            if (renderJob is not null && launchOptions?.HasOverrides == true)
                throw new InvalidOperationException("Cannot apply render options while this project already has an active render job.");
            var renderPage = new RenderPage(draftSourcePath, tml.Duration, project, tml, renderJob, assets);
            if (launchOptions is not null) renderPage.ApplyLaunchOptions(launchOptions);
            await Dispatcher.DispatchAsync(async () =>
            {
                App.Current?.Windows?[0]?.Title = $"{Localized.AppBrand} - {project.ProjectName}";
                Shell.SetTabBarIsVisible(renderPage, false);
                Shell.SetNavBarIsVisible(renderPage, true);
#if WINDOWS
                AppShell.instance.CollapseNavView();
                AppShell.instance.HideNavView();
#endif
                await Navigation.PushAsync(renderPage);
            });
            return true;
        }
        catch (Exception ex)
        {
            await ProjectPluginService.UnloadProjectPluginsAsync();
            Log(ex, "open render page", this);
            await DisplayAlertAsync(Localized._Warn, $"{Localized.HomePage_GoDraft_DraftBroken_InvaildInfo}\r\n({ex.Message})", Localized._OK);
            return false;
        }

    }

    private async Task<bool> LoadProjectPluginsForProjectAsync(string projectRoot, ProjectJSONStructure project)
    {
        var result = await ProjectPluginService.LoadProjectPluginsAsync(
            projectRoot,
            project,
            prompt => DisplayAlertAsync(
                Localized._Warn,
                $"Project: {prompt.ProjectName}\r\n" +
                $"Plugin: {prompt.PluginName} ({prompt.PluginId})\r\n" +
                $"Capabilities: {prompt.Capabilities}\r\n" +
                $"Publisher: {prompt.PublisherFingerprint}\r\n" +
                $"Package: {prompt.PackageSha256}\r\n\r\nTrust this plugin for this project on this device?",
                Localized._Confirm,
                Localized._Cancel));
        if (result.Failed.Count == 0) return true;
        var details = string.Join("\r\n", result.Failed.Select(x => $"{x.Key}: {x.Value}"));
        if (await DisplayAlertAsync(Localized._Warn, $"Some project plugins could not be loaded:\r\n{details}", Localized.HomePage_SourceNotFound_Continue, Localized._Cancel))
            return true;
        await ProjectPluginService.UnloadProjectPluginsAsync();
        return false;
    }

    private async Task RenameProject(ProjectsViewModel vmItem)
    {
        try
        {
            var projName = await DisplayPromptAsync(Localized._Info, Localized.HomePage_CreateAProject_InputName, Localized._OK, Localized._Cancel, vmItem.Name, 1024, null, vmItem.Name);
            if (projName is null) return;
            if (Path.GetInvalidPathChars().Any(projName.Contains) || Path.GetInvalidFileNameChars().Any(projName.Contains))
            {
                await DisplayAlertAsync(Localized._Error, GetInvalidFileNameWarn(), Localized._OK);
                return;
            }
            await using var client = LocalProjectManagement.Connect();
            await client.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.RenameProject, new() { ProjectId = vmItem.ProjectId, Name = projName });
            await RefreshLocalProjectsAsync();
        }
        catch (Exception ex)
        {
            Log(ex, "rename project", this);
            await DisplayAlertAsync(Localized._Error, Localized.HomePage_ProjectContextMenu_Rename_Fail(vmItem.Name, ex), Localized._OK);
        }
    }

    public async Task ManageProject(ProjectsViewModel vmItem)
    {
        ProjectMaintenanceService? service = null;
        EditingClient? client = null;
        try
        {
            service = await Task.Run(() => new ProjectMaintenanceService(vmItem._projectPath,
                MauiProgram.DataPath, projectFrameCut.Render.RPCProtocol.EditingEffectRuntime.Instance));
            client = new(new DirectRenderTransport(service), "local-project-settings");
            var settings = new DraftSettingPage(vmItem._projectPath, client);
            await Navigation.PushAsync(new ProjectMaintenancePage(service, client) { Content = settings.Content });
            service = null;
            client = null;
        }
        catch (ProjectInUseException)
        {
            await DisplayAlertAsync(Localized._Warn, Localized.HomePage_ProjectInUse, Localized._OK);
        }
        catch (Exception ex)
        {
            Log(ex, "Open project settings", this);
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
        finally
        {
            if (client is not null) await client.DisposeAsync();
            if (service is not null) await service.DisposeAsync();
        }
    }

    private sealed class ProjectMaintenancePage(ProjectMaintenanceService service, EditingClient client) : ContentPage
    {
        private bool _closed;

        protected override async void OnNavigatedFrom(NavigatedFromEventArgs args)
        {
            base.OnNavigatedFrom(args);
            if (_closed || Navigation.NavigationStack.Contains(this)) return;
            _closed = true;
            try { await client.DisposeAsync(); }
            finally { await service.DisposeAsync(); }
        }
    }

    private async void ConnectRemote_Clicked(object? sender, EventArgs e)
    {
        var button = (ToolbarItem)sender!;
        button.IsEnabled = false;
        try
        {
            var address = await DisplayPromptAsync(Localized.HomePage_ConnectRemote, Localized.HomePage_RemoteServerAddress,
                Localized._Confirm, Localized._Cancel, placeholder: "https://server:32123");
            if (address is null) return;
            var addressUri = ProjectServerManifest.ParseAddress(address) ?? throw new ArgumentException(Localized.HomePage_RemoteServerAddress);
            var token = await DisplayPromptAsync(Localized.HomePage_ConnectRemote, Localized.HomePage_RemoteServerToken,
                Localized._Confirm, Localized._Cancel);
            if (token is null) return;
            var accessToken = token.Trim();
            var server = await RemoteServerConnection.DiscoverAsync(addressUri, accessToken);
            if (server.Manifest is null)
            {
                await OpenRemoteProjectAsync(addressUri.Host, addressUri.Host,
                    ct => RemoteProjectSession.OpenAsync(addressUri, accessToken, cancellationToken: ct));
                return;
            }
            await using var client = new ProjectManagementClient(server.Connect("projects", "project-browser"));
            var catalog = await client.SendAsync<ProjectCatalog>(ProjectManagementOperation.ListProjects);
            if (catalog.Projects.Count == 0)
            {
                await DisplayAlertAsync(Localized.HomePage_ConnectRemote, Localized.HomePage_RemoteNoProjects, Localized._OK);
                return;
            }
            var choices = catalog.Projects.OrderBy(p => p.Name).ToArray();
            var names = choices.Select(p => p.Name != Localized._Cancel && choices.Count(item => item.Name == p.Name) == 1
                ? p.Name : $"{p.Name} ({p.Id[..8]})").ToArray();
            var selection = await DisplayActionSheetAsync(Localized.HomePage_ConnectRemote, Localized._Cancel, null, names);
            int index = Array.IndexOf(names, selection);
            if (index < 0 || selection == Localized._Cancel) return;
            var project = choices[index];
            await OpenManagedRemoteProjectAsync(project.Name, server.Name, (split, ct) => RemoteProjectSession.OpenManagedAsync(server, project.Id, ct, split));
        }
        catch (Exception ex)
        {
            Log(ex, "Open remote project", this);
            await DisplayAlertAsync(Localized._Error, RemoteProjectError(ex), Localized._OK);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    internal static string RemoteProjectError(Exception ex) => ex switch
    {
        RenderRpcException { Error.Code: RenderErrorCode.ProjectInUse } => Localized.HomePage_ProjectInUse,
        RenderRpcException { Error.Code: RenderErrorCode.Unauthorized } => Localized.HomePage_RemoteAuthenticationFailed,
        _ => ex.Message
    };

    private async Task OpenManagedRemoteProjectAsync(string title, string serverName,
        Func<bool, CancellationToken, Task<RemoteProjectSession>> connect, string? lastOpenedServer = null)
    {
        var remote = Localized.HomePage_RenderMode_Remote;
        var split = Localized.HomePage_RenderMode_Split;
        var mode = await DisplayActionSheetAsync(Localized.HomePage_RenderMode, Localized._Cancel, null, remote, split);
        if (mode != remote && mode != split) return;
        await OpenRemoteProjectAsync(title, serverName, ct => connect(mode == split, ct), managed: true, lastOpenedServer: lastOpenedServer);
    }

    private async Task OpenRemoteProjectAsync(string title, string? serverName, Func<CancellationToken, Task<RemoteProjectSession>> connect,
        bool managed = false, string? lastOpenedServer = null, string? loadingText = null,
        DraftLaunchEnvironment? launchEnvironment = null)
    {
        if (_openingRemoteProject) return;
        var originalContent = Content;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(globalLaunchCTS.Token);
        var cancel = new Button { Text = Localized._Cancel };
        cancel.Clicked += (_, _) =>
        {
            cancel.IsEnabled = false;
            cancellation.Cancel();
        };
        Content = new VerticalStackLayout
        {
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new ActivityIndicator { IsRunning = true },
                new Label { Text = loadingText ?? Localized.LandingPage_TakingToDraft(title) },
                cancel
            },
            Spacing = 8
        };

        RemoteProjectSession? session = null;
        DraftPage? page = null;
        var openedProjectId = Guid.Empty;
        var openedProjectName = title;
        var ct = cancellation.Token;
        _openingRemoteProject = true;
        try
        {
            await Task.Delay(50, ct);
            if (managed) session = await connect(ct);
            else
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                startup.CancelAfter(TimeSpan.FromSeconds(65));
                session = await connect(startup.Token);
            }
            LogDiagnostic($"Remote editing state received for '{title}'.");
            openedProjectId = session.Project.ProjectUniqueId;
            openedProjectName = string.IsNullOrWhiteSpace(session.Project.ProjectName) ? title : session.Project.ProjectName;
            page = await DraftPage.CreateFromRemoteSessionAsync(session, ct);
            page.ApplyLaunchEnvironment(launchEnvironment);
            await page.PostInit(ct);
            await page.PrepareRenderBackendAsync(ct);
            ct.ThrowIfCancellationRequested();

            AppShell.instance?.HideNavView();
            Shell.SetTabBarIsVisible(page, false);
            Shell.SetNavBarIsVisible(page, !page.HasMobileTitleBar);
            await Navigation.PushAsync(page);
            lastPage = page;
#if WINDOWS
            if (serverName is null)
            {
                var identifier = openedProjectId != Guid.Empty
                    ? $"local@{openedProjectId:D}"
                    : await GetLocalProjectIdentifierAsync(session.Project, session.ProjectRoot);
                await UpdateJumpListAsync(identifier, openedProjectName, session.Project, session.ProjectRoot);
            }
#endif
            if (lastOpenedServer is not null && openedProjectId != Guid.Empty)
            {
                try
                {
                    SettingsManager.WriteSetting("General_LastOpenedProject", $"{lastOpenedServer}@{openedProjectId:D}");
                }
                catch (Exception ex) { Log(ex, "record last opened remote project", this); }
            }
            session = null;
            if (Window is { } window)
            {
                if (string.IsNullOrWhiteSpace(serverName)) //daemon mode
                {
                    window.Title = $"{Localized.AppBrand} - {openedProjectName}";
                }
                else
                {
                    window.Title = $"{Localized.AppBrand} {Localized.DraftPage_RemoteHttpRpc_RemoteProject} - {openedProjectName} ({serverName})";
                }
            }

        }
        catch (Exception) when (globalLaunchCTS.IsCancellationRequested || ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex is TaskCanceledException || ex is RemoteServerUnreachableException || ct.IsCancellationRequested)
        {
            var message = $"{(serverName is null ? Localized.HomePage_GoDraft_DraftBroken_EarlyFail : Localized.HomePage_GoDraft_DraftBroken_RemoteTimeout)}{Environment.NewLine}{ex.GetType().Name}: {ex.Message}";
#if DEBUG
            if (await MainThread.InvokeOnMainThreadAsync(async () => await DisplayAlertAsync(Localized._Error, serverName is null ? Localized.HomePage_GoDraft_DraftBroken_EarlyFail : Localized.HomePage_GoDraft_DraftBroken_RemoteEarlyFail, "Throw", Localized._OK))) throw;
#else
            await Dispatcher.DispatchAsync(async () => await DisplayAlertAsync(Localized._Error, serverName is null ? Localized.HomePage_GoDraft_DraftBroken_EarlyFail : Localized.HomePage_GoDraft_DraftBroken_RemoteEarlyFail, Localized._OK));
#endif
        }
        catch (Exception ex)
        {
            var message = $"{(serverName is null ? Localized.HomePage_GoDraft_DraftBroken_EarlyFail : Localized.HomePage_GoDraft_DraftBroken_RemoteEarlyFail)}{Environment.NewLine}{ex.GetType().Name}: {ex.Message}";
#if DEBUG
            if (await MainThread.InvokeOnMainThreadAsync(async () => await DisplayAlertAsync(Localized._Error, message, "Throw", Localized._OK))) throw;
#else
            await Dispatcher.DispatchAsync(async () => await DisplayAlertAsync(Localized._Error, message, Localized._OK));
#endif
        }
        finally
        {
            _openingRemoteProject = false;
            Content = originalContent;
            if (session is not null)
            {
                AppShell.instance?.ShowNavView();
                if (page is not null) await page.DisposeRemoteStartupAsync();
                try { await session.DisposeAsync(); }
                catch (Exception ex) { Log(ex, "Close remote project after opening failed", this); }
            }
        }
    }


    private async void ItemBorder_Loaded(object? sender, EventArgs e)
    {
        if (sender is Microsoft.Maui.Controls.Border border && border.BindingContext is ProjectsViewModel vmItem)
        {
            foreach (var gr in border.GestureRecognizers.ToList())
            {
                if (gr is TapGestureRecognizer || gr is PointerGestureRecognizer)
                {
                    border.GestureRecognizers.Remove(gr);
                }
            }

            UIServices.RegisterSelectOrContextMenu(
                border,
                OnSelected: () =>
                {
                    // CollectionView recycles item containers.  The border can therefore
                    // display a different project after the list is reloaded, while this
                    // callback itself remains registered from the original Loaded event.
                    // Always resolve the item that is currently displayed by the border.
                    if (border.BindingContext is not ProjectsViewModel currentItem)
                    {
                        return;
                    }

                    _lastSelectedItemName = currentItem.Name;
                    ProjectsCollection.SelectedItem = currentItem;
                },
                OnClicked: async () =>
                {
                    if (border.BindingContext is not ProjectsViewModel currentItem)
                    {
                        return;
                    }

                    if (currentItem.IsCreateButton)
                    {
                        await CreateDraft();
                    }
                    else
                    {
                        await GoDraft(currentItem);
                    }

                    ProjectsCollection.SelectedItem = null;
                    _lastSelectedItemName = string.Empty;
                },
                OnContextMenuClick: async () =>
                {
                    if (border.BindingContext is not ProjectsViewModel currentItem)
                    {
                        return;
                    }

                    if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
                    {
                        Vibration.Vibrate(120);
                    }
                    await ShowContextMenu(currentItem);
                }
            );

#if WINDOWS
            if (border.Handler?.PlatformView is Microsoft.UI.Xaml.FrameworkElement fe)
            {
                fe.IsTabStop = true;
                fe.GotFocus -= ItemBorder_GotFocus;
                fe.GotFocus += ItemBorder_GotFocus;
                fe.KeyDown -= ItemBorder_KeyDown;
                fe.KeyDown += ItemBorder_KeyDown;
            }
#endif
            if (!vmItem.IsCreateButton)
            {
                SemanticProperties.SetHint(border, DeviceInfo.Idiom == DeviceIdiom.Desktop ? Localized.HomePage_OpenHint_DoubleClick : Localized.HomePage_OpenHint_Tap);
            }

            SemanticProperties.SetDescription(border, $"{vmItem.Name}, {vmItem.LastChangedDisplay} {(DeviceInfo.Idiom == DeviceIdiom.Desktop ? Localized.HomePage_OpenHint_DoubleClick : Localized.HomePage_OpenHint_Tap)}");

        }
    }

#if WINDOWS
    private void ItemBorder_GotFocus(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.FrameworkElement fe && fe.DataContext is ProjectsViewModel vmItem)
        {
            _lastSelectedItemName = vmItem.Name;
            ProjectsCollection.SelectedItem = vmItem;
        }
    }

    private async void ItemBorder_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (sender is not Microsoft.UI.Xaml.FrameworkElement fe || fe.DataContext is not ProjectsViewModel vmItem)
        {
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter || e.Key == Windows.System.VirtualKey.Space)
        {
            e.Handled = true;
            if (vmItem.IsCreateButton)
            {
                await CreateDraft();
            }
            else
            {
                await GoDraft(vmItem);
            }

            ProjectsCollection.SelectedItem = null;
            _lastSelectedItemName = string.Empty;
        }
    }
#endif

    private async Task ShowContextMenu(ProjectsViewModel vmItem)
    {
        if (vmItem.IsCreateButton)
        {
            if (DateTime.Now.Month == 4 && DateTime.Now.Day == 1) EasterEgg();

            return;
        }

        if (vmItem.RemoteSource is not null)
        {
            var remoteAction = await DisplayActionSheetAsync(vmItem.Name, Localized._Cancel, null,
                Localized.HomePage_ProjectContextMenu_Open, Localized.DraftPage_GoRender);
            if (remoteAction == Localized.HomePage_ProjectContextMenu_Open) await GoDraft(vmItem);
            else if (remoteAction == Localized.DraftPage_GoRender) await RenderRemoteProjectAsync(vmItem);
            return;
        }

        var verbs = new List<string>
        {
            Localized.HomePage_ProjectContextMenu_Open,
            Localized.HomePage_ProjectContextMenu_OpenReadonly,
            Localized.DraftPage_GoRender,
            Localized.HomePage_ProjectContextMenu_ToTemplate,
            Localized.HomePage_ProjectContextMenu_Export,
            Localized.HomePage_ProjectContextMenu_OpenInFileManager,
            Localized.DraftPage_MenuBar_Project_Option,
            Localized.HomePage_ProjectContextMenu_Clone,
            Localized.HomePage_ProjectContextMenu_Rename,
            Localized.HomePage_ProjectContextMenu_Delete,
            Localized.HomePage_ProjectContextMenu_AdvancedLaunch
        };


        if (SettingsManager.IsBoolSettingTrue("DeveloperMode"))
        {
            verbs.Add("Debug: throw the exceptions while opening");
            verbs.Add("Debug: use mobile layout");
        }

        var action = await DisplayActionSheetAsync(vmItem.Name, Localized._Cancel, null, verbs.ToArray());

        if (SettingsManager.IsBoolSettingTrue("DeveloperMode"))
        {
            switch (action)
            {
                case "Debug: throw the exceptions while opening":
                    {
                        await GoDraft(vmItem, throwOnException: true);
                        return;
                    }
                case "Debug: use mobile layout":
                    {
                        await GoDraft(vmItem._projectPath, vmItem.Name, false, false, true, true);
                        return;
                    }

                default:
                    {
                        break;
                    }
            }
        }
        await Dispatcher.DispatchAsync(async () =>
        {
            switch (verbs.IndexOf(action))
            {
                case 0: //Open
                    await GoDraft(vmItem);
                    break;
                case 1: //OpenReadonly 
                    await GoDraft(vmItem, isReadonly: true);
                    break;
                case 2: //Render
                    await GoRender(vmItem);
                    break;
                case 3: //ToTemplate
                    await ExportToTemplate(vmItem);
                    break;
                case 4: //Export
                    await ExportProject(vmItem);
                    break;
                case 5: //OpenInFileManager
                    await FileSystemService.OpenFolderAsync(vmItem._projectPath);
                    break;
                case 6: //ManageProject
                    await ManageProject(vmItem);
                    break;
                case 7: //Clone
                    await CloneDraft(vmItem);
                    break;
                case 8: //Rename
                    await RenameProject(vmItem);
                    break;
                case 9: //Delete
                    await DeleteProject(vmItem);
                    break;
                case 10: //AdvancedLaunch
                    ShowAdvancedLaunchOptions(vmItem);
                    break;
                default: //unknown/cancel
                    if (!string.IsNullOrWhiteSpace(action))
                    {
                        Log($"Action {action} doesn't matched on any case.", "warn");
                    }
                    break;
            }
        });
    }


    private async void DropGestureRecognizer_Drop(object sender, DropEventArgs e)
    {
        foreach (var item in await FileDropHelper.GetFilePathsFromDrop(e))
        {
            if (Path.GetExtension(item) == ".pjfc")
                await ImportDraft(item);
        }
    }

    private async void CreateNewProjectButton_Clicked(object sender, EventArgs e)
    {
        await Navigation.PushAsync(new CreatePage());
    }
    private async void ImportButton_Clicked(object sender, EventArgs e)
    {
        var path = await FileSystemService.PickFileAsync();
        if (!string.IsNullOrWhiteSpace(path)) await ImportDraft(path);
    }

    private async Task<bool> CheckProjectVersionCompatibility(ProjectJSONStructure project)
    {
        try
        {
            var currentAppVersion = Assembly.GetExecutingAssembly()?.GetName()?.Version;
            var currentAPIVersion = IPluginBase.CurrentPluginAPIVersion;
            var plugins = PluginManager.LoadedPlugins.Select(p => p.Key);
            if (project.LastOpenAPIBaseVersion != 0)
            {
                if (project.LastOpenAPIBaseVersion > currentAPIVersion)
                {
                    await DisplayAlertAsync(
                            Localized._Error,
                            Localized.HomePage_IncompatibleVersionError($"API v{project.LastOpenAPIBaseVersion}", $"API v{currentAPIVersion}", project?.ProjectName ?? "Project"),
                            Localized._OK
                            );
                    return false;
                }
                else if (project.LastOpenAPIBaseVersion < currentAPIVersion)
                {
                    return await DisplayAlertAsync(
                            Localized._Error,
                            Localized.HomePage_VersionTooOld($"API v{project.LastOpenAPIBaseVersion}", $"API v{currentAPIVersion}", project?.ProjectName ?? "Project"),
                            Localized._OK,
                            Localized._Cancel
                            );
                }
            }

            if (!string.IsNullOrEmpty(project?.LastOpenAppVersion) &&
                currentAppVersion != null &&
                Version.TryParse(project.LastOpenAppVersion, out var projectVersion))
            {
                var projVerStr = projectVersion.ToString();
                if (projVerStr == "0.0.0.0") projVerStr = "Unknown";
                if (projectVersion > currentAppVersion)
                {
                    return await DisplayAlertAsync(
                        Localized._Warn,
                        Localized.HomePage_VersionTooNew(projVerStr, currentAppVersion.ToString(), project?.ProjectName ?? "Project"),
                        Localized._OK,
                        Localized._Cancel
                    );
                }
                else if (projectVersion < currentAppVersion)
                {
                    return await DisplayAlertAsync(
                         Localized._Info,
                         Localized.HomePage_VersionTooOld(projVerStr, currentAppVersion.ToString(), project?.ProjectName ?? "Project"),
                         Localized._OK,
                         Localized._Cancel);
                }
            }

            if (project?.PluginUsed != null && project.PluginUsed.Any((c) => !string.IsNullOrWhiteSpace(c)))
            {

                var unsupportedPlugins = project.PluginUsed.Where(p => !plugins.Contains(p)).ToList();
                if (unsupportedPlugins.Any())
                {
                    return await DisplayAlertAsync(
                        Localized._Warn,
                        Localized.HomePage_MissingPlugin(project?.ProjectName ?? "Project", string.Join(", ", unsupportedPlugins)),
                        Localized._OK,
                        Localized._Cancel);
                }

            }

            return true;
        }
        catch (Exception ex)
        {
            Log(ex, "version compatibility check", this);
            return true;
        }
    }

    private void ContentPage_Appearing(object sender, EventArgs e)
    {
        //Dispatcher.DispatchAsync(async () =>
        //{
        //    await Task.Delay(5000);
        //    Window?.Width = Window.Width - 8; //avoid the contents go inside navigation bar
        //    Thread.Sleep(50);
        //    Window?.Width = Window.Width + 8;
        //});

    }

    public async void EasterEgg()
    {
        try
        {
            Preferences.Set("LastAprilFoolsDayEasterEggTriggerYear", DateTime.Now.Year.ToString());

            var projName = "Untitled";

            var ProjectInfo = new ProjectJSONStructure
            {
                ProjectName = projName,
                NormallyExited = true,
                LastChanged = DateTime.Now,
                LastOpenAPIBaseVersion = IPluginBase.CurrentPluginAPIVersion,
                LastOpenAppVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "Unknown",
                LastOpenAppName = MauiProgram.AssemblyName,
                LastOpenAppIdentifier = MauiProgram.AppIdentifier,
                PluginUsed = []
            };

            DraftPage _draftPage = new();
            var element = _draftPage.CreateAndAddClip(
                startX: 0,
                width: _draftPage.FrameToPixel(300),
                trackIndex: 0,
                id: null,
                labelText: "???",
                background: new Microsoft.Maui.Controls.SolidColorBrush(Colors.MediumPurple),
                resolveOverlap: true,
                relativeStart: 0,
                maxFrames: 0
            );

            element.ClipType = ClipMode.TextClip;
            element.FromPlugin = "projectFrameCut.Render.Plugins.InternalPluginBase";
            element.isInfiniteLength = true;
            element.maxFrameCount = 0;
            element.ExtraData = new();
            var style = new BasicTextStyleProvider { BasicText = "Happy April fools day!" };
            style.GetParameters()["FontFamily"] = "Arial";
            style.GetParameters()["FontSize"] = "20";
            TextClipStyles.Save(style, element.ExtraData);
            element.ExtraData["TextEntries"] = style.BuildEntries().ToList();

            await LocalProjectManagement.CreateAsync(ProjectInfo, new()
            {
                Clips = [DraftImportAndExportHelper.ExportClipElementFromDraftPage(_draftPage, element, false)],
            }, [], directoryName: $"apfd-{DateTime.Now.Year}");
        }
        catch (Exception ex)
        {
            return;
        }


    }
}

public class ProjectsListViewModel
{
    private readonly SemaphoreSlim _thumbnailRequests = new(4, 4);

    public ObservableCollection<ProjectsViewModel> Projects { get; } = new();

    public ProjectsListViewModel()
    {
        //LoadSample();

    }

    internal async Task LoadProjectsAsync(RemoteSource? source, CancellationToken ct)
    {
        var server = source is null ? null : await RemoteSources.ConnectAsync(source, ct);
        await using var client = server is null
            ? LocalProjectManagement.Connect()
            : new ProjectManagementClient(server.Connect("projects", "project-browser"));
        var catalog = await client.SendAsync<ProjectCatalog>(ProjectManagementOperation.ListProjects, cancellationToken: ct);
        ct.ThrowIfCancellationRequested();
        if (source is { } selected)
            source = RemoteSources.Read().Find(current => current.Id == selected.Id && current.Server == selected.Server) ?? selected;
        Projects.Clear();
        var cache = server is null ? null : new RemoteAssetCache(MauiProgram.DataPath);
        List<Task> thumbnails = [];
        foreach (var project in catalog.Projects.OrderBy(p => p.IsBroken).ThenByDescending(p => p.LastChanged))
        {
            string thumbnailPath = project.Thumbnail;
            if (server is not null && thumbnailPath.Length == 0)
                thumbnailPath = cache!.FindProjectThumbnail(server.CacheServerId, project.Id, project.LastChanged) ?? string.Empty;
            var item = new ProjectsViewModel(project.Name, project.LastChanged, thumbnailPath)
            {
                _projectPath = source is null ? project.LocalPath : string.Empty,
                ProjectId = project.Id,
                RemoteSource = source
            };
            Projects.Add(item);
            if (server is not null && thumbnailPath.Length == 0)
                thumbnails.Add(LoadRemoteThumbnailAsync(client, cache!, server.CacheServerId, project, item, ct));
        }
        await Task.WhenAll(thumbnails);
    }

    private async Task LoadRemoteThumbnailAsync(ProjectManagementClient client, RemoteAssetCache cache, Guid serverId,
        ProjectCatalogEntry project, ProjectsViewModel item, CancellationToken ct)
    {
        await _thumbnailRequests.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var thumbnail = await client.SendAsync<ProjectThumbnail>(ProjectManagementOperation.ReadProjectThumbnail,
                new() { ProjectId = project.Id }, timeout.Token);
            if (thumbnail.Content.Length <= 16) return;
            item.SetThumbnail(thumbnail.Content);
            try
            {
                await cache.SaveProjectThumbnailAsync(serverId, project.Id, project.LastChanged, thumbnail.Content, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"Cache remote thumbnail for project {project.Id}");
            }
        }
        catch (OperationCanceledException) { }
        catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.Unsupported) { }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Load remote thumbnail for project {project.Id}");
        }
        finally { _thumbnailRequests.Release(); }
    }

    public void LoadSample()
    {
        Projects.Insert(Projects.Count, new ProjectsViewModel("project 1", DateTime.Now.AddMinutes(-30), @"D:\code\playground\projectFrameCut\@Original_track_a.png"));
        Projects.Insert(Projects.Count, new ProjectsViewModel("a loooooooooooooooooooong name", DateTime.Now.AddHours(-5), @"D:\code\playground\projectFrameCut\@Original_track_b.png"));
        Projects.Insert(Projects.Count, new ProjectsViewModel("wtf?\r\n111", DateTime.Now.AddDays(-2), @"D:\code\playground\projectFrameCut\@Original_track_c.png"));
        Projects.Insert(Projects.Count, new ProjectsViewModel("1", DateTime.Now.AddDays(1), "nope.png"));
        Projects.Insert(Projects.Count, new ProjectsViewModel("1", DateTime.Now.AddDays(-100), "nope.png"));
    }

}
