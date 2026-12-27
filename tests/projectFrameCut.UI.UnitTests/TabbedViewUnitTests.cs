using System.Collections.ObjectModel;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;

namespace projectFrameCut.UI.UnitTests;

[TestClass]
[TestCategory("UnitTest")]
[DoNotParallelize]
public sealed class TabbedViewUnitTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => MauiUnitTestEnvironment.EnsureInitialized();

    [TestMethod]
    public void TabbedView_EagerTabs_SyncsSelectionAndAutomationIds()
    {
        var content0 = new Label { Text = "Content 0" };
        var content1 = new Label { Text = "Content 1" };
        var tab0 = new TabbedViewItem { Header = "First", Tag = "first", Content = content0 };
        var tab1 = new TabbedViewItem { Header = "Second", Tag = "second", Content = content1 };

        var switched = new List<string>();
        var tabView = new TabbedView { AutomationId = "UnitTabs" };
        tabView.OnTabSwitched += (_, item) => switched.Add(item.Tag);
        tabView.TabItems = new ObservableCollection<TabbedViewItem> { tab0, tab1 };

        Assert.AreEqual(0, tabView.SelectedIndex);
        Assert.AreSame(tab0, tabView.SelectedItem);
        Assert.IsTrue(tab0.IsSelected);
        Assert.IsFalse(tab1.IsSelected);
        Assert.AreSame(content0, tabView.DisplayingContent);
        Assert.IsTrue(content0.IsVisible);

        Assert.HasCount(2, tabView.HeadersPanel.Children);
        var header0 = (Border)tabView.HeadersPanel.Children[0];
        var header1 = (Border)tabView.HeadersPanel.Children[1];
        Assert.AreEqual("UnitTabs_Tab_first", header0.AutomationId);
        Assert.AreEqual("UnitTabs_Tab_first_Label", ((Button)header0.Content!).AutomationId);
        Assert.AreEqual("UnitTabs_Tab_second", header1.AutomationId);
        Assert.AreEqual("UnitTabs_Tab_second_Label", ((Button)header1.Content!).AutomationId);

        switched.Clear();
        tabView.SelectByTag("second");
        Assert.AreEqual(1, tabView.SelectedIndex);
        Assert.AreSame(tab1, tabView.SelectedItem);
        Assert.IsFalse(tab0.IsSelected);
        Assert.IsTrue(tab1.IsSelected);
        Assert.AreSame(content1, tabView.DisplayingContent);
        Assert.IsFalse(content0.IsVisible);
        Assert.IsTrue(content1.IsVisible);
        CollectionAssert.Contains(switched, "second");
        Assert.IsTrue(switched.All(tag => tag == "second"));

        // Two-way sync via SelectedItem
        tabView.SelectedItem = tab0;
        Assert.AreEqual(0, tabView.SelectedIndex);
        Assert.AreSame(content0, tabView.DisplayingContent);
        Assert.IsFalse(content1.IsVisible);

        // Replacing SelectedItem.Content refreshes DisplayingContent immediately.
        var refreshedContent = new Label { Text = "Refreshed 0" };
        tabView.SelectedItem.Content = refreshedContent;
        Assert.AreSame(refreshedContent, tabView.DisplayingContent);
        Assert.IsTrue(refreshedContent.IsVisible);
        Assert.IsFalse(content0.IsVisible);
    }

    [TestMethod]
    public void TabbedView_LazyAndFallbackAutomationIds_WorkAsExpected()
    {
        int lazyCalls = 0;
        var lazyContent = new Label { Text = "Lazy" };
        var tab0 = new TabbedViewItem { Header = "Home", Content = new Label { Text = "Home" } };
        var tab1 = new TabbedViewItem
        {
            Header = "Lazy",
            Tag = "lazy",
            LazyContentFactory = () =>
            {
                lazyCalls++;
                return lazyContent;
            }
        };

        var tabView = new TabbedView();
        tabView.TabItems.Add(tab0);
        tabView.TabItems.Add(tab1);

        Assert.AreEqual(0, lazyCalls, "LazyContentFactory must not run until tab is selected.");
        Assert.AreEqual("Tab_Index0", ((Border)tabView.HeadersPanel.Children[0]).AutomationId);
        Assert.AreEqual("Tab_lazy", ((Border)tabView.HeadersPanel.Children[1]).AutomationId);

        tabView.SelectedIndex = 1;
        Assert.AreEqual(1, lazyCalls);
        Assert.AreSame(lazyContent, tabView.DisplayingContent);

        tabView.SelectedIndex = 0;
        tabView.SelectedIndex = 1;
        Assert.AreEqual(1, lazyCalls, "Cached lazy content must not be recreated.");
    }

    [TestMethod]
    public Task TabbedView_LazyAsyncContentAndFailureFallback_Work()
        => MauiUnitTestEnvironment.RunOnUiThreadAsync(async () =>
    {
        var asyncView = new Label { Text = "Async Loaded" };
        var tab0 = new TabbedViewItem { Header = "Default", Tag = "def", Content = new Label { Text = "Default" } };
        var tab1 = new TabbedViewItem
        {
            Header = "Async",
            Tag = "async",
            LazyAsyncContentFactory = () => Task.FromResult<View>(asyncView)
        };
        var tab2 = new TabbedViewItem
        {
            Header = "Broken",
            Tag = "broken",
            LazyAsyncContentFactory = () => Task.FromException<View>(new InvalidOperationException("boom"))
        };

        var tabView = new TabbedView();
        tabView.TabItems = new ObservableCollection<TabbedViewItem> { tab0, tab1, tab2 };

        tabView.SelectedIndex = 1;
        await Task.Delay(50);
        Assert.AreSame(asyncView, tabView.DisplayingContent);

        tabView.SelectedIndex = 2;
        await Task.Delay(50);
        Assert.IsInstanceOfType<VerticalStackLayout>(tabView.DisplayingContent);
        var errorLayout = (VerticalStackLayout)tabView.DisplayingContent;
        Assert.IsTrue(errorLayout.Children.OfType<Label>().Any(l => l.Text.Contains("boom", StringComparison.Ordinal)));
    });

    [TestMethod]
    public void TabbedView_HeaderRightContentAndCollectionRemoval_Work()
    {
        var tab0 = new TabbedViewItem { Header = "One", Tag = "one", Content = new BoxView() };
        var tab1 = new TabbedViewItem { Header = "Two", Tag = "two", Content = new BoxView() };
        var rightButton = new Button { Text = "Action" };

        var tabView = new TabbedView { HeaderRightContent = rightButton };
        tabView.TabItems.Add(tab0);
        tabView.TabItems.Add(tab1);
        Assert.AreSame(rightButton, tabView.HeaderRightContentContainer.Content);

        tabView.TabItems.Remove(tab1);
        Assert.AreEqual(1, tabView.HeadersPanel.Children.Count);

        tabView.TabItems.Clear();
        Assert.IsNull(tabView.SelectedItem);
        Assert.IsNull(tabView.DisplayingContent);
    }

    [TestMethod]
    public Task CompactTabView_SelectionVisibilityLazyAndAutomationIds_Work()
        => MauiUnitTestEnvironment.RunOnUiThreadAsync(async () =>
    {
        int lazyCount = 0;
        var lazyView = new Label { Text = "Compact Lazy" };
        var asyncErrorTab = new TabbedViewItem
        {
            Header = "Err",
            Tag = "err",
            LazyAsyncContentFactory = () => Task.FromException<View>(new InvalidOperationException("compact-boom"))
        };
        var tab0 = new TabbedViewItem { Header = "A", Tag = "a", Content = new Label { Text = "Content A" } };
        var tab1 = new TabbedViewItem
        {
            Header = new Label { Text = "B" },
            Tag = "b",
            LazyContentFactory = () =>
            {
                lazyCount++;
                return lazyView;
            }
        };

        var switched = new List<string>();
        var compact = new CompactTabView { AutomationId = "CompactUnit" };
        compact.OnTabSwitched += (_, item) => switched.Add(item.Tag);
        compact.TabItems = new ObservableCollection<TabbedViewItem> { tab0, tab1, asyncErrorTab };

        Assert.AreSame(tab0, compact.SelectedItem);
        Assert.IsTrue(tab0.IsVisible);
        Assert.IsFalse(tab1.IsVisible);
        Assert.AreEqual(0, lazyCount);

        var rootGrid = (Grid)compact.Content;
        var switchRow = (Grid)rootGrid.Children[0];
        Assert.AreEqual("CompactUnit_Tab_a", ((Button)switchRow.Children[0]).AutomationId);
        Assert.AreEqual("CompactUnit_Tab_b", ((Button)switchRow.Children[1]).AutomationId);
        Assert.AreEqual("B", ((Button)switchRow.Children[1]).Text);
        Assert.AreEqual("CompactUnit_Tab_err", ((Button)switchRow.Children[2]).AutomationId);

        compact.IsTabBarVisible = false;
        Assert.IsFalse(switchRow.IsVisible);
        compact.IsTabBarVisible = true;
        Assert.IsTrue(switchRow.IsVisible);

        compact.SelectByTag("b");
        Assert.AreEqual(1, lazyCount);
        Assert.AreSame(lazyView, tab1.Content);
        Assert.IsTrue(tab1.IsVisible);
        Assert.IsFalse(tab0.IsVisible);
        CollectionAssert.AreEqual(new[] { "b" }, switched);

        compact.SelectedIndex = 2;
        await Task.Delay(50);
        Assert.IsInstanceOfType<VerticalStackLayout>(asyncErrorTab.Content);
        var errorLayout = (VerticalStackLayout)asyncErrorTab.Content;
        Assert.IsTrue(errorLayout.Children.OfType<Label>().Any(l => l.Text.Contains("compact-boom", StringComparison.Ordinal)));
    });

    [TestMethod]
    public void TabbedViewAndCompactTabView_InheritLabelFontWhenButtonStyleIsMissing()
    {
        var resources = Microsoft.Maui.Controls.Application.Current!.Resources;
        var labelKey = typeof(Label).FullName!;
        var buttonKey = typeof(Button).FullName!;
        bool hadLabelStyle = resources.TryGetValue(labelKey, out var oldLabelStyle);
        bool hadButtonStyle = resources.TryGetValue(buttonKey, out var oldButtonStyle);

        try
        {
            var merged = new ResourceDictionary();
            merged[labelKey] = new Style(typeof(Label))
            {
                Setters =
                {
                    new Setter { Property = Label.FontFamilyProperty, Value = "Font_Regular" },
                    new Setter { Property = Label.FontSizeProperty, Value = 15d }
                }
            };
            resources.Remove(labelKey);
            resources.Remove(buttonKey);
            resources.MergedDictionaries.Add(merged);

            try
            {
                var tabView = new TabbedView();
                tabView.TabItems.Add(new TabbedViewItem { Header = "Tab", Tag = "tab", Content = new BoxView() });
                var headerButton = (Button)((Border)tabView.HeadersPanel.Children[0]).Content!;
                Assert.AreEqual("Font_Regular", headerButton.FontFamily);
                Assert.AreEqual(15d, headerButton.FontSize);

                var compact = new CompactTabView();
                compact.TabItems.Add(new TabbedViewItem { Header = "Compact", Tag = "compact", Content = new BoxView() });
                var switchRow = (Grid)((Grid)compact.Content).Children[0];
                var compactButton = (Button)switchRow.Children[0];
                Assert.AreEqual("Font_Regular", compactButton.FontFamily);
                Assert.AreEqual(13d, compactButton.FontSize);

                merged[buttonKey] = new Style(typeof(Button))
                {
                    Setters =
                    {
                        new Setter { Property = Button.FontFamilyProperty, Value = "Custom_Button_Font" },
                        new Setter { Property = Button.FontSizeProperty, Value = 12d }
                    }
                };
                var tabViewWithButtonStyle = new TabbedView();
                tabViewWithButtonStyle.TabItems.Add(new TabbedViewItem { Header = "Styled", Tag = "styled", Content = new BoxView() });
                var styledHeaderButton = (Button)((Border)tabViewWithButtonStyle.HeadersPanel.Children[0]).Content!;
                Assert.IsFalse(styledHeaderButton.IsSet(Button.FontFamilyProperty));
                Assert.IsFalse(styledHeaderButton.IsSet(Button.FontSizeProperty));
            }
            finally
            {
                resources.MergedDictionaries.Remove(merged);
            }
        }
        finally
        {
            if (hadLabelStyle) resources[labelKey] = oldLabelStyle;
            else resources.Remove(labelKey);
            if (hadButtonStyle) resources[buttonKey] = oldButtonStyle;
            else resources.Remove(buttonKey);
        }
    }
}
