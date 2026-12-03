using System.Runtime.CompilerServices;
using Microsoft.Maui.Controls;
using projectFrameCut.Editing;

namespace projectFrameCut.Controls;

internal sealed class AssetTransferCanceledException : OperationCanceledException { }

internal sealed class AssetTransferPage : DimmedModalPage, IProgress<AssetTransferProgress>
{
    private static readonly ConditionalWeakTable<Window, SemaphoreSlim> WindowTransfers = new();

    private readonly CancellationTokenSource _cancellation;
    private readonly object _progressLock = new();
    private AssetTransferProgress _latest;
    private AssetTransferProgress _displayed;
    private bool _closing;
    private readonly Label _status = new() { Text = Localized.DraftPage_PleaseWait, HorizontalTextAlignment = TextAlignment.Center };
    private readonly ProgressBar _bar = new() { IsVisible = false };
    private readonly ActivityIndicator _spinner = new() { IsRunning = true };
    private readonly Button _cancel = new() { Text = Localized._Cancel, HorizontalOptions = LayoutOptions.Center };

    private AssetTransferPage(string title, string fileName, CancellationTokenSource cancellation)
    {
        _cancellation = cancellation;
        Content = new Grid
        {
            Children =
            {
                CreateModalPanel(new VerticalStackLayout
                {
                    MinimumWidthRequest = 220,
                    Spacing = 12,
                    Children =
                    {
                        new Label { Text = title, FontAttributes = FontAttributes.Bold, FontSize = 20, HorizontalTextAlignment = TextAlignment.Center },
                        new Label { Text = fileName, HorizontalTextAlignment = TextAlignment.Center, MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation },
                        _bar, _spinner, _status, _cancel
                    }
                }, 440)
            }
        };
        _cancel.Clicked += async (_, _) => await CancelAsync();
        Loaded += (_, _) => _cancel.Focus();
    }

    internal static async Task<T> RunAsync<T>(Page owner, string title, string fileName,
        Func<IProgress<AssetTransferProgress>?, CancellationToken, Task<T>> transfer, CancellationToken ct = default)
    {
        if (!MainThread.IsMainThread)
            return await MainThread.InvokeOnMainThreadAsync(() => RunAsync(owner, title, fileName, transfer, ct));
        if (owner.Window is not { } window) return await Task.Run(() => transfer(null, ct), ct);

        var gate = WindowTransfers.GetValue(window, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (owner.Window != window) throw new AssetTransferCanceledException();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var page = new AssetTransferPage(title, fileName, cancellation);
            var navigation = owner.Navigation;
            var titleBar = window.TitleBar;
            var timer = owner.Dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(120);
            timer.Tick += (_, _) => page.UpdateProgress();
            try
            {
                if (titleBar is not null) window.TitleBar = null;
                await navigation.PushModalAsync(page, false);
                timer.Start();
                return await Task.Run(() => transfer(page, cancellation.Token), cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new AssetTransferCanceledException();
            }
            finally
            {
                page._closing = true;
                timer.Stop();
                try
                {
                    if (navigation.ModalStack.LastOrDefault() == page) await navigation.PopModalAsync(false);
                }
                finally
                {
                    if (titleBar is not null && window.TitleBar is null) window.TitleBar = titleBar;
                }
            }
        }
        finally { gate.Release(); }
    }

    void IProgress<AssetTransferProgress>.Report(AssetTransferProgress progress)
    {
        lock (_progressLock) _latest = progress;
    }

    private void UpdateProgress()
    {
        AssetTransferProgress progress;
        lock (_progressLock) progress = _latest;
        if (progress == _displayed || _cancellation.IsCancellationRequested) return;
        _displayed = progress;

        if (progress.TotalBytes is > 0)
        {
            _bar.Progress = Math.Clamp((double)progress.BytesTransferred / progress.TotalBytes.Value, 0, 1);
            _bar.IsVisible = true;
            _status.Text = $"{FormatSize(progress.BytesTransferred)} / {FormatSize(progress.TotalBytes.Value)} ({_bar.Progress:P0})";
        }
        else if (progress.BytesTransferred > 0)
        {
            _status.Text = FormatSize(progress.BytesTransferred);
        }

        _spinner.IsVisible = !_bar.IsVisible || progress.IsFinalizing;
        _spinner.IsRunning = _spinner.IsVisible;
        if (progress.IsFinalizing)
        {
            _status.Text = Localized.DraftPage_PrepareAsset;
            _cancel.IsEnabled = false;
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} B",
        < 1024 * 1024 => $"{bytes / 1024d:N1} KiB",
        _ => $"{bytes / (1024d * 1024d):N1} MiB"
    };

    private async Task CancelAsync()
    {
        Task cancellation;
        lock (_progressLock)
        {
            if (_closing || _latest.IsFinalizing || _cancellation.IsCancellationRequested) return;
            cancellation = _cancellation.CancelAsync();
        }
        _cancel.IsEnabled = false;
        _status.Text = Localized.DraftPage_Tasks_Status_Cancelling;
        try { await cancellation; }
        catch (Exception ex) { Log(ex, "Cancel asset transfer", this); }
    }

    protected override bool OnBackButtonPressed()
    {
        _ = CancelAsync();
        return true;
    }
}
