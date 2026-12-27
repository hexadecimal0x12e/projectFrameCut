using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Collections.Generic;
using Microsoft.Maui.Controls.Shapes;
using System.Threading.Tasks;
using System.Diagnostics;

namespace projectFrameCut.ApplicationAPIBase.Views.TabbedView
{
    [ContentProperty(nameof(TabItems))]
    public partial class TabbedView : ContentView
    {
        private readonly Dictionary<TabbedViewItem, View?> _pendingTabContents = new();
        private readonly HashSet<TabbedViewItem> _observedTabItems = new();
        private bool _isRebuildingHeaders;
        private Grid _contentHost;
        private ScrollView _headersScroll;
        private View? _displayingContent;

        public HorizontalStackLayout HeadersPanel { get; private set; }
        public ContentView ContentPresenter { get; private set; }
        public ContentView HeaderRightContentContainer { get; private set; }

        public event EventHandler<TabbedViewItem>? OnTabSwitched;

        public View? DisplayingContent => _displayingContent;

        public TabbedView()
        {
            InitializeComponent();
            TabItems = new ObservableCollection<TabbedViewItem>();
        }

        private void InitializeComponent()
        {
            var grid = new Grid
            {
                RowDefinitions = new RowDefinitionCollection
                {
                    new RowDefinition { Height = GridLength.Auto },
                    new RowDefinition { Height = GridLength.Star },
                }
            };

            HeadersPanel = new HorizontalStackLayout
            {
                Spacing = 2,
                Padding = new Thickness(5, 5, 5, 0)
            };

            var headersScroll = new ScrollView
            {
                Orientation = ScrollOrientation.Horizontal,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Never,
                Content = HeadersPanel
            };
            _headersScroll = headersScroll;
#if WINDOWS
            headersScroll.HandlerChanging += (s, e) =>
            {
                if (e.OldHandler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                {
                    sv.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerWheelChangedEvent,
                        new Microsoft.UI.Xaml.Input.PointerEventHandler(OnHeadersPointerWheelChanged));
                }
            };
            headersScroll.HandlerChanged += (s, e) =>
            {
                if (headersScroll.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                {
                    sv.AddHandler(Microsoft.UI.Xaml.UIElement.PointerWheelChangedEvent,
                        new Microsoft.UI.Xaml.Input.PointerEventHandler(OnHeadersPointerWheelChanged), true);
                }
            };
#endif

            // 创建右侧内容容器
            HeaderRightContentContainer = new ContentView
            {
                Padding = new Thickness(5, 5, 5, 0),
                VerticalOptions = LayoutOptions.Center
            };

            // 创建包含标题和右侧内容的网格
            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new ColumnDefinition { Width = GridLength.Star },
                    new ColumnDefinition { Width = GridLength.Auto }
                }
            };
            Grid.SetColumn(headersScroll, 0);
            Grid.SetColumn(HeaderRightContentContainer, 1);
            headerGrid.Children.Add(headersScroll);
            headerGrid.Children.Add(HeaderRightContentContainer);

            var headersBorder = new Border
            {
                StrokeThickness = 0,
                BackgroundColor = Color.FromArgb("#80404040"),
                Content = headerGrid
            };
            Grid.SetRow(headersBorder, 0);

            _contentHost = new Grid();
            ContentPresenter = new ContentView
            {
                Content = _contentHost
            };

            var contentBorder = new Border
            {
                StrokeThickness = 0,
                BackgroundColor = Colors.Transparent,
                Content = ContentPresenter
            };
            Grid.SetRow(contentBorder, 1);

            grid.Children.Add(headersBorder);
            grid.Children.Add(contentBorder);

            Content = grid;
        }

#if WINDOWS
        private void OnHeadersPointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift) ||
                sender is not Microsoft.UI.Xaml.Controls.ScrollViewer sv)
                return;

            var properties = e.GetCurrentPoint(sv).Properties;
            if (properties.IsHorizontalMouseWheel || properties.MouseWheelDelta == 0 || sv.ScrollableWidth <= 0)
                return;

            sv.ChangeView(Math.Clamp(sv.HorizontalOffset - properties.MouseWheelDelta, 0, sv.ScrollableWidth),
                null, null, true);
            e.Handled = true;
        }
#endif

        public static readonly BindableProperty TabItemsProperty =
            BindableProperty.Create(nameof(TabItems), typeof(ObservableCollection<TabbedViewItem>), typeof(TabbedView), null,
                defaultValueCreator: bindable => new ObservableCollection<TabbedViewItem>(),
                propertyChanged: (bindable, oldValue, newValue) =>
                {
                    var control = (TabbedView)bindable;
                    if (oldValue is INotifyCollectionChanged oldCollection)
                        oldCollection.CollectionChanged -= control.TabItems_CollectionChanged;
                    if (newValue is INotifyCollectionChanged newCollection)
                        newCollection.CollectionChanged += control.TabItems_CollectionChanged;
                    control.RebuildHeaders();
                });

        public ObservableCollection<TabbedViewItem> TabItems
        {
            get => (ObservableCollection<TabbedViewItem>)GetValue(TabItemsProperty);
            set => SetValue(TabItemsProperty, value);
        }

        public static readonly BindableProperty SelectedIndexProperty = BindableProperty.Create(
            nameof(SelectedIndex), typeof(int), typeof(TabbedView), 0, BindingMode.TwoWay, propertyChanged: OnSelectedIndexChanged);

        public int SelectedIndex
        {
            get => (int)GetValue(SelectedIndexProperty);
            set
            {
                SetValue(SelectedIndexProperty, value);
                OnTabSwitched?.Invoke(this, TabItems[value]);
            }
        }

        public static readonly BindableProperty SelectedItemProperty = BindableProperty.Create(
            nameof(SelectedItem), typeof(TabbedViewItem), typeof(TabbedView), null, BindingMode.TwoWay,
            propertyChanged: OnSelectedItemChanged);

        public TabbedViewItem SelectedItem
        {
            get => (TabbedViewItem)GetValue(SelectedItemProperty);
            set => SetValue(SelectedItemProperty, value);
        }

        public static readonly BindableProperty HeaderRightContentProperty = BindableProperty.Create(
            nameof(HeaderRightContent), typeof(View), typeof(TabbedView), null, BindingMode.OneWay,
            propertyChanged: OnHeaderRightContentChanged);

        public View HeaderRightContent
        {
            get => (View)GetValue(HeaderRightContentProperty);
            set => SetValue(HeaderRightContentProperty, value);
        }

        private static void OnHeaderRightContentChanged(BindableObject bindable, object oldValue, object newValue)
        {
            var control = (TabbedView)bindable;
            if (control.HeaderRightContentContainer != null)
            {
                control.HeaderRightContentContainer.Content = newValue as View;
            }
        }

        private static void OnSelectedIndexChanged(BindableObject bindable, object oldValue, object newValue)
        {
            var control = (TabbedView)bindable;
            control.UpdateSelection();
        }

        private static void OnSelectedItemChanged(BindableObject bindable, object oldValue, object newValue)
        {
            var control = (TabbedView)bindable;
            if (newValue is TabbedViewItem item && control.TabItems != null && control.TabItems.Contains(item))
            {
                control.SelectedIndex = control.TabItems.IndexOf(item);
            }
        }

        // Select a tab by its Tag value. Uses equality comparison (Equals).
        public void SelectByTag(string tag)
        {
            if (TabItems == null) return;
            for (int i = 0; i < TabItems.Count; i++)
            {
                if (TabItems[i]?.Tag == tag)
                {
                    SelectedIndex = i;
                    return;
                }
            }
        }

        private void TabItems_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            RebuildHeaders();
        }

        private void AddContentToHost(View content)
        {
            if (!_contentHost.Children.Contains(content))
            {
                content.IsVisible = false;
                _contentHost.Children.Add(content);
            }
        }

        private void ShowContent(TabbedViewItem? item, View? content)
        {
            foreach (var child in _contentHost.Children.OfType<View>())
            {
                child.IsVisible = false;
            }

            if (item is not null && content is not null)
            {
                AddContentToHost(content);
                content.IsVisible = true;
            }
            else if (content is not null)
            {
                AddContentToHost(content);
                content.IsVisible = true;
            }

            _displayingContent = content;
        }

        private void RebuildHeaders()
        {
            _isRebuildingHeaders = true;
            try
            {
                foreach (var observed in _observedTabItems)
                {
                    observed.PropertyChanged -= OnTabItemPropertyChanged;
                }
                _observedTabItems.Clear();

                HeadersPanel.Children.Clear();
                var previousPendingContents = new Dictionary<TabbedViewItem, View?>(_pendingTabContents);
                _pendingTabContents.Clear();
                if (TabItems == null) return;

                for (int i = 0; i < TabItems.Count; i++)
                {
                    var item = TabItems[i];
                    var content = item.Content;
                    if (previousPendingContents.TryGetValue(item, out var previousPendingContent) && previousPendingContent != null)
                    {
                        content = previousPendingContent;
                    }

                    _pendingTabContents[item] = content;
                    item.Content = null;
                    item.PropertyChanged += OnTabItemPropertyChanged;
                    _observedTabItems.Add(item);
                    var headerView = CreateHeaderView(item, i);
                    HeadersPanel.Children.Add(headerView);
                }
            }
            finally
            {
                _isRebuildingHeaders = false;
            }
            UpdateSelection();
        }

        private void OnTabItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (_isRebuildingHeaders || e.PropertyName != TabbedViewItem.ContentProperty.PropertyName)
                return;
            if (sender is not TabbedViewItem item || item.Content is not View newContent)
                return;

            _isRebuildingHeaders = true;
            try
            {
                _pendingTabContents[item] = newContent;
                item.Content = null;
            }
            finally
            {
                _isRebuildingHeaders = false;
            }

            if (ReferenceEquals(item, SelectedItem))
            {
                ShowContent(item, newContent);
            }
        }

        private View CreateHeaderView(TabbedViewItem item, int index)
        {
            string prefix = !string.IsNullOrWhiteSpace(AutomationId) ? $"{AutomationId}_Tab_" : "Tab_";
            string token = !string.IsNullOrWhiteSpace(item.Tag) ? item.Tag : $"Index{index}";

            View content;
            if (item.Header is View viewHeader)
            {
                content = viewHeader;
            }
            else
            {
                var headerButton = new Button
                {
                    Text = item.Header?.ToString() ?? "Tab",
                    VerticalOptions = LayoutOptions.Center,
                    HorizontalOptions = LayoutOptions.Center,
                    Margin = new Thickness(0),
                    Padding = new Thickness(8, 4),
                    MinimumHeightRequest = 0,
                    MinimumWidthRequest = 0,
                    BorderWidth = 0,
                    CornerRadius = 0,
                    BackgroundColor = Colors.Transparent,
                    TextColor = Colors.Black,
                    AutomationId = $"{prefix}{token}_Label"
                };
                ApplyConfiguredLabelFont(headerButton, includeFontSize: true);
                headerButton.Clicked += (s, e) =>
                {
                    SelectedIndex = index;
                };
                content = headerButton;
            }

            var border = new Border
            {
                Content = content,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(6, 6, 0, 0) },
                StrokeThickness = 0,
                BackgroundColor = Colors.Gray,
                Margin = new Thickness(0, 2, 2, 0),
                Padding = new Thickness(10, 6),
                AutomationId = $"{prefix}{token}"
            };

            var tapGesture = new TapGestureRecognizer();
            tapGesture.Tapped += (s, e) =>
            {
                SelectedIndex = index;
            };
            border.GestureRecognizers.Add(tapGesture);

            return border;
        }

        // WinUI styles omit an implicit Button style, so tab header Buttons fall back to
        // the platform default font unless we copy the configured Label font properties.
        internal static void ApplyConfiguredLabelFont(Button button, bool includeFontSize)
        {
            if (Microsoft.Maui.Controls.Application.Current?.Resources is not ResourceDictionary resources)
                return;

            var labelStyle = GetImplicitStyle(resources, typeof(Label));
            if (labelStyle is null)
                return;

            var buttonStyle = GetImplicitStyle(resources, typeof(Button));
            if ((buttonStyle is null || !TryGetSetterValue<object>(buttonStyle, Button.FontFamilyProperty, out _)) &&
                TryGetSetterValue<string>(labelStyle, Label.FontFamilyProperty, out var fontFamily) &&
                !string.IsNullOrEmpty(fontFamily))
            {
                button.FontFamily = fontFamily;
            }

            if (includeFontSize &&
                (buttonStyle is null || !TryGetSetterValue<object>(buttonStyle, Button.FontSizeProperty, out _)) &&
                TryGetSetterValue<double>(labelStyle, Label.FontSizeProperty, out var fontSize))
            {
                button.FontSize = fontSize;
            }
        }

        private static Style? GetImplicitStyle(ResourceDictionary resources, Type targetType)
        {
            var key = targetType.FullName;
            if (!string.IsNullOrEmpty(key) && resources.TryGetValue(key, out var value) && value is Style style)
                return style;
            return null;
        }

        private static bool TryGetSetterValue<T>(Style style, BindableProperty property, out T result)
        {
            for (Style? current = style; current is not null; current = current.BasedOn)
            {
                foreach (var setter in current.Setters)
                {
                    if (setter.Property == property && setter.Value is T typed)
                    {
                        result = typed;
                        return true;
                    }
                }
            }

            result = default!;
            return false;
        }

        private async void UpdateSelection()
        {
            try { await UpdateSelectionAsync(); }
            catch (Exception ex)
            {
                Log(ex, "Select tab", this);
                try
                {
                    ShowContent(null, new Label { Text = ex.Message, TextColor = Colors.OrangeRed, Margin = new Thickness(8) });
                }
                catch (Exception error) { Log(error, "Show tab error", this); }
            }
        }

        private async Task UpdateSelectionAsync()
        {
            if (TabItems == null || TabItems.Count == 0)
            {
                ShowContent(null, null);
                SelectedItem = null;
                return;
            }

            if (SelectedIndex < 0) throw new IndexOutOfRangeException($"Tab index ({SelectedIndex}) must greater or equals than 0.");
            if (SelectedIndex >= TabItems.Count) throw new IndexOutOfRangeException($"Tab index {SelectedIndex} is out of range, currently there is {TabItems.Count} tabs.");

            var selectedItem = TabItems[SelectedIndex];

            if (SelectedItem != selectedItem)
            {
                SelectedItem = selectedItem;
            }

            for (int i = 0; i < HeadersPanel.Children.Count; i++)
            {
                if (HeadersPanel.Children[i] is Border border)
                {
                    if (i == SelectedIndex)
                    {
                        border.BackgroundColor = Colors.LightGray;
                        if (border.Content is Label l) l.FontAttributes = FontAttributes.Bold;
                        else if (border.Content is Button b) b.FontAttributes = FontAttributes.Bold;
                    }
                    else
                    {
                        border.BackgroundColor = Colors.Gray;
                        if (border.Content is Label l) l.FontAttributes = FontAttributes.None;
                        else if (border.Content is Button b) b.FontAttributes = FontAttributes.None;
                    }
                }
            }

            if (_headersScroll?.Handler is not null && SelectedIndex >= 0 && SelectedIndex < HeadersPanel.Children.Count && HeadersPanel.Children[SelectedIndex] is View selectedHeader)
            {
                _ = _headersScroll.ScrollToAsync(selectedHeader, ScrollToPosition.MakeVisible, false);
            }

            foreach (var item in TabItems)
            {
                item.IsSelected = (item == selectedItem);
            }


            if (selectedItem.LazyContentFactory != null && selectedItem.Content == null &&
                (!_pendingTabContents.TryGetValue(selectedItem, out var cachedContent) || cachedContent == null))
            {
                var lazyContent = selectedItem.LazyContentFactory();
                if (lazyContent != null)
                {
                    _pendingTabContents[selectedItem] = lazyContent;
                }
            }

            if (selectedItem.LazyAsyncContentFactory != null && selectedItem.Content == null &&
                (!_pendingTabContents.TryGetValue(selectedItem, out var cachedAsyncContent) || cachedAsyncContent == null))
            {
                // Show a loading indicator immediately to keep the UI responsive while content is created in background.
                var indicator = new ActivityIndicator
                {
                    IsRunning = true,
                    IsVisible = true,
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center
                };
                AddContentToHost(indicator);
                ShowContent(null, indicator);

                View? lazyContent = null;
                try
                {
                    lazyContent = await selectedItem.LazyAsyncContentFactory();
                }
                catch (Exception ex)
                {
                    Log(ex, $"Show Tab {selectedItem.Tag}/{selectedItem.Header} in the tabview of {Parent}({Parent?.GetType().Name})", this);
                    lazyContent = new VerticalStackLayout
                    {
                        Children =
                            {
                                new Label
                                {
                                    Text = Localize.APIBaseLocalizedResources.Localized.TabView_Error(SelectedItem?.Header?.ToString() ?? "Unknown tab"),
                                    FontSize = 20,
                                    TextColor = Colors.Yellow,
                                    HorizontalOptions = LayoutOptions.Center,
                                    VerticalOptions = LayoutOptions.Center
                                },
                                new Label
                                {
                                    Text = ex.ToString(),
                                    FontSize = 12,
                                    TextColor = Colors.Gray,
                                    HorizontalOptions = LayoutOptions.Center,
                                    VerticalOptions = LayoutOptions.Center
                                }
                            },
                        HorizontalOptions = LayoutOptions.Center,
                        VerticalOptions = LayoutOptions.Center,
                        Margin = new(8)
                    };

                    if (Debugger.IsAttached)
                    {
                        var alertPage = Window?.Page ?? Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page;
                        if (alertPage is not null && await Dispatcher.DispatchAsync(async () => await alertPage.DisplayAlertAsync("Error", $"Failed to load content for tab '{SelectedItem?.Header ?? "Unknown"}'.{Environment.NewLine}Error: {ex.Message}{Environment.NewLine}{Environment.NewLine}Throw it?", "Yes", "No")))
                        {
                            throw;
                        }
                    }

                }

                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    if (lazyContent != null)
                    {
                        _pendingTabContents[selectedItem] = lazyContent;
                        UpdateSelection();
                    }
                    else
                    {
                        // Remove the indicator if loading failed or returned null and clear pending entry.
                        indicator.IsVisible = false;
                        if (ReferenceEquals(_displayingContent, indicator))
                            ShowContent(null, null);
                        _pendingTabContents[selectedItem] = null;
                    }
                });

                return;
            }

            try
            {
                var selectedContent = selectedItem.Content;
                if (selectedContent == null && _pendingTabContents.TryGetValue(selectedItem, out var pendingContent))
                {
                    selectedContent = pendingContent;
                }

                if (selectedContent is not null)
                {
                    if (Dispatcher.IsDispatchRequired)
                    {
                        await Dispatcher.DispatchAsync(() =>
                        {
                            if (ReferenceEquals(SelectedItem, selectedItem))
                            {
                                ShowContent(selectedItem, selectedContent);
                            }
                        });
                    }
                    else
                    {
                        ShowContent(selectedItem, selectedContent);
                    }
                }
            }
            catch (Exception ex)
            {
                Log(ex, $"Place tab {selectedItem.Tag}/{selectedItem.Header} content in the tabview of {Parent}({Parent.GetType().Name})", this);
                var alertPage = Window?.Page ?? Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page;
                await (alertPage?.DisplayAlertAsync(Localize.APIBaseLocalizedResources.Localized._Error, Localize.APIBaseLocalizedResources.Localized.TabView_Error(selectedItem?.Header?.ToString() ?? selectedItem?.Tag ?? "?"), Localize.APIBaseLocalizedResources.Localized._OK) ?? Task.CompletedTask);
            }


        }
    }
}
