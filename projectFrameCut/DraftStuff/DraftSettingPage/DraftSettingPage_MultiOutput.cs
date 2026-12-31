using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using LocalizedResources;
using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Project;
using Path = System.IO.Path;
using Switch = Microsoft.Maui.Controls.Switch;
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace projectFrameCut.DraftStuff;

public partial class DraftSettingPage
{
    #region multi output

    private View BuildMultiOutputTab()
    {
        if (IsStandaloneJsonMode) return BuildStandaloneMultiOutputTab();

        var root = new VerticalStackLayout { Spacing = 12, Padding = new Thickness(10) };
        root.Children.Add(new Label
        {
            Text = "多输出：每个输出一个独立视频；同一输出可以用多个标记片段，片段可以重叠，重叠区以合成顺序中第一个实际渲染的标记为准。",
            FontSize = 12,
            TextColor = Colors.Gray,
            LineBreakMode = LineBreakMode.WordWrap,
        });

        var groups = parent.Clips.Values
            .Where(parent.IsRenderOutputMarker)
            .GroupBy(clip => RenderOutputClip.GetOutputId(clip.ExtraData, clip.Id))
            .OrderBy(group => group.Key)
            .ToArray();

        if (groups.Length == 0)
            root.Children.Add(new Label { Text = "还没有多输出。点击下方按钮添加。", Opacity = 0.75 });

        foreach (var group in groups)
        {
            var markers = group.OrderBy(c => c.origTrack).ThenBy(c => c.TimelineStartFrame ?? 0).ToArray();
            var settings = RenderOutputSettings.FromExtraData(markers[0].ExtraData) with { OutputId = group.Key };
            root.Children.Add(BuildMultiOutputCard(group.Key, settings, markers));
        }

        var addButton = new Button { AutomationId = "DraftSettings_MultiOutput_AddButton", Text = "＋ 添加多输出", HorizontalOptions = LayoutOptions.Start };
        addButton.IsEnabled = !parent.IsReadonly;
        addButton.Clicked += async (_, _) =>
        {
            try
            {
                int index = groups.Length + 1;
                string name = $"Output {index}";
                string path = Path.Combine("cache", "render", "multiOutput", RenderOutputSettings.SafeFileName(name) + ".mp4");
                parent.CreateRenderOutputMarker(Guid.NewGuid(), name, path, followMainOutput: true, 0, 0);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Add render output", this);
                await ShowInfoAsync(ex.Message);
            }
        };
        root.Children.Add(addButton);
        return new ScrollView { Content = root };
    }

    private View BuildMultiOutputCard(Guid outputId, RenderOutputSettings settings, IReadOnlyList<ClipElementUI> markers)
    {
        var nameEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_NameEntry", Text = settings.Name, Placeholder = "输出名称", HorizontalOptions = LayoutOptions.Fill };
        var pathEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_PathEntry", Text = settings.OutputPath, Placeholder = "输出路径（相对工程根目录或绝对路径）", HorizontalOptions = LayoutOptions.Fill };
        var followSwitch = new Switch { AutomationId = "DraftSettings_MultiOutput_FollowSwitch", IsToggled = settings.FollowMainOutput };
        var widthEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_WidthEntry", Text = settings.Width.ToString(), Placeholder = "宽度", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var heightEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_HeightEntry", Text = settings.Height.ToString(), Placeholder = "高度", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var enabledSwitch = new Switch { IsToggled = settings.Enabled };
        var audioSwitch = new Switch { IsToggled = settings.IncludeAudio };
        widthEntry.IsEnabled = heightEntry.IsEnabled = !settings.FollowMainOutput;
        followSwitch.Toggled += (_, e) => widthEntry.IsEnabled = heightEntry.IsEnabled = !e.Value;

        var markerInfo = new VerticalStackLayout { Spacing = 4 };
        foreach (var marker in markers)
        {
            var start = marker.TimelineStartFrame ?? 0;
            markerInfo.Children.Add(new Label
            {
                Text = $"• {marker.DisplayName} · 轨道 {marker.origTrack ?? 0} · 帧 {start}..{start + marker.lengthInFrame}",
                FontSize = 12,
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }

        var saveButton = new Button { AutomationId = "DraftSettings_MultiOutput_SaveButton", Text = Localized._Save, HorizontalOptions = LayoutOptions.Start };
        var addSegmentButton = new Button { AutomationId = "DraftSettings_MultiOutput_AddSegmentButton", Text = "＋ 添加片段", HorizontalOptions = LayoutOptions.Start };
        var deleteButton = new Button { AutomationId = "DraftSettings_MultiOutput_DeleteButton", Text = "删除输出", BackgroundColor = Colors.IndianRed, HorizontalOptions = LayoutOptions.Start };
        var readOnly = parent.IsReadonly;
        saveButton.IsEnabled = addSegmentButton.IsEnabled = deleteButton.IsEnabled = !readOnly;

        saveButton.Clicked += async (_, _) =>
        {
            try
            {
                if (!TryReadEntryInt(widthEntry.Text, out int width) || !TryReadEntryInt(heightEntry.Text, out int height))
                {
                    await ShowInfoAsync("输出宽高必须是整数。");
                    return;
                }
                await parent.UpdateRenderOutputAsync(outputId, nameEntry.Text?.Trim() ?? string.Empty,
                    pathEntry.Text?.Trim() ?? string.Empty, followSwitch.IsToggled, width, height,
                    enabledSwitch.IsToggled, audioSwitch.IsToggled);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Update render output", this);
                await ShowInfoAsync(ex.Message);
            }
        };

        addSegmentButton.Clicked += async (_, _) =>
        {
            try
            {
                parent.CreateRenderOutputMarker(outputId, nameEntry.Text?.Trim() ?? settings.Name,
                    pathEntry.Text?.Trim() ?? settings.OutputPath, followSwitch.IsToggled,
                    settings.Width, settings.Height, audioSwitch.IsToggled);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Add render output segment", this);
                await ShowInfoAsync(ex.Message);
            }
        };

        deleteButton.Clicked += async (_, _) =>
        {
            if (!await ConfirmAsync(Localized._Warn, $"删除输出 '{nameEntry.Text}' 的全部标记片段？")) return;
            try
            {
                await parent.RemoveRenderOutputAsync(outputId);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Remove render output", this);
                await ShowInfoAsync(ex.Message);
            }
        };

        var layout = new VerticalStackLayout { Spacing = 6, Padding = new Thickness(8) };
        layout.Children.Add(new Label { Text = $"输出 {outputId.ToString("N")[..8]}", FontAttributes = FontAttributes.Bold });
        layout.Children.Add(new Label { Text = "名称" });
        layout.Children.Add(nameEntry);
        layout.Children.Add(new Label { Text = "输出路径" });
        layout.Children.Add(pathEntry);
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "跟随主输出", VerticalOptions = LayoutOptions.Center }, followSwitch } });
        layout.Children.Add(new Label { Text = "宽度" });
        layout.Children.Add(widthEntry);
        layout.Children.Add(new Label { Text = "高度" });
        layout.Children.Add(heightEntry);
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "启用", VerticalOptions = LayoutOptions.Center }, enabledSwitch } });
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "包含音频", VerticalOptions = LayoutOptions.Center }, audioSwitch } });
        layout.Children.Add(new Label { Text = "标记片段", FontAttributes = FontAttributes.Bold, Margin = new Thickness(0, 6, 0, 0) });
        layout.Children.Add(markerInfo);
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { saveButton, addSegmentButton, deleteButton } });
        return new Border
        {
            Padding = 12,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            Content = layout,
        };
    }

    private View BuildStandaloneMultiOutputTab()
    {
        var root = new VerticalStackLayout { Spacing = 12, Padding = new Thickness(10) };
        if (!TryLoadJsonProjectData(out _, out var draft, out var assets, out _, out var error))
            return new ScrollView { Content = new Label { Text = error, TextColor = Colors.IndianRed } };

        var groups = GetEditableClipDtos(draft)
            .Where(RenderOutputClip.IsRenderOutput)
            .GroupBy(clip => RenderOutputClip.GetOutputId(clip))
            .OrderBy(group => group.Key)
            .ToArray();
        root.Children.Add(new Label
        {
            Text = "编辑独立输出。标记片段在时间线中创建、移动和调整长度。",
            FontSize = 12,
            TextColor = Colors.Gray,
        });
        if (groups.Length == 0)
            root.Children.Add(new Label { Text = "当前草稿没有多输出标记。", Opacity = 0.75 });

        foreach (var group in groups)
        {
            var markers = group.ToArray();
            var settings = RenderOutputSettings.FromExtraData(markers[0].MetaData) with { OutputId = group.Key };
            var nameEntry = new Entry { Text = settings.Name, Placeholder = "输出名称" };
            var pathEntry = new Entry { Text = settings.OutputPath, Placeholder = "输出路径" };
            var followSwitch = new Switch { IsToggled = settings.FollowMainOutput };
            var widthEntry = new Entry { Text = settings.Width.ToString(), Keyboard = Keyboard.Numeric };
            var heightEntry = new Entry { Text = settings.Height.ToString(), Keyboard = Keyboard.Numeric };
            var enabledSwitch = new Switch { IsToggled = settings.Enabled };
            var audioSwitch = new Switch { IsToggled = settings.IncludeAudio };
            widthEntry.IsEnabled = heightEntry.IsEnabled = !settings.FollowMainOutput;
            followSwitch.Toggled += (_, e) => widthEntry.IsEnabled = heightEntry.IsEnabled = !e.Value;
            var save = new Button { Text = Localized._Save };
            save.Clicked += async (_, _) =>
            {
                try
                {
                    if (!TryReadEntryInt(widthEntry.Text, out int width) || !TryReadEntryInt(heightEntry.Text, out int height))
                    {
                        await ShowInfoAsync("输出宽高必须是整数。");
                        return;
                    }
                    var updated = settings with
                    {
                        Name = nameEntry.Text?.Trim() ?? string.Empty,
                        OutputPath = pathEntry.Text?.Trim() ?? string.Empty,
                        FollowMainOutput = followSwitch.IsToggled,
                        Width = width,
                        Height = height,
                        Enabled = enabledSwitch.IsToggled,
                        IncludeAudio = audioSwitch.IsToggled,
                    };
                    foreach (var marker in markers)
                    {
                        marker.MetaData ??= new();
                        updated.WriteTo(marker.MetaData);
                    }
                    SetEditableClipDtos(draft, GetEditableClipDtos(draft));
                    await SaveJsonProjectDataAsync(draft, assets, $"Updated render output {updated.Name}");
                    tabView.SelectedItem.Content = BuildMultiOutputTab();
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Update standalone render output", this);
                    await ShowInfoAsync(ex.Message);
                }
            };
            var layout = new VerticalStackLayout { Spacing = 6, Padding = new Thickness(8) };
            layout.Children.Add(new Label { Text = $"输出 {group.Key.ToString("N")[..8]}", FontAttributes = FontAttributes.Bold });
            layout.Children.Add(nameEntry);
            layout.Children.Add(pathEntry);
            layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "跟随主输出", VerticalOptions = LayoutOptions.Center }, followSwitch } });
            layout.Children.Add(widthEntry);
            layout.Children.Add(heightEntry);
            layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "启用", VerticalOptions = LayoutOptions.Center }, enabledSwitch } });
            layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "包含音频", VerticalOptions = LayoutOptions.Center }, audioSwitch } });
            layout.Children.Add(new Label { Text = $"片段数：{markers.Length}", FontSize = 12 });
            layout.Children.Add(save);
            root.Children.Add(new Border { Padding = 12, StrokeShape = new RoundRectangle { CornerRadius = 8 }, Content = layout });
        }
        return new ScrollView { Content = root };
    }

    #endregion
}
