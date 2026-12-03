using Microsoft.Maui.Controls;
using projectFrameCut.Services;
using static projectFrameCut.Setting.SettingManager.SettingsManager;

namespace projectFrameCut.Setting.SettingPages;

internal sealed class RemoteSourcesSettingPage : ContentPage
{
    private readonly VerticalStackLayout _sources = new() { Spacing = 8 };

    internal RemoteSourcesSettingPage()
    {
        Title = SettingLocalizedResources.RemoteSources_Title;
        var add = new Button { Text = SettingLocalizedResources.RemoteSources_Add, HorizontalOptions = LayoutOptions.Start };
        add.Clicked += async (_, _) => await EditSourceAsync();

        Content = new ScrollView
        {
            Content = new VerticalStackLayout { Padding = 16, Spacing = 12, Children = { _sources, add } }
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        ShowSources();
    }

    private void ShowSources()
    {
        _sources.Children.Clear();
        foreach (var source in RemoteSources.Read())
        {
            var edit = new Button { Text = Localized.DraftPage_ContextMenu_Edit };
            var remove = new Button { Text = Localized._Remove };
            edit.Clicked += async (_, _) => await EditSourceAsync(source);
            remove.Clicked += async (_, _) => await RemoveSourceAsync(source);
            _sources.Children.Add(new Border
            {
                Padding = 12,
                Content = new VerticalStackLayout
                {
                    Spacing = 6,
                    Children =
                    {
                        new Label { Text = source.Name, FontAttributes = FontAttributes.Bold },
                        new Label { Text = source.Server.AbsoluteUri, LineBreakMode = LineBreakMode.WordWrap },
                        new HorizontalStackLayout { Spacing = 8, Children = { edit, remove } }
                    }
                }
            });
        }
    }

    private async Task EditSourceAsync(RemoteSource? source = null)
    {
        var name = new Entry { Text = source?.CustomName, Placeholder = source?.Manifest?.DisplayName };
        var address = new Entry { Text = source?.Server.AbsoluteUri, Placeholder = "https://server:32123", Keyboard = Keyboard.Url };
        var token = new Entry { IsPassword = true, Placeholder = source is null ? null : SettingLocalizedResources.RemoteSources_KeepToken };
        var save = new Button { Text = Localized._Save, HorizontalOptions = LayoutOptions.Start };
        var page = new ContentPage
        {
            Title = source?.Name ?? SettingLocalizedResources.RemoteSources_Add,
            Content = new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Padding = 16,
                    Spacing = 8,
                    Children =
                    {
                        new Label { Text = Localized.AssetPage_Info_Name }, name,
                        new Label { Text = SettingLocalizedResources.RemoteSources_Address }, address,
                        new Label { Text = SettingLocalizedResources.RemoteSources_Token }, token,
                        save
                    }
                }
            }
        };
        save.Clicked += async (_, _) =>
        {
            save.IsEnabled = false;
            try
            {
                await RemoteSources.SaveAsync(source, name.Text, address.Text, token.Text);
                if (Navigation.NavigationStack.LastOrDefault() == page) await Navigation.PopAsync();
            }
            catch (Exception ex)
            {
                Log(ex, "Save remote source", this);
                await page.DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
            }
            finally { save.IsEnabled = true; }
        };
        await Navigation.PushAsync(page);
    }

    private async Task RemoveSourceAsync(RemoteSource source)
    {
        if (!await DisplayAlertAsync(Localized._Warn,
            $"{SettingLocalizedResources.RemoteSources_RemoveConfirm}\n{source.Name}\n{source.Server}", Localized._Remove, Localized._Cancel)) return;
        try
        {
            await RemoteSources.RemoveAsync(source);
            ShowSources();
        }
        catch (Exception ex)
        {
            Log(ex, "Remove remote source", this);
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
    }
}
