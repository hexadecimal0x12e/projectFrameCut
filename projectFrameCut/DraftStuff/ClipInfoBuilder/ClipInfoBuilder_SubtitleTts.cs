using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Services;
using projectFrameCut.Shared.Text;
using projectFrameCut.ViewModels;
using System.Globalization;
using System.Text;
using GridLength = Microsoft.Maui.GridLength;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;

namespace projectFrameCut.DraftStuff;

public partial class ClipInfoBuilder
{
    private bool subtitleTtsPreviewInProgress;

    private sealed class SubtitleTtsVoiceItem
    {
        public required PluginManager.RegisteredTtsTimbre Timbre { get; init; }
        public required string DisplayName { get; init; }
        public required string Description { get; init; }
        public required string ProviderDisplay { get; init; }
        public required string MainSupportedLanguageDisplayName { get; init; }
        public required IReadOnlyList<string> SupportedLanguageCategories { get; init; }

        public bool SupportsLanguageCategory(string code) =>
            SupportedLanguageCategories.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<View> BuildSubtitleTtsTab(ClipElementUI clip)
    {
        var allVoices = await LoadSubtitleTtsVoicesAsync();
        var root = new VerticalStackLayout { Padding = 10, Spacing = 8, IsEnabled = !page.IsReadonly };
        var error = new Label { TextColor = Colors.OrangeRed, IsVisible = false };
        var status = new Label { FontSize = 12 };
        var languagePicker = new Picker { WidthRequest = 210, HorizontalOptions = LayoutOptions.Start };
        var refresh = new Button { Text = "↻", FontSize = 18, WidthRequest = 40, HeightRequest = 34 };
        ToolTipProperties.SetText(refresh, Localized.DraftSettingPage_ExternalSources_Refresh);
        var list = new CollectionView { HeightRequest = 240, SelectionMode = SelectionMode.Single };
        list.ItemTemplate = new DataTemplate(() =>
        {
            var name = new Label { FontAttributes = FontAttributes.Bold, MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation };
            name.SetBinding(Label.TextProperty, nameof(SubtitleTtsVoiceItem.DisplayName));
            var description = new Label { FontSize = 12, Opacity = 0.8, MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation };
            description.SetBinding(Label.TextProperty, nameof(SubtitleTtsVoiceItem.Description));
            var provider = new Label { FontSize = 11, Opacity = 0.65, MaxLines = 1, LineBreakMode = LineBreakMode.TailTruncation };
            provider.SetBinding(Label.TextProperty, nameof(SubtitleTtsVoiceItem.ProviderDisplay));
            var language = new Label { FontSize = 11, VerticalOptions = LayoutOptions.Center, MaxLines = 1, LineBreakMode = LineBreakMode.TailTruncation };
            language.SetBinding(Label.TextProperty, nameof(SubtitleTtsVoiceItem.MainSupportedLanguageDisplayName));
            var preview = new Button
            {
                Text = "👂",
                CornerRadius = 4,
                Padding = 0,
                WidthRequest = 38,
                HeightRequest = 32,
                IsEnabled = TtsPreviewService.IsSupported
            };
            ToolTipProperties.SetText(preview, PPLocalizedResources.Tts_Preview);
            preview.Clicked += async (_, _) => await RunPanelActionAsync(() =>
            {
                if (preview.BindingContext is not SubtitleTtsVoiceItem item) return Task.CompletedTask;
                return PreviewSubtitleTtsVoiceAsync(item, preview, ShowError);
            });
            var footer = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Star },
                    new ColumnDefinition { Width = GridLength.Auto }
                },
                ColumnSpacing = 4,
                BackgroundColor = Color.FromArgb("#22000000"),
                Padding = 4
            };
            footer.Add(language, 0, 0);
            footer.Add(preview, 1, 0);
            var content = new VerticalStackLayout { Padding = 10, Spacing = 3, Children = { name, description, provider } };
            var card = new Grid
            {
                RowDefinitions =
                {
                    new RowDefinition { Height = GridLength.Star },
                    new RowDefinition { Height = GridLength.Auto }
                }
            };
            card.Add(content, 0, 0);
            card.Add(footer, 0, 1);
            return new Border
            {
                StrokeThickness = 1,
                Stroke = Colors.Gray,
                BackgroundColor = Color.FromArgb("#11000000"),
                HeightRequest = 140,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 },
                Content = card
            };
        });

        var generate = new Button { Text = Localized.Subtitle_TtsGenerate, HorizontalOptions = LayoutOptions.Fill };
        var languageCodes = new List<string>();
        SubtitleTtsVoiceItem? selectedVoice = null;
        bool generating = false;
        bool updatingLanguages = false;

        void ShowError(Exception ex)
        {
            Log(ex, $"Generate TTS for subtitles of clip {clip.Id}", page);
            error.Text = Localized._ExceptionTemplate(ex);
            error.IsVisible = true;
        }

        void ShowMessage(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }

        void RebuildLanguageOptions(string? preferredCode = null)
        {
            var codes = allVoices
                .SelectMany(v => v.SupportedLanguageCategories)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(code => (Code: code, Display: FormatLanguageCategoryDisplay(code)))
                .GroupBy(x => x.Display, StringComparer.CurrentCultureIgnoreCase)
                .Select(g => g.First())
                .OrderBy(x => x.Display, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            languageCodes.Clear();
            languageCodes.Add(string.Empty);
            var labels = new List<string> { PPLocalizedResources.Effect_Add_Search_Any };
            foreach (var (code, display) in codes)
            {
                languageCodes.Add(code);
                labels.Add(display);
            }
            int restored = preferredCode is not null
                ? languageCodes.FindIndex(1, c => string.Equals(c, preferredCode, StringComparison.OrdinalIgnoreCase))
                : -1;
            updatingLanguages = true;
            languagePicker.ItemsSource = labels;
            languagePicker.SelectedIndex = restored >= 0 ? restored : 0;
            updatingLanguages = false;
        }

        void FilterVoices()
        {
            string? selectedLanguage = languagePicker.SelectedIndex > 0 && languagePicker.SelectedIndex < languageCodes.Count
                ? languageCodes[languagePicker.SelectedIndex]
                : null;
            var filtered = allVoices
                .Where(v => selectedLanguage is null || v.SupportsLanguageCategory(selectedLanguage))
                .ToArray();
            list.ItemsSource = filtered;
            if (selectedVoice is null) return;
            var keep = filtered.FirstOrDefault(v => IsSameVoice(v, selectedVoice));
            selectedVoice = keep;
            list.SelectedItem = keep;
        }

        void UpdateGenerateState() => generate.IsEnabled = !generating && selectedVoice is not null;

        async Task ReloadVoicesAsync(string? preferredLanguageCode)
        {
            refresh.IsEnabled = false;
            try
            {
                allVoices = await LoadSubtitleTtsVoicesAsync();
                RebuildLanguageOptions(preferredLanguageCode);
                FilterVoices();
                UpdateGenerateState();
            }
            finally { refresh.IsEnabled = true; }
        }

        async Task GenerateAsync()
        {
            if (generating) return;
            if (selectedVoice is null)
            {
                ShowMessage(Localized.Subtitle_TtsNoVoice);
                return;
            }

            SubtitleData data;
            try
            {
                data = clip.ExtraData.TryGetValue(SubtitleData.MetadataKey, out var raw)
                    ? SubtitleData.Restore(raw).Clone()
                    : new();
                data.Validate();
            }
            catch (Exception ex) { ShowError(ex); return; }

            var cues = data.Cues
                .OrderBy(c => c.StartMilliseconds)
                .Select(c => (Cue: c, Text: ExtractSubtitlePlainText(c.Markdown)))
                .Where(x => !string.IsNullOrWhiteSpace(x.Text))
                .ToArray();
            if (cues.Length == 0)
            {
                ShowMessage(Localized.Subtitle_TtsNoCues);
                return;
            }

            error.IsVisible = false;
            status.Text = "";
            generating = true;
            generate.IsEnabled = false;
            list.IsEnabled = false;
            refresh.IsEnabled = false;
            languagePicker.IsEnabled = false;
            using var cancellation = new CancellationTokenSource();
            void Cancel(object? sender, EventArgs e) => cancellation.Cancel();
            page.Disappearing += Cancel;
            root.Unloaded += Cancel;
            try
            {
                var timbre = selectedVoice.Timbre;
                uint fps = page.ProjectInfo.TargetFrameRate;
                var results = new List<DraftPage.SubtitleTtsClipRequest>();
                await Task.Run(async () =>
                {
                    var source = timbre.Factory()
                        ?? throw new InvalidOperationException($"TTS timbre '{timbre.Descriptor.TimbreIdentifier}' factory returned null.");
                    source.Initialize();
                    var arguments = source.Fields.ToDictionary(f => f.Id, f => source.ReadArgument(f.Id, null));
                    for (int i = 0; i < cues.Length; i++)
                    {
                        cancellation.Token.ThrowIfCancellationRequested();
                        int index = i;
                        MainThread.BeginInvokeOnMainThread(() =>
                            status.Text = $"{Localized.Subtitle_TtsGenerating} ({index + 1}/{cues.Length})");
                        var samples = await source.SynthesizeAsync(cues[i].Text, arguments, cancellation.Token).ConfigureAwait(false);
                        if (samples.SampleCount <= 0 || samples.SamplePerSecond <= 0)
                            throw new InvalidDataException(
                                $"TTS source '{timbre.ProviderTypeName}/{timbre.Descriptor.TimbreIdentifier}' returned an invalid sample layout.");
                        uint durationFrames = Math.Max(1u,
                            checked((uint)Math.Ceiling((decimal)samples.SampleCount * fps / samples.SamplePerSecond)));
                        results.Add(new DraftPage.SubtitleTtsClipRequest(cues[i].Cue, cues[i].Text, durationFrames));
                    }
                }, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                var created = page.AddSubtitleTtsClips(clip, results, timbre);
                status.Text = $"{Localized.Subtitle_TtsGenerated} ({created.Count})";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                status.Text = "";
            }
            catch (Exception ex) { ShowError(ex); }
            finally
            {
                page.Disappearing -= Cancel;
                root.Unloaded -= Cancel;
                generating = false;
                list.IsEnabled = true;
                refresh.IsEnabled = true;
                languagePicker.IsEnabled = true;
                UpdateGenerateState();
            }
        }

        languagePicker.SelectedIndexChanged += (_, _) =>
        {
            if (!updatingLanguages) RunPanelAction(FilterVoices);
        };
        refresh.Clicked += async (_, _) => await RunPanelActionAsync(() =>
        {
            string? preferred = languagePicker.SelectedIndex > 0 && languagePicker.SelectedIndex < languageCodes.Count
                ? languageCodes[languagePicker.SelectedIndex]
                : null;
            return ReloadVoicesAsync(preferred);
        });
        list.SelectionChanged += (_, e) =>
        {
            if (generating) return;
            selectedVoice = e.CurrentSelection.FirstOrDefault() as SubtitleTtsVoiceItem;
            error.IsVisible = false;
            UpdateGenerateState();
        };
        generate.Clicked += async (_, _) => await RunPanelActionAsync(GenerateAsync);

        root.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { languagePicker, refresh } });
        root.Children.Add(new Label { Text = PPLocalizedResources.Tts_Voice, FontSize = 12 });
        root.Children.Add(list);
        root.Children.Add(generate);
        root.Children.Add(status);
        root.Children.Add(error);

        RebuildLanguageOptions();
        FilterVoices();
        UpdateGenerateState();
        return new ScrollView { Content = root };
    }

    private async Task PreviewSubtitleTtsVoiceAsync(SubtitleTtsVoiceItem item, Button button, Action<Exception> showError)
    {
        if (!TtsPreviewService.IsSupported || subtitleTtsPreviewInProgress) return;
        subtitleTtsPreviewInProgress = true;
        button.IsEnabled = false;
        using var cancellation = new CancellationTokenSource();
        void Stop(object? sender, EventArgs e) => cancellation.Cancel();
        page.Disappearing += Stop;
        try
        {
            await TtsPreviewService.PreviewTimbreAsync(item.Timbre, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { showError(ex); }
        finally
        {
            page.Disappearing -= Stop;
            subtitleTtsPreviewInProgress = false;
            button.IsEnabled = true;
        }
    }

    private static async Task<List<SubtitleTtsVoiceItem>> LoadSubtitleTtsVoicesAsync()
    {
        var registered = await Task.Run(PluginManager.GetAvailableTtsTimbres);
        return registered
            .OrderBy(t => t.ProviderTypeName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Descriptor.MainSupportedLanguage, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Descriptor.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(CreateSubtitleTtsVoiceItem)
            .ToList();
    }

    private static SubtitleTtsVoiceItem CreateSubtitleTtsVoiceItem(PluginManager.RegisteredTtsTimbre timbre)
    {
        var descriptor = timbre.Descriptor;
        string displayName = string.IsNullOrWhiteSpace(descriptor.DisplayName)
            ? descriptor.TimbreIdentifier
            : descriptor.DisplayName;
        string mainLanguage = descriptor.MainSupportedLanguage ?? string.Empty;
        string mainLanguageDisplay;
        try { mainLanguageDisplay = CultureInfo.GetCultureInfo(mainLanguage).DisplayName; }
        catch { mainLanguageDisplay = mainLanguage; }
        var extras = (descriptor.AdditionalSupportedLanguages ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var supported = new List<string>();
        if (!string.IsNullOrWhiteSpace(mainLanguage)) supported.Add(mainLanguage.Trim());
        foreach (var extra in extras)
            if (!supported.Contains(extra, StringComparer.OrdinalIgnoreCase)) supported.Add(extra);
        var categories = supported
            .Select(ProjectAddClipViewModel.ExtractLanguageCategory)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        string? pluginName = PluginManager.LoadedPlugins.TryGetValue(timbre.PluginId, out var plugin) ? plugin.Name : null;
        string providerDisplay = string.IsNullOrWhiteSpace(pluginName)
            || string.Equals(pluginName, timbre.ProviderTypeName, StringComparison.OrdinalIgnoreCase)
            ? timbre.ProviderTypeName
            : $"{timbre.ProviderTypeName} · {pluginName}";
        return new SubtitleTtsVoiceItem
        {
            Timbre = timbre,
            DisplayName = displayName,
            Description = descriptor.Description ?? string.Empty,
            ProviderDisplay = providerDisplay,
            MainSupportedLanguageDisplayName = mainLanguageDisplay,
            SupportedLanguageCategories = categories
        };
    }

    private static bool IsSameVoice(SubtitleTtsVoiceItem left, SubtitleTtsVoiceItem right) =>
        string.Equals(left.Timbre.PluginId, right.Timbre.PluginId, StringComparison.Ordinal)
        && string.Equals(left.Timbre.ProviderTypeName, right.Timbre.ProviderTypeName, StringComparison.Ordinal)
        && string.Equals(left.Timbre.Descriptor.TimbreIdentifier, right.Timbre.Descriptor.TimbreIdentifier, StringComparison.Ordinal);

    private static string FormatLanguageCategoryDisplay(string primaryCode)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(primaryCode);
            if (!string.IsNullOrWhiteSpace(culture.DisplayName)) return culture.DisplayName;
        }
        catch (CultureNotFoundException) { }
        return primaryCode;
    }

    private static string ExtractSubtitlePlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var builder = new StringBuilder();
        foreach (var run in MarkdownText.Parse(markdown)) builder.Append(run.Text);
        return builder.ToString().Trim();
    }
}
