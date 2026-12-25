using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;

namespace projectFrameCut.UI.Tests.UnitTests;

[TestClass]
[TestCategory("UnitTest")]
[DoNotParallelize]
public sealed class PropertyPanelBuildersUnitTests
{
    [ClassInitialize]
    public static void Init(TestContext _) => MauiUnitTestEnvironment.EnsureInitialized();

    [TestMethod]
    public void PropertyPanelBuilder_CoreControls_FireEventsAndAssignAutomationIds()
    {
        var events = new List<PropertyPanelPropertyChangedEventArgs>();
        var builder = new PropertyPanelBuilder();
        builder.PropertyChanged += (_, e) => events.Add(e);

        builder
            .AddText("Header Text", "hdrText")
            .AddText(new SingleLineLabel("Single"), "singleText")
            .AddEntry("title", "Title", "initial", "placeholder", mode: EntryUpdateEventCallMode.OnAnyTextChange)
            .AddCheckbox("enabled", "Enabled", false)
#pragma warning disable CS0618
            .AddSwitch("flag", "Flag", false)
#pragma warning restore CS0618
            .AddPicker("mode", "Mode", ["A", "B", "C"], "A")
            .AddSlider("opacity", "Opacity", 0, 100, 50, eventCallMode: SliderUpdateEventCallMode.OnValueChanged)
            .AddButton("apply", "Apply")
            .AddCustomChild("Custom", invoker =>
            {
                var btn = new Button { Text = "Ping" };
                btn.Clicked += (_, _) => invoker("pong");
                return btn;
            }, "customKey", "initCustom");

        var layout = builder.Build();
        Assert.IsNotNull(layout);
        Assert.AreEqual("initial", builder.Properties["title"]);
        Assert.AreEqual("A", builder.Properties["mode"]);
        Assert.AreEqual(50d, builder.Properties["opacity"]);
        Assert.AreEqual("initCustom", builder.Properties["customKey"]);

        var entry = (Entry)builder.Components["title"];
        Assert.AreEqual("title-value", entry.AutomationId);
        var entryGrid = layout.Children.OfType<Grid>().First(g => g.AutomationId == "Grid-title");
        Assert.AreEqual("title-header", ((Label)entryGrid.Children[0]).AutomationId);

        entry.Text = "updated";
        var entryEvent = events.Last();
        Assert.AreEqual("title", entryEvent.Id);
        Assert.AreEqual("updated", entryEvent.Value);
        Assert.AreEqual("initial", entryEvent.OriginValue);
        Assert.AreEqual("updated", builder.Properties["title"]);

        var picker = (Picker)builder.Components["mode"];
        picker.SelectedIndex = 2;
        Assert.AreEqual("mode", events.Last().Id);
        Assert.AreEqual("C", events.Last().Value);
        Assert.AreEqual("A", events.Last().OriginValue);

        var slider = (Slider)builder.Components["opacity"];
        slider.Value = 80;
        Assert.AreEqual("opacity", events.Last().Id);
        Assert.AreEqual(80d, events.Last().Value);
        Assert.AreEqual(50d, events.Last().OriginValue);

        var applyBtn = (Button)builder.Components["apply"];
        Assert.AreEqual("Button-apply", applyBtn.AutomationId);
        ((IButtonController)applyBtn).SendClicked();
        Assert.AreEqual("apply", events.Last().Id);
        Assert.IsNull(events.Last().Value);

        var customBtn = (Button)builder.Components["customKey"];
        ((IButtonController)customBtn).SendClicked();
        Assert.AreEqual("customKey", events.Last().Id);
        Assert.AreEqual("pong", events.Last().Value);
        Assert.AreEqual("initCustom", events.Last().OriginValue);
    }

    [TestMethod]
    public void PropertyPanelBuilder_PositionTupleModes_CreateExpectedSubFields()
    {
        var events = new List<PropertyPanelPropertyChangedEventArgs>();
        var builder = new PropertyPanelBuilder();
        builder.PropertyChanged += (_, e) => events.Add(e);

        builder
            .AddPositionTupleInputBox("xy", "XY", PositionTupleMode.XY, (1, 2, 3, 4), eventCallMode: EntryUpdateEventCallMode.OnAnyTextChange)
            .AddPositionTupleInputBox("xywh", "XYWH", PositionTupleMode.XYWH, (10, 20, 30, 40), eventCallMode: EntryUpdateEventCallMode.OnAnyTextChange)
            .AddPositionTupleInputBox("xw", "XW", PositionTupleMode.XW, (5, 0, 15, 0))
            .AddPositionTupleInputBox("wh", "WH", PositionTupleMode.WH, (0, 0, 640, 480));

        _ = builder.Build();

        Assert.IsTrue(builder.Components.ContainsKey("xy_X") && builder.Components.ContainsKey("xy_Y"));
        Assert.IsFalse(builder.Components.ContainsKey("xy_W"));

        Assert.IsTrue(builder.Components.ContainsKey("xywh_X") && builder.Components.ContainsKey("xywh_Y")
                      && builder.Components.ContainsKey("xywh_W") && builder.Components.ContainsKey("xywh_H"));
        Assert.AreEqual("Entry-xywh_W", builder.Components["xywh_W"].AutomationId);

        Assert.IsTrue(builder.Components.ContainsKey("xw_X") && builder.Components.ContainsKey("xw_W"));
        Assert.IsTrue(builder.Components.ContainsKey("wh_W") && builder.Components.ContainsKey("wh_H"));

        ((Entry)builder.Components["xywh_X"]).Text = "123.5";
        Assert.AreEqual("xywh_X", events.Last().Id);
        Assert.AreEqual(123.5d, events.Last().Value);
    }

    [TestMethod]
    public void PropertyPanelBuilder_CollapsibleMergeReplaceAndFlowHelpers_Work()
    {
        var events = new List<PropertyPanelPropertyChangedEventArgs>();
        var primary = new PropertyPanelBuilder();
        primary.ListenToChanges(events.Add);

        primary.AddCollapsibleSection("Details", nested =>
        {
            nested.AddEntry("inner", "Inner", "v0", "", mode: EntryUpdateEventCallMode.OnAnyTextChange);
        }, defaultExpanded: false);

        var secondary = new PropertyPanelBuilder()
            .AddEntry("merged", "Merged", "m0", "", mode: EntryUpdateEventCallMode.OnAnyTextChange);
        primary.AddFromAnother(secondary);

        Assert.ThrowsExactly<InvalidOperationException>(() => secondary.Build());

        primary
            .AppendWhen(true, b => b.AddText("yes", "yesText"))
            .AppendWhen(false, b => b.AddText("no", "noText"), b => b.AddText("else", "elseText"))
            .AppendWhen(
                (() => false, b => b.AddText("skip", "skipText")),
                (() => true, b => b.AddText("first", "firstText")),
                (() => true, b => b.AddText("second", "secondText")))
            .Foreach(["i1", "i2"], (b, item) => b.AddText(item, item));

        var replacement = new Label { Text = "Replaced" };
        Assert.IsTrue(primary.ReplaceComponent("yesText", replacement));
        Assert.AreSame(replacement, primary.Components["yesText"]);
        Assert.IsFalse(primary.ReplaceComponent("missingId", new Label()));

        primary.WithProperties(new Dictionary<string, object> { ["dynamic"] = 42 }, firePropertyChanged: true);
        Assert.AreEqual(42, primary.Properties["dynamic"]);
        Assert.IsTrue(events.Any(e => e.Id == "dynamic" && Equals(e.Value, 42)));

        var layout = primary.Build();
        var sectionWrapper = (VerticalStackLayout)layout.Children[0];
        var headerGrid = (Grid)sectionWrapper.Children[0];
        var chevron = (Label)headerGrid.Children[0];
        var sectionContent = (Layout)sectionWrapper.Children[1];
        Assert.IsFalse(sectionContent.IsVisible);
        Assert.AreEqual("▶", chevron.Text);

        var tap = headerGrid.GestureRecognizers.OfType<TapGestureRecognizer>().Single();
        tap.SendTapped(headerGrid);
        Assert.IsTrue(sectionContent.IsVisible);
        Assert.AreEqual("▼", chevron.Text);

        var innerEntry = sectionContent.Children.OfType<Grid>().SelectMany(g => g.Children).OfType<Entry>().Single();
        innerEntry.Text = "v1";
        Assert.IsTrue(events.Any(e => e.Id == "inner" && Equals(e.Value, "v1")));

        var mergedEntry = (Entry)secondary.Components["merged"];
        mergedEntry.Text = "m1";
        Assert.IsTrue(events.Any(e => e.Id == "merged" && Equals(e.Value, "m1")));

        Assert.IsTrue(primary.Components.ContainsKey("elseText"));
        Assert.IsTrue(primary.Components.ContainsKey("firstText"));
        Assert.IsFalse(primary.Components.ContainsKey("secondText"));
        Assert.IsTrue(primary.Components.ContainsKey("i1") && primary.Components.ContainsKey("i2"));

        var comparer = new PropertyPanelBuilderComparer();
        Assert.IsTrue(comparer.Equals(primary, primary));
        Assert.IsFalse(comparer.Equals(primary, secondary));
    }

    [TestMethod]
    public void PropertyPanelChildrenBuilder_BuildsHorizontalAndVerticalLayouts()
    {
        var events = new List<PropertyPanelPropertyChangedEventArgs>();
        var parent = new PropertyPanelBuilder();
        parent.PropertyChanged += (_, e) => events.Add(e);

        var cb = new PropertyPanelChildrenBuilder(parent)
            .AddText("lbl")
            .AddEntry("ce", "init", "ph")
            .AddCheckbox("cc", false)
            .AddSwitch("cs", false)
            .AddSlider("csl", 0, 10, 2)
            .AddSeparator()
            .AddButton("cbtn", "Click");

        var horiz = (Grid)cb.ToHorizentalLayout();
        Assert.AreEqual(7, horiz.RowDefinitions.Count);

        ((Entry)horiz.Children[1]).Text = "next";
        Assert.AreEqual("ce", events.Last().Id);
        Assert.AreEqual("next", events.Last().Value);

        ((CheckBox)horiz.Children[2]).IsChecked = true;
        Assert.AreEqual("cc", events.Last().Id);
        Assert.AreEqual(true, events.Last().Value);

        ((Switch)horiz.Children[3]).IsToggled = true;
        Assert.AreEqual("cs", events.Last().Id);
        Assert.AreEqual(true, events.Last().Value);

        ((Slider)horiz.Children[4]).Value = 7;
        Assert.AreEqual("csl", events.Last().Id);
        Assert.AreEqual(7d, events.Last().Value);

        ((IButtonController)horiz.Children[6]).SendClicked();
        Assert.AreEqual("cbtn", events.Last().Id);

        var vert = (Grid)new PropertyPanelChildrenBuilder(parent)
            .AddText("A")
            .AddChild(new BoxView())
            .ToVerticalLayout();
        Assert.AreEqual(2, vert.ColumnDefinitions.Count);
    }

    [TestMethod]
    public void ControllablePropertyPanelBuilder_TokensEventsAggregationAndMerge_WorkWithoutLoops()
    {
        var globalEvents = new List<ControllablePropertyPanelPropertyChangedEventArgs>();
        var agg = new AggregatedControllablePropertyPanelBuilderControlToken();
        var aggEvents = new List<string?>();
        agg.ListenToChanges(e => aggEvents.Add(e.Token.Id));

        var builder = new ControllablePropertyPanelBuilder { EnableGlobalNotification = true };
        builder.AnyPropertyChanged += (_, e) => globalEvents.Add(e);

        var entryToken = builder
            .AddEntry("Name", "alpha", "hint", mode: EntryUpdateEventCallMode.OnAnyTextChange)
            .RegisterTo(agg.RegisterAs("name"));
        var checkToken = builder
            .AddCheckbox("Active", false)
            .RegisterTo(agg, "active");
        var pickerToken = builder
            .AddPicker("Choice", ["X", "Y"], "X")
            .SetId("choice");
        var sliderToken = builder
            .AddSlider("Gain", 0, 10, 1, eventCallMode: SliderUpdateEventCallMode.OnValueChanged)
            .SetId("gain");
        var sectionToken = builder.AddCollapsibleSection("More", nested =>
        {
            nested.AddText("Inside");
        }, defaultExpanded: false);
        var customToken = builder.AddChildFromBuilder<Entry, string>(
            "Custom",
            tok =>
            {
                var e = new Entry();
                e.TextChanged += (_, args) =>
                {
                    if (!tok.IsUpdatingFromToken) tok.InvokeUpdated(args.NewTextValue, args.OldTextValue);
                };
                return e;
            },
            e => e.Text,
            (e, v) => e.Text = v,
            "c0");

        var other = new ControllablePropertyPanelBuilder { EnableGlobalNotification = true };
        var mergedToken = other.AddText("Merged");
        builder.AddFromAnother(other);
        Assert.ThrowsExactly<InvalidOperationException>(() => other.Build());

        var root = builder.Build();
        Assert.IsNotNull(root);
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build(), "Calling Build twice must fail.");

        int entryUpdateCount = 0;
        entryToken.ListenToChanges((_, e) =>
        {
            entryUpdateCount++;
            Assert.AreEqual("beta", e.NewValue);
            Assert.AreEqual("alpha", e.OldValue);
        });
        entryToken.Value = "beta";
        Assert.AreEqual(1, entryUpdateCount, "IsUpdatingFromToken must prevent double notifications.");
        Assert.AreEqual("beta", entryToken.Value);

        entryToken.Header = "Display Name";
        Assert.AreEqual("Display Name", entryToken.Header);
        entryToken.IsVisible = false;
        Assert.IsFalse(entryToken.IsVisible);
        entryToken.IsEnabled = false;
        Assert.IsFalse(entryToken.IsEnabled);

        checkToken.Value = true;
        Assert.IsTrue(checkToken.Value);

        pickerToken.Value = "Y";
        Assert.AreEqual("Y", pickerToken.Value);

        sliderToken.Value = 8;
        Assert.AreEqual(8d, sliderToken.Value);

        sectionToken.Value = true;
        Assert.IsTrue(sectionToken.Value);

        customToken.Value = "c1";
        Assert.AreEqual("c1", customToken.Value);

        mergedToken.Value = "MergedUpdated";
        Assert.AreEqual("MergedUpdated", mergedToken.Value);

        CollectionAssert.Contains(aggEvents, "name");
        CollectionAssert.Contains(aggEvents, "active");
        Assert.IsTrue(globalEvents.Count >= 4);
        Assert.ThrowsExactly<InvalidOperationException>(() => entryToken.Id = "other");
    }

    [TestMethod]
    public void PropertyPanelItemLabels_RenderAndToggleInfoPopup()
    {
        var single = new SingleLineLabel("Hello", 16, FontAttributes.Bold, Colors.Red);
        var singleLabel = (Label)single.LabelConfigure();
        Assert.AreEqual("Hello", single.GetText());
        Assert.AreEqual(Colors.Red, singleLabel.TextColor);
        single.SetText("World");
        Assert.AreEqual("World", singleLabel.Text);

        var twoLine = new TitleAndDescriptionLineLabel("Title", "Desc");
        var stack = (VerticalStackLayout)twoLine.LabelConfigure();
        Assert.AreEqual(2, stack.Children.Count);
        Assert.AreEqual("Title", ((Label)stack.Children[0]).Text);
        Assert.AreEqual("Desc", ((Label)stack.Children[1]).Text);
        Assert.ThrowsExactly<InvalidOperationException>(() => twoLine.GetText());

        var info = new InfoSingleLineLabel("Setting", "Explanation");
        var infoLayout = (VerticalStackLayout)info.LabelConfigure();
        Assert.AreEqual(1, infoLayout.Children.Count);
        var row = (HorizontalStackLayout)infoLayout.Children[0];
        var badge = (Border)row.Children[1];
        var tap = badge.GestureRecognizers.OfType<TapGestureRecognizer>().Single();
        tap.SendTapped(badge);
        Assert.AreEqual(2, infoLayout.Children.Count, "Tapping info badge should show popup frame.");
        tap.SendTapped(badge);
        Assert.AreEqual(1, infoLayout.Children.Count, "Tapping info badge again should hide popup frame.");
    }
}
