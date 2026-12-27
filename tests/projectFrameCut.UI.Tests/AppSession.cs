using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using System.Drawing;
using Application = FlaUI.Core.Application;
using Window = FlaUI.Core.AutomationElements.Window;
using Point = System.Drawing.Point;
using OperatingSystem = System.OperatingSystem;

[assembly: DoNotParallelize]

namespace projectFrameCut.UI.Tests;

public sealed class UiTestConfig
{
    [JsonPropertyName("appPath")]
    public string? AppPath { get; set; }

    [JsonPropertyName("packageFamilyName")]
    public string? PackageFamilyName { get; set; }

    [JsonPropertyName("appUserModelId")]
    public string? AppUserModelId { get; set; }

    [JsonPropertyName("cliPath")]
    public string? CliPath { get; set; }

    [JsonPropertyName("ffmpegRoot")]
    public string? FfmpegRoot { get; set; }
}

public sealed record LaunchTarget(
    bool IsPackaged,
    string? PackageName,
    string? PackageFamilyName,
    string? PackageFullName,
    string? AppUserModelId,
    string? ExecutablePath,
    string? CliExecutablePath)
{
    public string DisplayName => IsPackaged
        ? AppUserModelId ?? PackageFamilyName ?? PackageFullName ?? "<packaged>"
        : ExecutablePath ?? "<unpackaged>";
}

public sealed class AppSession : IDisposable
{
    public const string AppPathEnvVar = "PJFC_UI_TEST_APP_PATH";
    public const string PackageFamilyNameEnvVar = "PJFC_UI_TEST_PACKAGE_FAMILY_NAME";
    public const string AppUserModelIdEnvVar = "PJFC_UI_TEST_AUMID";
    public const string CliPathEnvVar = "PJFC_UI_TEST_CLI_PATH";
    public const string FfmpegRootEnvVar = "PJFC_UI_TEST_FFMPEG_ROOT";
    private const string DefaultConfigFileName = "uitest.config.json";
    private const string LocalConfigFileName = "uitest.config.local.json";
    private const string ExecutionAliasPrefix = "projectFrameCutCompatible_";

    private static readonly string[] PreferredPackageNames =
    [
        "hexadecimal0x12e.projectFrameCut",
        "0xeeeeeeeeeeee.projectFrameCut",
    ];

    public Application Application { get; }
    public UIA3Automation Automation { get; }
    public Window MainWindow { get; }
    public string TempRootDirectory { get; }
    public string BasicDataDirectory { get; }
    public string UserDataDirectory { get; }
    public string RepoRootDirectory { get; }
    public LaunchTarget LaunchTarget { get; }
    public bool IsPackaged => LaunchTarget.IsPackaged;
    public string? AppUserModelId => LaunchTarget.AppUserModelId;
    public string? CliExecutablePath => LaunchTarget.CliExecutablePath;
    public string ExecutablePath => LaunchTarget.ExecutablePath ?? LaunchTarget.CliExecutablePath ?? string.Empty;
    public string? FfmpegRoot { get; }
    private readonly bool _ownsDataDirectories;

    public bool HasExited
    {
        get
        {
            try
            {
                return Application.HasExited;
            }
            catch
            {
                return true;
            }
        }
    }

    private AppSession(
        Application application,
        UIA3Automation automation,
        Window mainWindow,
        string repoRootDirectory,
        LaunchTarget launchTarget,
        string? ffmpegRoot,
        string tempRootDirectory,
        string basicDataDirectory,
        string userDataDirectory,
        bool ownsDataDirectories = true)
    {
        Application = application;
        Automation = automation;
        MainWindow = mainWindow;
        RepoRootDirectory = repoRootDirectory;
        LaunchTarget = launchTarget;
        FfmpegRoot = ffmpegRoot;
        TempRootDirectory = tempRootDirectory;
        BasicDataDirectory = basicDataDirectory;
        UserDataDirectory = userDataDirectory;
        _ownsDataDirectories = ownsDataDirectories;
    }

    public static (LaunchTarget Target, string? FfmpegRoot, string RepoRoot) ResolveLaunchTarget(string? explicitFfmpegRoot = null)
    {
        var repoRoot = FindRepoRoot();
        var config = LoadConfig(repoRoot);
        var target = ResolveLaunchTarget(config);
        var resolvedFfmpegRoot = ResolveFfmpegRoot(explicitFfmpegRoot, config);
        return (target, resolvedFfmpegRoot, repoRoot);
    }

    public static (string ExecutablePath, string? FfmpegRoot, string RepoRoot) ResolveEnvironment(string? explicitFfmpegRoot = null)
    {
        var (target, resolvedFfmpegRoot, repoRoot) = ResolveLaunchTarget(explicitFfmpegRoot);
        return (target.CliExecutablePath ?? target.ExecutablePath ?? string.Empty, resolvedFfmpegRoot, repoRoot);
    }

    private static string ResolveDefaultWorkingDirectory(string executablePath)
    {
        var windowsAppsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps");
        var dir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(dir) || dir.StartsWith(windowsAppsDir, StringComparison.OrdinalIgnoreCase))
        {
            return AppContext.BaseDirectory;
        }

        return dir;
    }

    public static Process StartCliProcess(string executablePath, string arguments, string? workingDirectory = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory ?? ResolveDefaultWorkingDirectory(executablePath),
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start CLI process '{executablePath} {arguments}'.");
        }

        return process;
    }

    public static Process StartGuiProcess(LaunchTarget target, string arguments, string? workingDirectory = null)
    {
        if (target.IsPackaged)
        {
            var cliPath = target.CliExecutablePath;
            if (string.IsNullOrWhiteSpace(cliPath))
            {
                throw new InvalidOperationException(
                    $"Packaged target '{target.DisplayName}' does not have an AppExecutionAlias CLI entrypoint available to launch GUI with redirected output. " +
                    $"Configure cliPath/{CliPathEnvVar} or ensure the package exposes a {ExecutionAliasPrefix}*.exe alias.");
            }

            return StartCliProcess(cliPath, $"gui {arguments}", workingDirectory);
        }

        if (string.IsNullOrWhiteSpace(target.ExecutablePath))
        {
            throw new InvalidOperationException("Unpackaged launch target has no executable path.");
        }

        return StartCliProcess(target.ExecutablePath, arguments, workingDirectory);
    }

    public Process StartCliProcess(string arguments)
    {
        var cliPath = CliExecutablePath;
        if (string.IsNullOrWhiteSpace(cliPath))
        {
            throw new InvalidOperationException(
                $"No CLI executable or AppExecutionAlias is available for target '{LaunchTarget.DisplayName}'. " +
                $"Configure cliPath/{CliPathEnvVar} in {DefaultConfigFileName}.");
        }

        return StartCliProcess(cliPath, arguments, ResolveDefaultWorkingDirectory(cliPath));
    }

    public static AppSession Launch(
        TimeSpan? startupTimeout = null,
        string? ffmpegRoot = null,
        IDictionary<string, string>? extraSettings = null,
        IReadOnlyList<string>? extraArgs = null,
        Action<string, string>? preLaunchSetup = null,
        string? readyAutomationId = "Nav_Home")
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pjfc-ui-tests", Guid.NewGuid().ToString("N"));
        var basicDir = Path.Combine(tempRoot, "basic");
        var userDir = Path.Combine(tempRoot, "user");
        return LaunchCore(
            tempRoot,
            basicDir,
            userDir,
            ownsDataDirectories: true,
            writeInitialSettings: true,
            startupTimeout,
            ffmpegRoot,
            extraSettings,
            extraArgs,
            preLaunchSetup,
            readyAutomationId);
    }

    public static AppSession LaunchShared(
        string basicDataDirectory,
        string userDataDirectory,
        TimeSpan? startupTimeout = null,
        string? ffmpegRoot = null,
        IReadOnlyList<string>? extraArgs = null,
        string? readyAutomationId = null)
    {
        var tempRoot = Directory.GetParent(basicDataDirectory)?.FullName ?? basicDataDirectory;
        return LaunchCore(
            tempRoot,
            basicDataDirectory,
            userDataDirectory,
            ownsDataDirectories: false,
            writeInitialSettings: false,
            startupTimeout,
            ffmpegRoot,
            extraSettings: null,
            extraArgs,
            preLaunchSetup: null,
            readyAutomationId);
    }

    private static AppSession LaunchCore(
        string tempRoot,
        string basicDir,
        string userDir,
        bool ownsDataDirectories,
        bool writeInitialSettings,
        TimeSpan? startupTimeout,
        string? ffmpegRoot,
        IDictionary<string, string>? extraSettings,
        IReadOnlyList<string>? extraArgs,
        Action<string, string>? preLaunchSetup,
        string? readyAutomationId)
    {
        var timeout = startupTimeout ?? TimeSpan.FromSeconds(30);
        var (target, resolvedFfmpegRoot, repoRoot) = ResolveLaunchTarget(ffmpegRoot);

        Directory.CreateDirectory(basicDir);
        Directory.CreateDirectory(userDir);

        var initialSettings = new Dictionary<string, string>
        {
            ["General_AllowOnlyOneInstance"] = "false",
            ["ui_ShowWelcomePage"] = "false",
            ["AIGeneratedTranslatePromptReaded"] = "true",
        };
        var args = new List<string>
        {
            "--noSplash",
            "--noCrashHandler",
            "--noWelcome",
            "--disablePlugins",
            "--overrideCulture=zh-CN",
            $"--basicUserData=\"{basicDir}\"",
            $"--userData=\"{userDir}\"",
        };
        if (!string.IsNullOrWhiteSpace(resolvedFfmpegRoot) && Directory.Exists(resolvedFfmpegRoot))
        {
            args.Add($"--ffmpegRoot=\"{resolvedFfmpegRoot}\"");
            initialSettings["PluginProvidedFFmpeg_Enable"] = "true";
            initialSettings["PluginProvidedFFmpeg_PluginID"] = "external";
            initialSettings["PluginProvidedFFmpeg_LibPath"] = resolvedFfmpegRoot;
        }
        if (extraSettings is not null)
        {
            foreach (var kv in extraSettings)
            {
                initialSettings[kv.Key] = kv.Value;
            }
        }
        if (extraArgs is not null)
        {
            args.AddRange(extraArgs);
        }
        if (writeInitialSettings)
        {
            File.WriteAllText(
                Path.Combine(basicDir, "settings.json"),
                JsonSerializer.Serialize(initialSettings, new JsonSerializerOptions { WriteIndented = true }));
        }
        preLaunchSetup?.Invoke(basicDir, userDir);

        var arguments = string.Join(" ", args);
        var recentOutput = new Queue<string>();
        var outputGate = new object();
        void RecordOutput(string? line, string stream)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            lock (outputGate)
            {
                if (recentOutput.Count >= 40)
                {
                    recentOutput.Dequeue();
                }

                recentOutput.Enqueue($"[{stream}] {line}");
            }
        }

        Process process;
        if (target.IsPackaged)
        {
            process = ActivatePackagedApplication(target.AppUserModelId!, arguments);
        }
        else
        {
            var exePath = target.ExecutablePath
                ?? throw new InvalidOperationException("Unpackaged launch target has no executable path.");
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = ResolveDefaultWorkingDirectory(exePath),
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) => RecordOutput(e.Data, "stdout");
            process.ErrorDataReceived += (_, e) => RecordOutput(e.Data, "stderr");
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start projectFrameCut executable '{exePath}'.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        var app = Application.Attach(process);
        var automation = new UIA3Automation();
        try
        {
            var mainWindowResult = Retry.WhileNull(
                () =>
                {
                    if (app.HasExited)
                    {
                        var exitDetails = FormatRecentOutput(recentOutput, outputGate);
                        throw new InvalidOperationException(
                            $"projectFrameCut ({target.DisplayName}) exited prematurely with exit code {app.ExitCode}.{exitDetails}");
                    }

                    try
                    {
                        return FindMainGuiWindow(automation, app);
                    }
                    catch (Exception ex) when (ex is COMException or TimeoutException or System.ComponentModel.Win32Exception)
                    {
                        return null;
                    }
                },
                timeout,
                TimeSpan.FromMilliseconds(250));

            if (!mainWindowResult.Success || mainWindowResult.Result is null)
            {
                var exitDetails = FormatRecentOutput(recentOutput, outputGate);
                throw new TimeoutException($"Timed out waiting for projectFrameCut main window ({target.DisplayName}).{exitDetails}");
            }

            var session = new AppSession(app, automation, mainWindowResult.Result, repoRoot, target, resolvedFfmpegRoot, tempRoot, basicDir, userDir, ownsDataDirectories);
            if (!string.IsNullOrWhiteSpace(readyAutomationId))
            {
                session.WaitForMainWindowReady(readyAutomationId, timeout, recentOutput, outputGate);
            }
            return session;
        }
        catch
        {
            try { app.Kill(); } catch { }
            try { app.Dispose(); } catch { }
            try { automation.Dispose(); } catch { }
            if (ownsDataDirectories)
            {
                ShutdownIsolatedDaemon(target.CliExecutablePath, basicDir, userDir);
                TryDeleteDirectory(tempRoot);
            }
            throw;
        }
    }

    private static bool IsConsoleWindowClass(string? className)
        => string.Equals(className, "ConsoleWindowClass", StringComparison.OrdinalIgnoreCase)
           || string.Equals(className, "PseudoConsoleWindow", StringComparison.OrdinalIgnoreCase);

    private static Window? FindMainGuiWindow(UIA3Automation automation, Application app)
    {
        var candidates = automation.GetDesktop()
            .FindAllChildren(cf => cf.ByProcessId(app.ProcessId))
            .Where(element =>
            {
                try
                {
                    return !IsConsoleWindowClass(element.Properties.ClassName.ValueOrDefault);
                }
                catch
                {
                    return false;
                }
            })
            .Select(element => element.AsWindow())
            .Where(window => window is not null)
            .ToList();

        var winUiWindow = candidates.FirstOrDefault(window =>
        {
            try
            {
                return string.Equals(window.Properties.ClassName.ValueOrDefault, "WinUIDesktopWin32WindowClass", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });
        if (winUiWindow is not null)
        {
            return winUiWindow;
        }

        var namedWindow = candidates.FirstOrDefault(window =>
        {
            try
            {
                var name = window.Properties.Name.ValueOrDefault;
                return !string.IsNullOrEmpty(name) && name.Contains("projectFrameCut", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });
        if (namedWindow is not null)
        {
            return namedWindow;
        }

        var fallback = app.GetMainWindow(automation, TimeSpan.FromSeconds(2));
        if (fallback is not null)
        {
            try
            {
                if (!IsConsoleWindowClass(fallback.Properties.ClassName.ValueOrDefault))
                {
                    return fallback;
                }
            }
            catch
            {
                return fallback;
            }
        }

        return null;
    }

    private static string FormatRecentOutput(Queue<string> recentOutput, object outputGate)
    {
        lock (outputGate)
        {
            if (recentOutput.Count == 0)
            {
                return string.Empty;
            }

            return Environment.NewLine + "Recent output:" + Environment.NewLine + string.Join(Environment.NewLine, recentOutput);
        }
    }

    private void WaitForMainWindowReady(string readyAutomationId, TimeSpan timeout, Queue<string> recentOutput, object outputGate)
    {
        Exception? lastException = null;
        var result = Retry.WhileNull(
            () =>
            {
                if (HasExited)
                {
                    var exitDetails = FormatRecentOutput(recentOutput, outputGate);
                    throw new InvalidOperationException(
                        $"projectFrameCut exited prematurely with exit code {Application.ExitCode}.{exitDetails}");
                }

                try
                {
                    return MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(readyAutomationId));
                }
                catch (Exception ex) when (ex is COMException or TimeoutException)
                {
                    lastException = ex;
                    return null;
                }
            },
            timeout,
            TimeSpan.FromMilliseconds(250));

        if (!result.Success || result.Result is null)
        {
            CaptureScreenshot($"startup_{SanitizeFileName(readyAutomationId)}_timeout.png");
            string windowName = "<unavailable>";
            string windowClass = "<unavailable>";
            try { windowName = MainWindow.Properties.Name.ValueOrDefault ?? "<null>"; } catch { }
            try { windowClass = MainWindow.Properties.ClassName.ValueOrDefault ?? "<null>"; } catch { }
            var errorDetail = lastException is null ? string.Empty : $" Last error: {lastException.GetType().Name}: {lastException.Message}.";
            var outputDetail = FormatRecentOutput(recentOutput, outputGate);
            throw new TimeoutException(
                $"Timed out waiting for {readyAutomationId} in main window after {timeout.TotalSeconds:0}s. Window Name='{windowName}', ClassName='{windowClass}'.{errorDetail}{outputDetail}");
        }
    }

    public AutomationElement? TryFindByAutomationId(string automationId, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(5);
        var result = Retry.WhileNull(
            () =>
            {
                if (HasExited)
                {
                    return null;
                }

                try
                {
                    return MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
                }
                catch (Exception ex) when (ex is COMException or TimeoutException)
                {
                    return null;
                }
            },
            wait,
            TimeSpan.FromMilliseconds(200));

        return result.Success ? result.Result : null;
    }

    public AutomationElement[] FindAllByAutomationIdPrefix(string prefix)
    {
        try
        {
            var matches = new List<AutomationElement>();
            foreach (var element in MainWindow.FindAllDescendants())
            {
                try
                {
                    var id = element.Properties.AutomationId.ValueOrDefault;
                    if (!string.IsNullOrEmpty(id) && id.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        matches.Add(element);
                    }
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or TimeoutException)
                {
                }
            }

            return matches.ToArray();
        }
        catch (Exception ex) when (ex is COMException or TimeoutException)
        {
            return [];
        }
    }

    public AutomationElement FindByAutomationIdPrefix(string prefix, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(15);
        var result = Retry.WhileNull(
            () =>
            {
                if (HasExited)
                {
                    throw new InvalidOperationException($"projectFrameCut exited unexpectedly while waiting for prefix '{prefix}'.");
                }

                return FindAllByAutomationIdPrefix(prefix).FirstOrDefault();
            },
            wait,
            TimeSpan.FromMilliseconds(250));

        if (!result.Success || result.Result is null)
        {
            CaptureScreenshot($"missing_prefix_{SanitizeFileName(prefix)}.png");
            throw new AssertFailedException($"Could not find element with AutomationId prefix '{prefix}' within {wait.TotalSeconds:0.#}s.");
        }

        return result.Result;
    }

    public bool WaitUntilGoneByAutomationId(string automationId, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        return Retry.WhileTrue(
            () =>
            {
                if (HasExited)
                {
                    return false;
                }

                try
                {
                    return MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(automationId)) is not null;
                }
                catch (Exception ex) when (ex is COMException or TimeoutException)
                {
                    return false;
                }
            },
            wait,
            TimeSpan.FromMilliseconds(200)).Success;
    }

    public void ClickAtPointFromRightEdge(AutomationElement element, int offsetFromRight, int offsetY = 0)
    {
        if (element.Patterns.ScrollItem.TryGetPattern(out var scrollItem))
        {
            scrollItem.ScrollIntoView();
        }

        var rect = element.BoundingRectangle;
        var point = new Point(
            rect.Right + offsetFromRight,
            (int)Math.Round(rect.Top + rect.Height / 2.0) + offsetY);
        Mouse.MoveTo(point);
        Mouse.LeftClick();
        Wait.UntilInputIsProcessed();
    }

    public void ClickElementCenter(AutomationElement element)
    {
        if (element.Patterns.ScrollItem.TryGetPattern(out var scrollItem))
        {
            scrollItem.ScrollIntoView();
        }

        element.Click();
        Wait.UntilInputIsProcessed();
    }

    public bool? GetToggleStateByAutomationId(string automationId, TimeSpan? timeout = null)
    {
        var element = FindByAutomationId(automationId, timeout);
        if (element.Patterns.Toggle.TryGetPattern(out var togglePattern))
        {
            return togglePattern.ToggleState.ValueOrDefault switch
            {
                ToggleState.On => true,
                ToggleState.Off => false,
                _ => null,
            };
        }

        return null;
    }

    public void ToggleByAutomationId(string automationId, bool? desiredState = null, TimeSpan? timeout = null)
    {
        var element = FindByAutomationId(automationId, timeout);
        Retry.WhileException(
            () =>
            {
                if (element.Patterns.ScrollItem.TryGetPattern(out var scrollItem))
                {
                    scrollItem.ScrollIntoView();
                }

                if (element.Patterns.Toggle.TryGetPattern(out var togglePattern))
                {
                    var current = togglePattern.ToggleState.ValueOrDefault;
                    if (desiredState is null
                        || (desiredState.Value && current != ToggleState.On)
                        || (!desiredState.Value && current != ToggleState.Off))
                    {
                        togglePattern.Toggle();
                    }
                    return;
                }

                element.Click();
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200));
        Wait.UntilInputIsProcessed();
    }

    public string? TryGetContentDialogText(TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(5);
        var result = Retry.WhileNull(
            () =>
            {
                var button = FindDialogElementInApp("PrimaryButton") ?? FindDialogElementInApp("CloseButton");
                if (button is null)
                {
                    return null;
                }

                var current = button.Parent;
                for (int depth = 0; depth < 6 && current is not null; depth++)
                {
                    try
                    {
                        var className = current.Properties.ClassName.ValueOrDefault ?? string.Empty;
                        var controlType = current.Properties.ControlType.ValueOrDefault;
                        if (className.Contains("ContentDialog", StringComparison.OrdinalIgnoreCase)
                            || controlType == ControlType.Window
                            || depth == 3)
                        {
                            var texts = new List<string>();
                            foreach (var desc in current.FindAllDescendants())
                            {
                                try
                                {
                                    var t = GetElementText(desc);
                                    if (!string.IsNullOrWhiteSpace(t))
                                    {
                                        texts.Add(t);
                                    }
                                }
                                catch
                                {
                                }
                            }

                            if (texts.Count > 1)
                            {
                                return string.Join(Environment.NewLine, texts.Distinct());
                            }
                        }
                    }
                    catch
                    {
                    }

                    current = current.Parent;
                }

                return GetElementText(button);
            },
            wait,
            TimeSpan.FromMilliseconds(200));

        return result.Success ? result.Result : null;
    }

    public void WaitForContentDialogButtonAndClick(string buttonAutomationId, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(15);
        var result = Retry.WhileNull(
            () =>
            {
                if (HasExited)
                {
                    throw new InvalidOperationException($"projectFrameCut exited unexpectedly while waiting for dialog button '{buttonAutomationId}'.");
                }

                return FindDialogElementInApp(buttonAutomationId);
            },
            wait,
            TimeSpan.FromMilliseconds(200));

        if (!result.Success || result.Result is null)
        {
            CaptureScreenshot($"missing_dialog_{SanitizeFileName(buttonAutomationId)}.png");
            throw new AssertFailedException($"Could not find ContentDialog button '{buttonAutomationId}' within {wait.TotalSeconds:0.#}s.");
        }

        ActivateElement(result.Result);
        Wait.UntilInputIsProcessed();
    }

    public AutomationElement? FindElementByNameInApp(string name, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        var result = Retry.WhileNull(
            () =>
            {
                if (HasExited)
                {
                    return null;
                }

                try
                {
                    var insideMain = MainWindow.FindFirstDescendant(cf => cf.ByName(name));
                    if (insideMain is not null)
                    {
                        return insideMain;
                    }
                }
                catch (Exception ex) when (ex is COMException or TimeoutException)
                {
                }

                try
                {
                    foreach (var topLevel in Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(Application.ProcessId)))
                    {
                        try
                        {
                            var found = topLevel.FindFirstDescendant(cf => cf.ByName(name));
                            if (found is not null)
                            {
                                return found;
                            }
                        }
                        catch (Exception ex) when (ex is COMException or TimeoutException)
                        {
                        }
                    }
                }
                catch (Exception ex) when (ex is COMException or TimeoutException)
                {
                }

                return null;
            },
            wait,
            TimeSpan.FromMilliseconds(200));

        return result.Success ? result.Result : null;
    }

    private AutomationElement? FindDialogElementInApp(string automationId)
    {
        try
        {
            var insideMain = MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
            if (insideMain is not null)
            {
                return insideMain;
            }
        }
        catch (Exception ex) when (ex is COMException or TimeoutException)
        {
        }

        try
        {
            foreach (var topLevel in Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(Application.ProcessId)))
            {
                try
                {
                    var found = topLevel.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
                    if (found is not null)
                    {
                        return found;
                    }
                }
                catch (Exception ex) when (ex is COMException or TimeoutException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is COMException or TimeoutException)
        {
        }

        return null;
    }

    public AutomationElement FindByAutomationId(string automationId, TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(15);
        var result = Retry.WhileNull(
            () =>
            {
                if (HasExited)
                {
                    throw new InvalidOperationException($"projectFrameCut exited unexpectedly while waiting for '{automationId}'.");
                }

                try
                {
                    return MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
                }
                catch (Exception ex) when (ex is COMException or TimeoutException)
                {
                    return null;
                }
            },
            wait,
            TimeSpan.FromMilliseconds(200));

        if (!result.Success || result.Result is null)
        {
            CaptureScreenshot($"missing_{SanitizeFileName(automationId)}.png");
            throw new AssertFailedException($"Could not find element with AutomationId '{automationId}' within {wait.TotalSeconds:0.#}s.");
        }

        return result.Result;
    }

    public void ActivateElement(AutomationElement element)
    {
        if (element.Patterns.Invoke.TryGetPattern(out var invokePattern))
        {
            invokePattern.Invoke();
            return;
        }

        if (element.Patterns.SelectionItem.TryGetPattern(out var selectionItemPattern))
        {
            selectionItemPattern.Select();
            return;
        }

        element.Click();
    }

    public void ClickByAutomationId(string automationId, TimeSpan? timeout = null)
    {
        var element = FindByAutomationId(automationId, timeout);
        Retry.WhileException(
            () =>
            {
                if (element.Patterns.ScrollItem.TryGetPattern(out var scrollItem))
                {
                    scrollItem.ScrollIntoView();
                }

                ActivateElement(element);
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200));
    }

    public void SetTextByAutomationId(string automationId, string text, TimeSpan? timeout = null)
    {
        var element = FindByAutomationId(automationId, timeout);
        if (element.Patterns.Value.TryGetPattern(out var valuePattern) && !valuePattern.IsReadOnly.ValueOrDefault)
        {
            valuePattern.SetValue(text);
            return;
        }

        element.Focus();
        var textBox = element.AsTextBox();
        textBox.Text = text;
        Wait.UntilInputIsProcessed();
    }

    public static string GetElementText(AutomationElement element)
    {
        if (!string.IsNullOrEmpty(element.Name))
        {
            return element.Name;
        }

        if (element.Patterns.Value.TryGetPattern(out var valuePattern))
        {
            var value = valuePattern.Value.ValueOrDefault;
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        if (element.Patterns.Text.TryGetPattern(out var textPattern))
        {
            var text = textPattern.DocumentRange.GetText(-1);
            if (!string.IsNullOrEmpty(text))
            {
                return text;
            }
        }

        return string.Empty;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int width, int height, bool repaint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private const uint SpiGetWorkArea = 0x0030;
    private const int SwRestore = 9;

    public void SnapToGridSlot(int slotIndex, int columns, int rows)
    {
        if (columns <= 0 || rows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(columns), "Grid dimensions must be positive.");
        }

        var hwnd = MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var workArea = new RECT();
        if (!SystemParametersInfo(SpiGetWorkArea, 0, ref workArea, 0)
            || workArea.Right <= workArea.Left
            || workArea.Bottom <= workArea.Top)
        {
            workArea = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        }

        int totalWidth = workArea.Right - workArea.Left;
        int totalHeight = workArea.Bottom - workArea.Top;
        int cellWidth = totalWidth / columns;
        int cellHeight = totalHeight / rows;
        int col = slotIndex % columns;
        int row = (slotIndex / columns) % rows;

        ShowWindow(hwnd, SwRestore);
        MoveWindow(
            hwnd,
            workArea.Left + col * cellWidth,
            workArea.Top + row * cellHeight,
            cellWidth,
            cellHeight,
            repaint: true);
        Wait.UntilInputIsProcessed();
    }

    public string CaptureScreenshot(string fileName)
    {
        var outputDir = Path.Combine(RepoRootDirectory, "TestResults", "ui-screenshots");
        Directory.CreateDirectory(outputDir);
        var fullPath = Path.Combine(outputDir, SanitizeFileName(fileName));

        try
        {
            using var image = Capture.Element(MainWindow);
            image.ToFile(fullPath);
            return fullPath;
        }
        catch
        {
            try
            {
                using var image = Capture.Screen();
                image.Bitmap.Save(fullPath, System.Drawing.Imaging.ImageFormat.Png);
                return fullPath;
            }
            catch
            {
                return fullPath;
            }
        }
    }

    [ComImport]
    [Guid("2e941141-7f97-4756-ba1d-9decde894a3d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication(
            [In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [In, MarshalAs(UnmanagedType.LPWStr)] string? arguments,
            [In] ActivateOptions options,
            out uint processId);

        [PreserveSig]
        int ActivateForFile(
            [In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [In] IntPtr itemArray,
            [In, MarshalAs(UnmanagedType.LPWStr)] string verb,
            out uint processId);

        [PreserveSig]
        int ActivateForProtocol(
            [In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [In] IntPtr itemArray,
            out uint processId);
    }

    [ComImport]
    [Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager
    {
    }

    [Flags]
    private enum ActivateOptions : uint
    {
        None = 0x00000000,
        DesignMode = 0x00000001,
        NoErrorUI = 0x00000002,
        NoSplashScreen = 0x00000004,
    }

    private static Process ActivatePackagedApplication(string appUserModelId, string arguments)
    {
        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
        try
        {
            var hr = manager.ActivateApplication(appUserModelId, arguments, ActivateOptions.None, out var pid);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            if (pid == 0)
            {
                throw new InvalidOperationException($"Activating APPX package '{appUserModelId}' returned process ID 0.");
            }

            return Process.GetProcessById((int)pid);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Failed to activate installed APPX package '{appUserModelId}' with arguments '{arguments}': {ex.Message}",
                ex);
        }
        finally
        {
            Marshal.FinalReleaseComObject(manager);
        }
    }

    private static UiTestConfig LoadConfig(string repoRoot)
    {
        var searchDirectories = new[]
        {
            AppContext.BaseDirectory,
            Path.Combine(repoRoot, "tests", "projectFrameCut.UI.Tests"),
        };

        var candidates = searchDirectories
            .SelectMany(dir => new[]
            {
                Path.Combine(dir, LocalConfigFileName),
                Path.Combine(dir, DefaultConfigFileName),
            });

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var config = JsonSerializer.Deserialize<UiTestConfig>(File.ReadAllText(path));
                if (config is not null)
                {
                    return config;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to parse UI test config file '{path}': {ex.Message}", ex);
            }
        }

        return new UiTestConfig();
    }

    private static string? ResolveFfmpegRoot(string? explicitFfmpegRoot, UiTestConfig config)
    {
        var candidate = !string.IsNullOrWhiteSpace(explicitFfmpegRoot)
            ? explicitFfmpegRoot
            : Environment.GetEnvironmentVariable(FfmpegRootEnvVar);

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = config.FfmpegRoot;
        }

        return string.IsNullOrWhiteSpace(candidate) ? null : Path.GetFullPath(candidate.Trim());
    }

    private static LaunchTarget ResolveLaunchTarget(UiTestConfig config)
    {
        var explicitCliPath = GetConfiguredValue(CliPathEnvVar, config.CliPath);
        if (!string.IsNullOrWhiteSpace(explicitCliPath))
        {
            explicitCliPath = File.Exists(explicitCliPath) ? Path.GetFullPath(explicitCliPath) : explicitCliPath;
        }

        var envAppPath = GetConfiguredValue(AppPathEnvVar, null);
        var envAumid = GetConfiguredValue(AppUserModelIdEnvVar, null);
        var envPfn = GetConfiguredValue(PackageFamilyNameEnvVar, null);

        if (!string.IsNullOrWhiteSpace(envAppPath))
        {
            return CreateUnpackagedLaunchTarget(envAppPath, explicitCliPath);
        }

        if (!string.IsNullOrWhiteSpace(envAumid))
        {
            return CreateExplicitAumidLaunchTarget(envAumid, envPfn ?? config.PackageFamilyName?.Trim(), explicitCliPath);
        }

        if (!string.IsNullOrWhiteSpace(envPfn))
        {
            var installedByEnvPfn = FindInstalledPackage(envPfn);
            if (installedByEnvPfn is not null)
            {
                return installedByEnvPfn with { CliExecutablePath = explicitCliPath ?? installedByEnvPfn.CliExecutablePath };
            }

            throw new InvalidOperationException(
                $"Could not find an installed projectFrameCut APPX/MSIX package matching '{envPfn}' (from {PackageFamilyNameEnvVar}).");
        }

        var configAppPath = GetConfiguredValue(AppPathEnvVar, config.AppPath);
        if (!string.IsNullOrWhiteSpace(configAppPath))
        {
            return CreateUnpackagedLaunchTarget(configAppPath, explicitCliPath);
        }

        var configAumid = config.AppUserModelId?.Trim();
        var configPfn = config.PackageFamilyName?.Trim();

        if (!string.IsNullOrWhiteSpace(configAumid))
        {
            return CreateExplicitAumidLaunchTarget(configAumid, configPfn, explicitCliPath);
        }

        var installed = FindInstalledPackage(configPfn);
        if (installed is not null)
        {
            var cliPath = explicitCliPath ?? installed.CliExecutablePath;
            return installed with { CliExecutablePath = cliPath };
        }

        var searchedNames = string.Join(", ", PreferredPackageNames);
        var filterHint = string.IsNullOrWhiteSpace(configPfn) ? string.Empty : $" matching '{configPfn}'";
        throw new InvalidOperationException(
            $"Could not find an installed projectFrameCut APPX/MSIX package{filterHint} (searched: {searchedNames}). " +
            $"Install the package locally, configure packageFamilyName/appUserModelId in {DefaultConfigFileName} " +
            $"(or {PackageFamilyNameEnvVar}/{AppUserModelIdEnvVar}), or explicitly set appPath/{AppPathEnvVar} to launch an unpackaged executable.");
    }

    private static LaunchTarget CreateUnpackagedLaunchTarget(string appPath, string? explicitCliPath)
    {
        var fullAppPath = Path.GetFullPath(appPath);
        if (!File.Exists(fullAppPath))
        {
            throw new FileNotFoundException(
                $"Configured UI test appPath '{fullAppPath}' does not exist.",
                fullAppPath);
        }

        return new LaunchTarget(
            IsPackaged: false,
            PackageName: null,
            PackageFamilyName: null,
            PackageFullName: null,
            AppUserModelId: null,
            ExecutablePath: fullAppPath,
            CliExecutablePath: explicitCliPath ?? fullAppPath);
    }

    private static LaunchTarget CreateExplicitAumidLaunchTarget(string aumid, string? fallbackPfn, string? explicitCliPath)
    {
        var separator = aumid.IndexOf('!');
        var pfn = separator > 0 ? aumid[..separator] : fallbackPfn;
        var packageName = ExtractPackageNameFromFamilyName(pfn);
        var cliPath = explicitCliPath ?? FindExecutionAlias(packageName, version: null);
        return new LaunchTarget(
            IsPackaged: true,
            PackageName: packageName,
            PackageFamilyName: pfn,
            PackageFullName: null,
            AppUserModelId: aumid,
            ExecutablePath: null,
            CliExecutablePath: cliPath);
    }

    private static string? GetConfiguredValue(string envVarName, string? configValue)
    {
        var envValue = Environment.GetEnvironmentVariable(envVarName);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            return envValue.Trim();
        }

        return string.IsNullOrWhiteSpace(configValue) ? null : configValue.Trim();
    }

    private static string? ExtractPackageNameFromFamilyName(string? packageFamilyName)
    {
        if (string.IsNullOrWhiteSpace(packageFamilyName))
        {
            return null;
        }

        var idx = packageFamilyName.LastIndexOf('_');
        return idx > 0 ? packageFamilyName[..idx] : packageFamilyName;
    }

    private static int GetPackagePreferenceOrder(string packageName)
    {
        for (int i = 0; i < PreferredPackageNames.Length; i++)
        {
            if (string.Equals(PreferredPackageNames[i], packageName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    private static LaunchTarget? FindInstalledPackage(string? packageFamilyNameFilter)
    {
        try
        {
            var packageManager = new Windows.Management.Deployment.PackageManager();
            var candidates = packageManager.FindPackagesForUser(string.Empty)
                .Where(pkg =>
                {
                    if (!string.IsNullOrWhiteSpace(packageFamilyNameFilter))
                    {
                        return string.Equals(pkg.Id.FamilyName, packageFamilyNameFilter, StringComparison.OrdinalIgnoreCase);
                    }

                    return PreferredPackageNames.Any(name =>
                        string.Equals(pkg.Id.Name, name, StringComparison.OrdinalIgnoreCase));
                })
                .Select(pkg =>
                {
                    var v = pkg.Id.Version;
                    var version = new Version(v.Major, v.Minor, v.Build, v.Revision);
                    return (Package: pkg, Version: version, Priority: GetPackagePreferenceOrder(pkg.Id.Name));
                })
                .OrderBy(item => item.Priority)
                .ThenByDescending(item => item.Version)
                .ToList();

            var selected = candidates.FirstOrDefault();
            if (selected.Package is not null)
            {
                var pkg = selected.Package;
                var cliPath = FindExecutionAlias(pkg.Id.Name, selected.Version);
                return new LaunchTarget(
                    IsPackaged: true,
                    PackageName: pkg.Id.Name,
                    PackageFamilyName: pkg.Id.FamilyName,
                    PackageFullName: pkg.Id.FullName,
                    AppUserModelId: $"{pkg.Id.FamilyName}!App",
                    ExecutablePath: null,
                    CliExecutablePath: cliPath);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or COMException or PlatformNotSupportedException)
        {
            // Fall through to WindowsApps directory discovery.
        }

        return FindInstalledPackageFromWindowsApps(packageFamilyNameFilter);
    }

    private static LaunchTarget? FindInstalledPackageFromWindowsApps(string? packageFamilyNameFilter)
    {
        var windowsAppsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps");
        if (!Directory.Exists(windowsAppsDir))
        {
            return null;
        }

        var familyDirs = Directory.EnumerateDirectories(windowsAppsDir)
            .Select(dir => Path.GetFileName(dir))
            .Where(dirName => !string.IsNullOrEmpty(dirName))
            .Select(dirName => (FamilyName: dirName, PackageName: ExtractPackageNameFromFamilyName(dirName)))
            .Where(entry => !string.IsNullOrEmpty(entry.PackageName))
            .Where(entry =>
            {
                if (!string.IsNullOrWhiteSpace(packageFamilyNameFilter))
                {
                    return string.Equals(entry.FamilyName, packageFamilyNameFilter, StringComparison.OrdinalIgnoreCase);
                }

                return PreferredPackageNames.Any(name =>
                    string.Equals(entry.PackageName, name, StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(entry => GetPackagePreferenceOrder(entry.PackageName!))
            .ToList();

        var match = familyDirs.FirstOrDefault();
        if (string.IsNullOrEmpty(match.FamilyName))
        {
            return null;
        }

        return new LaunchTarget(
            IsPackaged: true,
            PackageName: match.PackageName,
            PackageFamilyName: match.FamilyName,
            PackageFullName: null,
            AppUserModelId: $"{match.FamilyName}!App",
            ExecutablePath: null,
            CliExecutablePath: FindExecutionAlias(match.PackageName, version: null));
    }

    private static string? FindExecutionAlias(string? packageName, Version? version)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return null;
        }

        var windowsAppsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps");
        if (!Directory.Exists(windowsAppsDir))
        {
            return null;
        }

        if (version is not null)
        {
            var exact = Path.Combine(windowsAppsDir, $"{ExecutionAliasPrefix}{packageName}_{version}.exe");
            if (File.Exists(exact))
            {
                return exact;
            }
        }

        var prefix = $"{ExecutionAliasPrefix}{packageName}_";
        var matches = Directory.EnumerateFiles(windowsAppsDir, $"{prefix}*.exe")
            .Select(path =>
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                var versionPart = fileName.Length > prefix.Length ? fileName[prefix.Length..] : string.Empty;
                Version.TryParse(versionPart, out var parsedVersion);
                return (Path: path, Version: parsedVersion ?? new Version(0, 0));
            })
            .OrderByDescending(item => item.Version)
            .FirstOrDefault();

        return matches.Path;
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "projectFrameCut.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing projectFrameCut.sln.");
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    private static int? TryReadDaemonProcessId(string basicDataDirectory)
    {
        var descriptorPath = Path.Combine(basicDataDirectory, "daemon", "daemon.json");
        try
        {
            if (!File.Exists(descriptorPath))
            {
                return null;
            }

            using var stream = new FileStream(descriptorPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("ProcessId", out var pidElement)
                && pidElement.TryGetInt32(out var pid)
                && pid > 0)
            {
                return pid;
            }
        }
        catch
        {
            // Best effort read during teardown.
        }

        return null;
    }

    private static void ShutdownIsolatedDaemon(string? executablePath, string basicDataDirectory, string userDataDirectory)
    {
        var daemonLockPath = Path.Combine(basicDataDirectory, "daemon", "daemon.lock");
        var daemonPid = TryReadDaemonProcessId(basicDataDirectory);
        if (daemonPid is null && !File.Exists(daemonLockPath))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    WorkingDirectory = ResolveDefaultWorkingDirectory(executablePath),
                    Arguments = $"daemon --shutdown --dataRoot=\"{basicDataDirectory}\" --userDataRoot=\"{userDataDirectory}\" --forceRouteToCLI",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };

                using var shutdownProcess = Process.Start(startInfo);
                if (shutdownProcess is not null)
                {
                    shutdownProcess.BeginOutputReadLine();
                    shutdownProcess.BeginErrorReadLine();
                    if (!shutdownProcess.WaitForExit(10_000))
                    {
                        try { shutdownProcess.Kill(entireProcessTree: true); } catch { }
                    }
                }
            }
            catch
            {
                // Fall through to PID-based cleanup.
            }
        }

        daemonPid ??= TryReadDaemonProcessId(basicDataDirectory);
        if (daemonPid is int pid)
        {
            try
            {
                using var daemonProcess = Process.GetProcessById(pid);
                if (!daemonProcess.HasExited)
                {
                    daemonProcess.Kill(entireProcessTree: true);
                    daemonProcess.WaitForExit(5_000);
                }
            }
            catch
            {
                // Process already exited or cannot be accessed.
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup for temp test data.
        }
    }

    public void Dispose()
    {
        try
        {
            if (!HasExited)
            {
                try
                {
                    MainWindow.Close();
                }
                catch
                {
                }

                if (!Application.WaitWhileMainHandleIsMissing(TimeSpan.FromSeconds(5)))
                {
                    // Ignore handle check outcome before fallback exit wait.
                }

                var exited = Retry.WhileFalse(
                    () => HasExited,
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromMilliseconds(200)).Success;

                if (!exited)
                {
                    Application.Kill();
                }
            }
        }
        catch
        {
            try { Application.Kill(); } catch { }
        }
        finally
        {
            try { Application.Dispose(); } catch { }
            try { Automation.Dispose(); } catch { }
            if (_ownsDataDirectories)
            {
                ShutdownIsolatedDaemon(CliExecutablePath, BasicDataDirectory, UserDataDirectory);
                TryDeleteDirectory(TempRootDirectory);
            }
        }
    }
}
