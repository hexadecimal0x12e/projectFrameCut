using System.Runtime.CompilerServices;
using Microsoft.Maui.Animations;
using Microsoft.Maui.Dispatching;
using Microsoft.UI.Dispatching;
using projectFrameCut.ApplicationAPIBase.Localize;
using projectFrameCut.Setting.SettingManager;
using WinUiApplication = Microsoft.UI.Xaml.Application;
using WinUiDispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;

namespace projectFrameCut.UI.UnitTests;

/// <summary>
/// Initializes an isolated headless MAUI Controls + SettingsManager + WinUI 3 STA thread environment
/// so XAML/C# MAUI views and builders can be instantiated and tested deterministically in-process.
/// </summary>
internal static class MauiUnitTestEnvironment
{
    private static readonly object InitGate = new();
    private static bool _initialized;
    private static string? _tempRoot;
    private static Thread? _uiThread;
    private static WinUiDispatcherQueue? _uiDispatcherQueue;
    private static Exception? _initException;

    public static string TempRoot
    {
        get
        {
            EnsureInitialized();
            return _tempRoot!;
        }
    }

    public static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        lock (InitGate)
        {
            if (_initialized)
            {
                return;
            }

            try
            {
                Microsoft.Windows.ApplicationModel.DynamicDependency.Bootstrap.Initialize(0x00020005);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Failed to initialize Windows App SDK bootstrapper (0x00020005) for UI component unit tests: {ex.Message}",
                    ex);
            }

            Environment.SetEnvironmentVariable("PJFC_DISABLE_SETTING_SAVE", "1");
            _tempRoot = Path.Combine(Path.GetTempPath(), "pjfc-ui-unit-" + Guid.NewGuid().ToString("N"));
            var basicDir = Path.Combine(_tempRoot, "basic");
            var userDir = Path.Combine(_tempRoot, "user");
            var cacheDir = Path.Combine(_tempRoot, "cache");
            Directory.CreateDirectory(basicDir);
            Directory.CreateDirectory(userDir);
            Directory.CreateDirectory(cacheDir);

            MauiProgram.SetCliRuntimePaths(userDir, basicDir, cacheDir);
            if (SettingsManager.Settings is null)
            {
                SettingsManager.InitializeReadOnly(basicDir);
            }

            const string preferredLocale = "zh-CN";
            var mainMapping = global::ISimpleLocalizerBase.GetMapping();
            if (mainMapping.Count > 0)
            {
                LocalizedResources.SimpleLocalizerBaseGeneratedHelper.Localized = mainMapping.TryGetValue(preferredLocale, out var mainZh)
                    ? mainZh
                    : mainMapping.First().Value;
            }

            var settingsMapping = global::ISimpleLocalizerBase_Settings.GetMapping();
            if (settingsMapping.Count > 0)
            {
                SettingsManager.SettingLocalizedResources = settingsMapping.TryGetValue(preferredLocale, out var settingsZh)
                    ? settingsZh
                    : settingsMapping.First().Value;
            }

            var ppMapping = global::ISimpleLocalizerBase_PropertyPanel.GetMapping();
            if (ppMapping.Count > 0)
            {
                LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources = ppMapping.TryGetValue(preferredLocale, out var ppZh)
                    ? ppZh
                    : ppMapping.First().Value;
            }

            var helperMapping = global::ISimpleLocalizerBase_Helper.GetMapping();
            if (helperMapping.Count > 0)
            {
                SimpleLocalizerBaseGeneratedHelper.Localized = helperMapping.TryGetValue(preferredLocale, out var helperZh)
                    ? helperZh
                    : helperMapping.First().Value;
            }

            if (APIBaseLocalizedResources.Localized is null)
            {
                var apiMapping = ApplicationAPIBaseLocalizerBase.GetMapping();
                if (apiMapping.Count > 0)
                {
                    APIBaseLocalizedResources.Localized = apiMapping.TryGetValue(preferredLocale, out var apiZh)
                        ? apiZh
                        : apiMapping.First().Value;
                }
            }

            DispatcherProvider.SetCurrent(new SynchronousDispatcherProvider());
            StartWinUiStaThread();
            if (_initException is not null)
            {
                throw new InvalidOperationException($"Failed to initialize WinUI STA thread: {_initException.Message}", _initException);
            }

            _initialized = true;
        }
    }

    private static void StartWinUiStaThread()
    {
        using var ready = new ManualResetEventSlim(false);
        _uiThread = new Thread(() =>
        {
            try
            {
                WinUiApplication.Start(_ =>
                {
                    try
                    {
                        var queue = WinUiDispatcherQueue.GetForCurrentThread();
                        _uiDispatcherQueue = queue;
                        if (queue is not null)
                        {
                            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
                        }

                        var winApp = new TestWinUiApplication();
                        GC.KeepAlive(winApp);
                        DispatcherProvider.SetCurrent(new SynchronousDispatcherProvider());
                        RuntimeHelpers.RunClassConstructor(typeof(Microsoft.Maui.Handlers.ViewHandler).TypeHandle);

                        if (Microsoft.Maui.Controls.Application.Current is null)
                        {
                            var mauiApp = new TestMauiApplication();
                            GC.KeepAlive(mauiApp);
                        }
                    }
                    catch (Exception ex)
                    {
                        _initException = ex;
                    }
                    finally
                    {
                        ready.Set();
                    }
                });
            }
            catch (Exception ex)
            {
                _initException = ex;
                ready.Set();
            }
        })
        {
            IsBackground = true,
            Name = "PJFC-UnitTest-WinUI-STA",
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        if (!ready.Wait(TimeSpan.FromSeconds(15)))
        {
            throw new TimeoutException("Timed out waiting for WinUI STA test thread to initialize.");
        }
    }

    public static void RunOnUiThread(Action action)
    {
        EnsureInitialized();
        if (Thread.CurrentThread == _uiThread)
        {
            action();
            return;
        }

        var queue = _uiDispatcherQueue ?? throw new InvalidOperationException("WinUI DispatcherQueue is not available.");
        using var done = new ManualResetEventSlim(false);
        Exception? failure = null;
        if (!queue.TryEnqueue(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        }))
        {
            throw new InvalidOperationException("Failed to enqueue work onto WinUI STA thread.");
        }

        done.Wait();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    public static Task RunOnUiThreadAsync(Func<Task> func)
    {
        EnsureInitialized();
        if (Thread.CurrentThread == _uiThread)
        {
            return func();
        }

        var queue = _uiDispatcherQueue ?? throw new InvalidOperationException("WinUI DispatcherQueue is not available.");
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(async () =>
        {
            try
            {
                await func();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }))
        {
            throw new InvalidOperationException("Failed to enqueue async work onto WinUI STA thread.");
        }

        return tcs.Task;
    }

    private sealed class TestWinUiApplication : WinUiApplication
    {
    }

    private sealed class TestMauiApplication : Microsoft.Maui.Controls.Application
    {
        public TestMauiApplication()
        {
            Handler = new TestApplicationHandler(this, new TestMauiContext());

            // Mirror projectFrameCut/Resources/Styles/MultiWindowView.xaml so MultiWindowView / MultiWindowItem templates resolve StaticResource/DynamicResource keys.
            Resources["MultiWindowItemDefaultTitle"] = "Window";
            Resources["MultiWindowItemDefaultWidth"] = 400d;
            Resources["MultiWindowItemDefaultHeight"] = 300d;
            Resources["MultiWindowItemMinimumWidth"] = 240d;
            Resources["MultiWindowItemMinimumHeight"] = 120d;
            Resources["MultiWindowItemMinimizedHeight"] = 35d;
            Resources["MultiWindowItemTitleBarHeight"] = 32d;
            Resources["MultiWindowItemStandaloneTitleBarHeight"] = 50d;
            Resources["MultiWindowItemCornerRadius"] = 10d;
            Resources["MultiWindowItemBorderThickness"] = 1d;
            Resources["MultiWindowItemResizeHandleSize"] = 10d;
            Resources["MultiWindowItemOuterPadding"] = new Thickness(5);

            Resources["MultiWindowViewTaskbarHeight"] = 40d;
            Resources["MultiWindowViewTaskbarItemHeight"] = 32d;
            Resources["MultiWindowViewTaskbarItemMinimumWidth"] = 120d;
            Resources["MultiWindowViewTaskbarItemMaximumWidth"] = 200d;
            Resources["MultiWindowViewContentChooserItemHeight"] = 32d;
            Resources["MultiWindowViewLayoutOptionWidth"] = 130d;
            Resources["MultiWindowViewLayoutOptionHeight"] = 90d;

            Resources["MultiWindowViewBackgroundColor"] = Color.FromArgb("#2D2D30");
            Resources["MultiWindowItemBackgroundColorLight"] = Color.FromArgb("#EFF4F7");
            Resources["MultiWindowItemBackgroundColorDark"] = Color.FromArgb("#262D3D");
            Resources["MultiWindowItemBorderColorLight"] = Color.FromArgb("#CCCCCC");
            Resources["MultiWindowItemBorderColorDark"] = Color.FromArgb("#000000");
            Resources["MultiWindowItemTitleBarBackgroundColor"] = Colors.Transparent;
            Resources["MultiWindowItemTitleTextColorLight"] = Color.FromArgb("#1A1A1A");
            Resources["MultiWindowItemTitleTextColorDark"] = Color.FromArgb("#FFFFFF");
            Resources["MultiWindowItemTitleBarSeparatorColorLight"] = Color.FromArgb("#20000000");
            Resources["MultiWindowItemTitleBarSeparatorColorDark"] = Color.FromArgb("#15FFFFFF");

            Resources["MultiWindowItemTitleFontSize"] = 14d;
            Resources["MultiWindowItemTitleMargin"] = new Thickness(10, 0, 0, 0);
            Resources["MultiWindowItemWindowButtonSize"] = 24d;
            Resources["MultiWindowItemTitleStyle"] = new Style(typeof(Label))
            {
                Setters =
                {
                    new Setter { Property = Label.FontSizeProperty, Value = 14d },
                    new Setter { Property = View.VerticalOptionsProperty, Value = LayoutOptions.Center },
                    new Setter { Property = Label.LineBreakModeProperty, Value = LineBreakMode.TailTruncation },
                }
            };
            Resources["MultiWindowItemWindowButtonStyle"] = new Style(typeof(Border))
            {
                Setters =
                {
                    new Setter { Property = VisualElement.WidthRequestProperty, Value = 24d },
                    new Setter { Property = VisualElement.HeightRequestProperty, Value = 24d },
                    new Setter { Property = Border.StrokeShapeProperty, Value = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 4 } },
                    new Setter { Property = VisualElement.BackgroundColorProperty, Value = Colors.Transparent },
                    new Setter { Property = Border.StrokeProperty, Value = Colors.Transparent },
                    new Setter { Property = View.VerticalOptionsProperty, Value = LayoutOptions.Center },
                }
            };

            Resources["MultiWindowViewTaskbarBackgroundColor"] = Color.FromArgb("#252528");
            Resources["MultiWindowViewTaskbarItemBackgroundColor"] = Color.FromArgb("#3C3C40");
            Resources["MultiWindowViewTaskbarItemHoverColor"] = Color.FromArgb("#505055");
            Resources["MultiWindowViewTaskbarTextColor"] = Color.FromArgb("#FFFFFF");
            Resources["MultiWindowViewTaskbarTextFontSize"] = 12d;

            Resources["MultiWindowViewOverlayScrimColor"] = Color.FromArgb("#80000000");
            Resources["MultiWindowViewOverlayBackgroundColor"] = Color.FromArgb("#2D2D30");
            Resources["MultiWindowViewContentChooserBackgroundColor"] = Color.FromArgb("#CC2D2D30");
            Resources["MultiWindowViewOverlayBorderColor"] = Color.FromArgb("#3E3E42");
            Resources["MultiWindowViewOverlayTextColor"] = Color.FromArgb("#FFFFFF");
            Resources["MultiWindowViewOverlaySecondaryTextColor"] = Color.FromArgb("#808080");
            Resources["MultiWindowViewOverlayButtonColor"] = Color.FromArgb("#454545");
            Resources["MultiWindowViewLayoutPreviewBackgroundColor"] = Color.FromArgb("#1E1E1E");
            Resources["MultiWindowViewSnapPreviewColor"] = Color.FromArgb("#3F7FB5FF");
            Resources["MultiWindowViewSnapPreviewBorderColor"] = Color.FromArgb("#80B6E0FF");
        }
    }

    private sealed class ImmediateTicker : Ticker
    {
        public override void Start() { }
        public override void Stop() { }
    }

    private sealed class ImmediateAnimationManager : IAnimationManager
    {
        public ITicker Ticker { get; } = new ImmediateTicker();
        public double SpeedModifier { get; set; } = 1;
        public bool AutoStartTicker { get; set; }

        public void Add(Microsoft.Maui.Animations.Animation animation)
        {
            // Advance immediately to completion so headless UI tests do not stall or throw on FadeTo/ScaleTo/TranslateTo.
            var totalMs = Math.Max(animation.Duration * 1000d, 1000d);
            animation.Tick(totalMs);
            if (!animation.HasFinished)
            {
                try { animation.Finished?.Invoke(); } catch { }
            }
        }

        public void Remove(Microsoft.Maui.Animations.Animation animation) { }
    }

    private sealed class TestServiceProvider : IServiceProvider
    {
        private readonly IAnimationManager _animationManager = new ImmediateAnimationManager();

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IAnimationManager))
                return _animationManager;
            return null;
        }
    }

    private sealed class TestMauiContext : IMauiContext
    {
        public IServiceProvider Services { get; } = new TestServiceProvider();
        public IMauiHandlersFactory Handlers => throw new NotSupportedException();
    }

    private sealed class TestApplicationHandler(IElement virtualView, IMauiContext mauiContext) : IElementHandler
    {
        public object PlatformView => this;
        public IElement VirtualView => virtualView;
        public IMauiContext? MauiContext => mauiContext;

        public void DisconnectHandler() { }
        public void Invoke(string command, object? args = null) { }
        public void SetMauiContext(IMauiContext mauiContext) { }
        public void SetVirtualView(IElement view) { }
        public void UpdateValue(string property) { }
    }

    private sealed class SynchronousDispatcherProvider : IDispatcherProvider
    {
        private readonly SynchronousDispatcher _dispatcher = new();

        public IDispatcher? GetForCurrentThread() => _dispatcher;
    }

    private sealed class SynchronousDispatcher : IDispatcher
    {
        public bool IsDispatchRequired => false;

        public bool Dispatch(Action action)
        {
            action();
            return true;
        }

        public bool DispatchDelayed(TimeSpan delay, Action action)
        {
            _ = Task.Run(async () =>
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                }

                action();
            });
            return true;
        }

        public IDispatcherTimer CreateTimer() => new TestDispatcherTimer();
    }

    private sealed class TestDispatcherTimer : IDispatcherTimer
    {
        private CancellationTokenSource? _cts;

        public TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(100);
        public bool IsRepeating { get; set; } = true;
        public bool IsRunning { get; private set; }
        public event EventHandler? Tick;

        public void Start()
        {
            Stop();
            IsRunning = true;
            var cts = new CancellationTokenSource();
            _cts = cts;
            _ = RunAsync(cts.Token);
        }

        public void Stop()
        {
            IsRunning = false;
            var cts = Interlocked.Exchange(ref _cts, null);
            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                do
                {
                    await Task.Delay(Interval > TimeSpan.Zero ? Interval : TimeSpan.FromMilliseconds(10), ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || !IsRunning)
                    {
                        break;
                    }

                    Tick?.Invoke(this, EventArgs.Empty);
                }
                while (IsRepeating && IsRunning && !ct.IsCancellationRequested);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (!IsRepeating)
                {
                    IsRunning = false;
                }
            }
        }
    }
}
