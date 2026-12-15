using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.Services;
using projectFrameCut.ViewModels;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace projectFrameCut.Controls;

/// <summary>
/// 统一搜索覆盖层，作为页面内嵌的浮层，通过 IsVisible 控制显示/隐藏。
/// ViewModel 驱动可视状态，显示/隐藏带缩放 + 淡入淡出动画。
/// </summary>
public partial class UnifiedSearchOverlay : ContentView
{
    private bool _isAnimating;

    public SearchOverlayViewModel ViewModel { get; }

    public UnifiedSearchOverlay(SearchOverlayViewModel viewModel)
    {
        InitializeComponent();

        IsVisible = false;
        ContentBorder.Scale = 0.85;
        ContentBorder.Opacity = 0;
        ViewModel = viewModel;
        BindingContext = ViewModel;

        // 应用系统安全区圆角
        ContentBorder.StrokeShape = new RoundRectangle
        {
            CornerRadius = new CornerRadius(UIServices.GetWindowCornerRadius())
        };

        // 监听 ViewModel 状态变化驱动动画
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    /// <summary>
    /// 监听 IsVisible 状态变化，驱动入场/出场动画
    /// </summary>
    private async void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SearchOverlayViewModel.IsVisible))
            return;

        if (ViewModel.IsVisible)
        {
            UpdateContentSize();
            await PlayShowAnimationAsync();
            Dispatcher.Dispatch(() => OverlaySearchBox.Focus());
        }
        else
        {
            await PlayHideAnimationAsync();
        }
    }

    /// <summary>
    /// 根据窗口大小设置内容尺寸
    /// </summary>
    private void UpdateContentSize()
    {
        var window = Application.Current?.Windows.FirstOrDefault();
        if (window is null)
            return;

        var w = window.Width;
        var h = window.Height;

        // 搜索覆盖层约占窗口宽度的 50%（最大 800px），高度的 70%（最大 700px）
        var targetWidth = Math.Min(w * 0.5, 800);
        var targetHeight = Math.Min(h * 0.7, 700);

        targetWidth = Math.Max(360, targetWidth);
        targetHeight = Math.Max(300, targetHeight);

        ContentBorder.WidthRequest = targetWidth;
        ContentBorder.HeightRequest = targetHeight;
    }

    /// <summary>
    /// 播放淡入 + 缩放入场动画
    /// </summary>
    private async Task PlayShowAnimationAsync()
    {
        if (_isAnimating) return;
        _isAnimating = true;

        try
        {
            // 设置动画起始状态
            IsVisible = true;
            Opacity = 0;
            ContentBorder.Scale = 0.85;
            ContentBorder.Opacity = 0;

            // 整体淡入 + 内容缩放
            await Task.WhenAll(
                this.FadeToAsync(1, 200, Easing.CubicOut),
                ContentBorder.ScaleToAsync(1, 300, Easing.CubicOut),
                ContentBorder.FadeToAsync(1, 200, Easing.CubicOut)
            );
        }
        finally
        {
            _isAnimating = false;
        }
    }

    /// <summary>
    /// 播放淡出 + 缩放出场动画
    /// </summary>
    private async Task PlayHideAnimationAsync()
    {
        if (_isAnimating) return;
        _isAnimating = true;

        try
        {
            // 内容缩回 + 整体淡出
            await Task.WhenAll(
                this.FadeToAsync(0, 150, Easing.CubicIn),
                ContentBorder.ScaleToAsync(0.85, 150, Easing.CubicIn),
                ContentBorder.FadeToAsync(0, 150, Easing.CubicIn)
            );
        }
        finally
        {
            IsVisible = false;
            _isAnimating = false;
        }
    }

    /// <summary>
    /// 显示搜索覆盖层
    /// </summary>
    public void Show(string query = "")
    {
        ViewModel.Show(query);
    }

    /// <summary>
    /// 关闭搜索覆盖层
    /// </summary>
    public void Dismiss()
    {
        ViewModel.Dismiss();
    }
}


public abstract class SearchOverlayViewModel : INotifyPropertyChanged
{
    public ObservableCollection<SearchResultItem> Results { get; }

    public bool HasResults => Results.Count > 0;
    private bool _isVisible;
    private bool _isLoading;
    private string _searchQuery = "";
    private SearchResultItem? _selectedResult;

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (SetProperty(ref _isVisible, value))
                OnPropertyChanged(nameof(IsNotVisible));
        }
    }

    public bool IsNotVisible => !IsVisible;

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (SetProperty(ref _isLoading, value))
                OnPropertyChanged(nameof(IsNotLoading));
        }
    }

    public bool IsNotLoading => !IsLoading;

    public SearchResultItem? SelectedResult
    {
        get => _selectedResult;
        set => SetProperty(ref _selectedResult, value);
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
                _ = DebounceSearchAsync(value);
        }
    }


    public CancellationTokenSource? SearchCancellationTokenSource { get; set; }

    public string ResultsCountText { get => GetCountText(Results.Count); }

    public ICommand SelectResultCommand { get; }
    public ICommand DismissCommand { get; }

    public event EventHandler<SearchResultItem>? ResultConfirmed;

    public abstract Task<IEnumerable<SearchResultItem>> Search(string query, CancellationToken ct);
    public abstract string GetCountText(int count);


    public void Show(string query = "")
    {
        IsVisible = true;
        SearchQuery = query;
        if (!string.IsNullOrWhiteSpace(query))
            _ = SearchAsync(query);
    }

    public void Dismiss()
    {
        SearchCancellationTokenSource?.Cancel();
        IsVisible = false;
        IsLoading = false;
        Results.Clear();
    }

    public async Task SearchAsync(string query)
    {
        SearchCancellationTokenSource?.Cancel();
        SearchCancellationTokenSource = new CancellationTokenSource();
        var ct = SearchCancellationTokenSource.Token;

        IsLoading = true;
        Results.Clear();

        try
        {
            var items = await Search(query, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var item in items)
                Results.Add(item);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsLoading = false;
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(ResultsCountText));
        }
    }

    private async Task DebounceSearchAsync(string query)
    {
        try
        {
            await Task.Delay(300);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        if (query == _searchQuery)
            await SearchAsync(query);
    }

    private void OnResultSelected(SearchResultItem item)
    {
        ResultConfirmed?.Invoke(this, item);
        Dismiss();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public enum SearchResultType
{
    Asset,
    Template,
    File,
    Post,
    User
}

public sealed class SearchResultItem
{
    public SearchResultType Type { get; init; }
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string BadgeText { get; set; } = "";
    public object? SourceObject { get; init; }
    public int Score { get; set; }
    public string? Id { get; init; }
    public string? ImageUrl { get; init; }

    public string TypeIndicator => Type switch
    {
        SearchResultType.Asset => "\U0001f3ac",   // 🎬
        SearchResultType.Template => "\U0001f4cb", // 📋
        SearchResultType.File => "\U0001f4c1",     // 📁
        SearchResultType.Post => "\U0001f4dd",     // 📝
        SearchResultType.User => "\U0001f464",     // 👤
        _ => "\U0001f4c4"                          // 📄
    };
}