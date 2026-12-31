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
    #region asset
    private View BuildAssetFilesTab()
    {
        var rows = new VerticalStackLayout { Spacing = 10, Padding = 10 };
        var refresh = new Button { AutomationId = "DraftSettings_AssetFiles_RefreshButton", Text = Localized.DraftSettingPage_ExternalSources_Refresh };
        var missingOnly = new CheckBox { AutomationId = "DraftSettings_AssetFiles_MissingOnlyCheckBox" };
        var status = new Label { LineBreakMode = LineBreakMode.WordWrap };
        var panel = new Grid
        {
            RowSpacing = 8,
            RowDefinitions = [new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Star }]
        };
        panel.Add(new HorizontalStackLayout
        {
            Spacing = 8,
            Children = { refresh, missingOnly, new Label { Text = Localized.DraftSettingPage_AssetFiles_MissingOnly, VerticalOptions = LayoutOptions.Center } }
        }, 0, 0);
        panel.Add(status, 0, 1);
        panel.Add(new ScrollView { Content = rows }, 0, 2);
        bool busy = false;

        async Task RefreshAsync()
        {
            if (busy) return;
            busy = true;
            panel.IsEnabled = false;
            rows.Clear();
            try
            {
                var files = await ReadAssetFilesAsync(CancellationToken.None);
                status.Text = Localized.DraftSettingPage_AssetFiles_Summary(files.Count, files.Count(f => f.IsMissing));
                foreach (var file in files.Where(f => !missingOnly.IsChecked || f.IsMissing))
                {
                    var relink = new Button
                    {
                        Text = Localized.DraftSettingPage_AssetFiles_Relink,
                        IsEnabled = IsStandaloneJsonMode || !parent.IsReadonly,
                        HorizontalOptions = LayoutOptions.Start
                    };
                    relink.Clicked += async (_, _) => await RelinkAsync(file);
                    rows.Add(new Border
                    {
                        Padding = 10,
                        Stroke = Colors.Gray,
                        StrokeThickness = 1,
                        StrokeShape = new RoundRectangle { CornerRadius = 8 },
                        Content = new VerticalStackLayout
                        {
                            Spacing = 5,
                            Children =
                            {
                                new Label { Text = file.Name, FontAttributes = FontAttributes.Bold },
                                new Label { Text = file.Path, LineBreakMode = LineBreakMode.CharacterWrap, FontSize = 12 },
                                new Label
                                {
                                    Text = file.IsMissing ? Localized.DraftSettingPage_AssetFiles_Missing : Localized.DraftSettingPage_AssetFiles_Available,
                                    TextColor = file.IsMissing ? Colors.OrangeRed : Colors.Green
                                },
                                new Label { Text = Localized.DraftSettingPage_AssetFiles_References(file.ReferenceCount), FontSize = 12 },
                                relink
                            }
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Log(ex, "List project asset files", this);
                status.Text = Localized._ExceptionTemplate(ex);
            }
            finally
            {
                busy = false;
                panel.IsEnabled = true;
            }
        }

        async Task RelinkAsync(ProjectAssetFile file)
        {
            if (busy || !IsStandaloneJsonMode && parent.IsReadonly) return;
            busy = true;
            rows.IsEnabled = false;
            try
            {
                var selected = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = Localized.DraftSettingPage_AssetFiles_Relink });
                if (selected is null) return;
                status.Text = Localized.DraftPage_ApplyingChanges;
                if (IsStandaloneJsonMode)
                    await MaintenanceClient.MaintainProjectAsync(new()
                    {
                        Operation = ProjectMaintenanceOperation.RelinkAsset,
                        Path = file.Path,
                        ReplacementPath = selected.FullPath,
                        Reason = Localized.DraftSettingPage_AssetFiles_Relink,
                    });
                else if (parent.IsRemoteProject)
                    await AssetImportUi.UploadReplacementAsync(panel.Window?.Page ?? parent, MaintenanceClient, selected,
                        (id, ct) => parent.RelinkAssetFileAsync(file, "", id, ct));
                else await parent.RelinkAssetFileAsync(file, selected.FullPath);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log(ex, "Relink project asset file", this);
                if (GetHostPage() is Page page)
                    await page.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
            }
            finally
            {
                rows.IsEnabled = true;
                busy = false;
                panel.IsEnabled = true;
                await RefreshAsync();
            }
        }

        refresh.Clicked += async (_, _) => await RefreshAsync();
        missingOnly.CheckedChanged += async (_, _) => await RefreshAsync();
        _ = RefreshAsync();
        return panel;
    }

    private async Task<List<ProjectAssetFile>> ReadAssetFilesAsync(CancellationToken ct)
        => ReadResult<List<ProjectAssetFile>>((await MaintenanceClient.MaintainProjectAsync(new()
        { Operation = ProjectMaintenanceOperation.ListAssetFiles }, ct).ConfigureAwait(false)).Json);

    #endregion
}
