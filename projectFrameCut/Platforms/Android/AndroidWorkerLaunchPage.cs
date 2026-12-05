using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using projectFrameCut.Setting.SettingManager;
using System.Threading.Channels;

namespace projectFrameCut.Platforms.Android;

internal enum AndroidWorkerLaunchMethod { Shizuku = 1, Adb, BuiltIn }

internal sealed class AndroidWorkerLaunchCanceledException() : OperationCanceledException(Localized._Cancel) { }

internal sealed class AndroidWorkerLaunchPage : ContentPage
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly CancellationTokenSource _cancel;

    private AndroidWorkerLaunchPage(CancellationTokenSource cancel) => _cancel = cancel;

    protected override bool OnBackButtonPressed()
    {
        _cancel.Cancel();
        return true;
    }

    internal static async Task<T> ShowAsync<T>(Func<AndroidWorkerLaunchMethod, Func<string, Task>, CancellationToken, Task<T>> start,
        CancellationToken cancellationToken, AndroidWorkerLaunchMethod? projectLaunchMethod = null, string? failure = null)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await MainThread.InvokeOnMainThreadAsync(() =>
                ShowCoreAsync(start, cancellationToken, projectLaunchMethod, failure)).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    private static async Task<T> ShowCoreAsync<T>(Func<AndroidWorkerLaunchMethod, Func<string, Task>, CancellationToken, Task<T>> start,
        CancellationToken cancellationToken, AndroidWorkerLaunchMethod? projectLaunchMethod, string? failure)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var navigation = App.GetCurrentPage()?.Navigation ?? throw new IOException("No active window can start the Android worker.");
        var res = SettingsManager.SettingLocalizedResources;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var methods = Channel.CreateBounded<AndroidWorkerLaunchMethod>(1);
        CancellationTokenSource? adbAttempt = null;
        var choices = new VerticalStackLayout { Spacing = 8 };
        var builtInChoice = projectLaunchMethod.HasValue
            ? AddChoice(BuiltInLabel(failure is not null), AndroidWorkerLaunchMethod.BuiltIn)
            : null;
        var shizukuChoice = AddChoice("Shizuku", AndroidWorkerLaunchMethod.Shizuku);
        var adbChoice = AddChoice(res.Plugin_AndroidWorker_ManualAdb, AndroidWorkerLaunchMethod.Adb);

        var status = new Label { IsVisible = !string.IsNullOrWhiteSpace(failure), Text = failure };
        var progress = new ActivityIndicator { IsVisible = false };
        var adb = new VerticalStackLayout { Spacing = 8, IsVisible = false };
        adb.Children.Add(new Label { Text = res.Plugin_AndroidWorker_AdbInstructions });
        var command = new Label { LineBreakMode = LineBreakMode.CharacterWrap, FontFamily = "Font_CodeBlock" };
        var command2 = new Label { LineBreakMode = LineBreakMode.CharacterWrap, TextColor = Colors.Gray, FontSize = 12, FontFamily = "Font_CodeBlock", };
        adb.Children.Add(command);
        var copy = new Button { Text = res.Plugin_AndroidWorker_CopyAdb, IsEnabled = false };
        copy.Clicked += async (_, _) =>
        {
            try { await Clipboard.Default.SetTextAsync(command.Text); }
            catch (Exception ex) { ShowStatus(ex.Message); }
        };
        adb.Children.Add(copy);
        adb.Children.Add(new Label { Text = res.Plugin_AndroidWorker_ShellInstructions, LineBreakMode = LineBreakMode.CharacterWrap, TextColor = Colors.Gray, FontSize = 12 });
        adb.Children.Add(command2);

        var stop = new Button { Text = Localized._Cancel };
        stop.Clicked += (_, _) => cancel.Cancel();
        var page = new AndroidWorkerLaunchPage(cancel)
        {
            Content = new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Padding = 24,
                    Spacing = 12,
                    Children =
                    {
                        new Label { Text = res.Plugin_AndroidWorker_LaunchTitle, FontSize = 22 },
                        choices, progress, status, adb, stop,
                    },
                },
            },
        };
        page.Disappearing += PageDisappearing;
        try
        {
            await navigation.PushModalAsync(page);
            if (projectLaunchMethod == AndroidWorkerLaunchMethod.Adb)
                methods.Writer.TryWrite(AndroidWorkerLaunchMethod.Adb);
            while (true)
            {
                var method = await methods.Reader.ReadAsync(cancel.Token);
                adb.IsVisible = method == AndroidWorkerLaunchMethod.Adb;
                using var attempt = adb.IsVisible && builtInChoice is not null
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancel.Token)
                    : null;
                adbAttempt = attempt;
                var ct = attempt?.Token ?? cancel.Token;
                choices.IsEnabled = attempt is not null;
                shizukuChoice.IsEnabled = adbChoice.IsEnabled = attempt is null;
                command.Text = string.Empty;
                command2.Text = string.Empty;
                copy.IsEnabled = false;
                progress.IsVisible = progress.IsRunning = true;
                try
                {
                    return await Task.Run(() => start(method, bootstrapPath => MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        command.Text = $"adb shell sh {bootstrapPath}";
                        command2.Text = bootstrapPath;
                        copy.IsEnabled = true;
                    }), ct), ct);
                }
                catch (OperationCanceledException) when (attempt?.IsCancellationRequested == true && !cancel.IsCancellationRequested) { }
                catch (Exception ex) when (!cancel.IsCancellationRequested)
                {
                    Log(ex, $"Start Android worker through {method}");
                    ShowStatus(ex.Message);
                    if (builtInChoice is not null)
                        builtInChoice.Text = BuiltInLabel(true);
                }
                finally
                {
                    adbAttempt = null;
                    choices.IsEnabled = false;
                }
                progress.IsVisible = progress.IsRunning = false;
                adb.IsVisible = false;
                choices.IsEnabled = shizukuChoice.IsEnabled = adbChoice.IsEnabled = true;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && cancel.IsCancellationRequested)
        {
            throw new AndroidWorkerLaunchCanceledException();
        }
        finally
        {
            page.Disappearing -= PageDisappearing;
            if (ReferenceEquals(navigation.ModalStack.LastOrDefault(), page))
                await navigation.PopModalAsync();
        }

        void PageDisappearing(object? sender, EventArgs args)
        {
            if (!navigation.ModalStack.Contains(page)) cancel.Cancel();
        }

        string BuiltInLabel(bool retry) =>
            $"{(retry ? res.AndroidProjectWorker_RetryBuiltIn : res.AndroidProjectWorker_BuiltIn)} ({AndroidBuiltInProjectWorker.LauncherFileName})";

        Button AddChoice(string label, AndroidWorkerLaunchMethod method)
        {
            var button = new Button { Text = label };
            button.Clicked += (_, _) =>
            {
                if (!choices.IsEnabled || !button.IsEnabled || !methods.Writer.TryWrite(method)) return;
                choices.IsEnabled = false;
                adbAttempt?.Cancel();
            };
            choices.Children.Add(button);
            return button;
        }

        void ShowStatus(string text)
        {
            status.Text = text;
            status.IsVisible = true;
        }
    }
}
