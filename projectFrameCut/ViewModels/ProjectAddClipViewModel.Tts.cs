using projectFrameCut.DraftStuff;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;

namespace projectFrameCut.ViewModels;

public partial class ProjectAddClipViewModel
{
    public ObservableCollection<TtsTimbreItemViewModel> AvailableTtsTimbres { get; } = new();
    public ObservableCollection<TtsTimbreItemViewModel> FilteredTtsTimbres { get; } = new();
    public ObservableCollection<string> AvailableTtsLanguages { get; } = new();
    public ICommand RefreshTtsTimbresCommand { get; set; } = null!;

    private readonly List<string> ttsLanguageCodes = new();
    private int ttsLoadVersion;
    private bool ttsPreviewInProgress;

    public int SelectedTtsLanguageIndex
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                OnPropertyChanged();
                FilterTtsTimbres();
            }
        }
    } = 0;

    internal bool IsTtsPreviewInProgress => ttsPreviewInProgress;

    private void InitializeTtsCommands()
    {
        RefreshTtsTimbresCommand = new Command(async () => await LoadTtsTimbresAsync());
    }

    public async Task LoadTtsTimbresAsync()
    {
        if (!MainThread.IsMainThread)
        {
            await MainThread.InvokeOnMainThreadAsync(LoadTtsTimbresAsync);
            return;
        }
        int version = ++ttsLoadVersion;
        try
        {
            var registered = await Task.Run(PluginManager.GetAvailableTtsTimbres);
            if (version != ttsLoadVersion) return;

            AvailableTtsTimbres.Clear();
            foreach (var item in registered
                .OrderBy(t => t.ProviderTypeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Descriptor.MainSupportedLanguage, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Descriptor.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            {
                AvailableTtsTimbres.Add(new TtsTimbreItemViewModel(this, item));
            }
            RebuildTtsLanguageFilterOptions();
            FilterTtsTimbres();
        }
        catch (Exception ex)
        {
            Log(ex, "Load TTS timbres", this);
        }
    }

    private void RebuildTtsLanguageFilterOptions()
    {
        string? previousCode = SelectedTtsLanguageIndex > 0 && SelectedTtsLanguageIndex < ttsLanguageCodes.Count
            ? ttsLanguageCodes[SelectedTtsLanguageIndex]
            : null;

        var codes = AvailableTtsTimbres
            .SelectMany(t => t.SupportedLanguageCategories)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(code => (Code: code, Display: FormatLanguageCategoryDisplay(code)))
            .GroupBy(x => x.Display, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => g.First())
            .OrderBy(x => x.Display, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        ttsLanguageCodes.Clear();
        AvailableTtsLanguages.Clear();

        ttsLanguageCodes.Add(string.Empty);
        AvailableTtsLanguages.Add(PPLocalizedResources.Effect_Add_Search_Any);

        foreach (var (code, display) in codes)
        {
            ttsLanguageCodes.Add(code);
            AvailableTtsLanguages.Add(display);
        }

        int restoredIndex = previousCode is not null
            ? ttsLanguageCodes.FindIndex(1, c => string.Equals(c, previousCode, StringComparison.OrdinalIgnoreCase))
            : -1;
        SelectedTtsLanguageIndex = restoredIndex >= 0 ? restoredIndex : 0;
        OnPropertyChanged(nameof(SelectedTtsLanguageIndex));
    }

    internal static string ExtractLanguageCategory(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return string.Empty;
        string trimmed = tag.Trim();
        try
        {
            var culture = CultureInfo.GetCultureInfo(trimmed);
            if (!string.IsNullOrWhiteSpace(culture.TwoLetterISOLanguageName)
                && !string.Equals(culture.TwoLetterISOLanguageName, "iv", StringComparison.OrdinalIgnoreCase))
                return culture.TwoLetterISOLanguageName.ToLowerInvariant();
        }
        catch (CultureNotFoundException) { }

        int sep = trimmed.IndexOfAny(['-', '_']);
        return (sep > 0 ? trimmed[..sep] : trimmed).ToLowerInvariant();
    }

    private static string FormatLanguageCategoryDisplay(string primaryCode)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(primaryCode);
            if (!string.IsNullOrWhiteSpace(culture.DisplayName))
                return culture.DisplayName;
        }
        catch (CultureNotFoundException) { }
        return primaryCode;
    }

    public void FilterTtsTimbres()
    {
        if (!MainThread.IsMainThread)
        {
            MainThread.BeginInvokeOnMainThread(FilterTtsTimbres);
            return;
        }
        string search = SearchText?.Trim() ?? "";
        string? selectedLanguage = SelectedTtsLanguageIndex > 0 && SelectedTtsLanguageIndex < ttsLanguageCodes.Count
            ? ttsLanguageCodes[SelectedTtsLanguageIndex]
            : null;
        FilteredTtsTimbres.Clear();
        foreach (var item in AvailableTtsTimbres)
        {
            if (selectedLanguage is not null && !item.SupportsLanguageCategory(selectedLanguage))
                continue;
            if (string.IsNullOrEmpty(search) || item.Matches(search))
                FilteredTtsTimbres.Add(item);
        }
    }

    private void NotifyTtsPreviewStateChanged()
    {
        foreach (var item in AvailableTtsTimbres)
            item.NotifyPreviewStateChanged();
    }

    internal async Task PreviewTtsTimbreAsync(TtsTimbreItemViewModel timbre)
    {
        if (!TtsPreviewService.IsSupported || ttsPreviewInProgress) return;
        ttsPreviewInProgress = true;
        NotifyTtsPreviewStateChanged();
        using var cancellation = new CancellationTokenSource();
        void Stop(object? sender, EventArgs e) => cancellation.Cancel();
        _draftPage.Disappearing += Stop;
        try
        {
            await TtsPreviewService.PreviewTimbreAsync(timbre.RegisteredTimbre, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log(ex, $"Preview TTS timbre '{timbre.TimbreIdentifier}'", this);
            await _draftPage.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            _draftPage.Disappearing -= Stop;
            ttsPreviewInProgress = false;
            NotifyTtsPreviewStateChanged();
        }
    }

    internal void AddTtsClip(TtsTimbreItemViewModel timbre)
    {
        if (_draftPage.IsReadonly) return;
        string label = string.IsNullOrWhiteSpace(timbre.DisplayName) ? "TTS" : timbre.DisplayName;
        BeginTimelineClipPlacement((track, start) =>
        {
            var clip = _draftPage.CreateAndAddClip(
                startX: start,
                width: _draftPage.FrameToPixel(90),
                trackIndex: track,
                id: null,
                labelText: label,
                background: ClipElementUI.DetermineAssetColor(ClipMode.AudioClip),
                resolveOverlap: true,
                relativeStart: 0,
                maxFrames: 0);
            clip.ClipType = ClipMode.AudioClip;
            clip.TypeName = nameof(TtsClip);
            clip.FromPlugin = InternalPluginBase.InternalPluginBaseID;
            clip.isInfiniteLength = true;
            clip.ExtraData[TtsClip.SourceKey] = timbre.ProviderTypeName;
            clip.ExtraData[TtsClip.TimbreKey] = timbre.TimbreIdentifier;
            clip.ExtraData[TtsClip.PluginKey] = timbre.PluginId;
            return clip;
        }, useSubTrack: true, name: label);
        ClipAdded?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class TtsTimbreItemViewModel : INotifyPropertyChanged
{
    private readonly ProjectAddClipViewModel _parent;

    internal PluginManager.RegisteredTtsTimbre RegisteredTimbre { get; }
    public string PluginId { get; }
    public string ProviderTypeName { get; }
    public string TimbreIdentifier { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public string MainSupportedLanguage { get; }
    public string AdditionalSupportedLanguages { get; }
    public IReadOnlyList<string> SupportedLanguages { get; }
    public IReadOnlyList<string> SupportedLanguageCategories { get; }
    public string LanguageDisplay { get; }
    public string ProviderDisplay { get; }
    public string PreviewTooltip => PPLocalizedResources.Tts_Preview;
    public bool CanPreview => TtsPreviewService.IsSupported && !_parent.IsTtsPreviewInProgress;
    public Command PreviewCommand { get; }
    public ICommand AddCommand { get; }

    public string MainSupportedLanguageDisplayName { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public TtsTimbreItemViewModel(ProjectAddClipViewModel parent, PluginManager.RegisteredTtsTimbre timbre)
    {
        _parent = parent;
        RegisteredTimbre = timbre;
        PluginId = timbre.PluginId;
        ProviderTypeName = timbre.ProviderTypeName;
        TimbreIdentifier = timbre.Descriptor.TimbreIdentifier;
        DisplayName = string.IsNullOrWhiteSpace(timbre.Descriptor.DisplayName)
            ? timbre.Descriptor.TimbreIdentifier
            : timbre.Descriptor.DisplayName;
        Description = timbre.Descriptor.Description ?? string.Empty;
        MainSupportedLanguage = timbre.Descriptor.MainSupportedLanguage ?? string.Empty;
        AdditionalSupportedLanguages = timbre.Descriptor.AdditionalSupportedLanguages ?? string.Empty;
        try
        {
            MainSupportedLanguageDisplayName = CultureInfo.GetCultureInfo(MainSupportedLanguage).DisplayName;
        }
        catch
        {
            MainSupportedLanguageDisplayName = MainSupportedLanguage;
        }

        var extras = AdditionalSupportedLanguages
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var supported = new List<string>();
        if (!string.IsNullOrWhiteSpace(MainSupportedLanguage))
            supported.Add(MainSupportedLanguage.Trim());
        foreach (var extra in extras)
        {
            if (!supported.Contains(extra, StringComparer.OrdinalIgnoreCase))
                supported.Add(extra);
        }
        SupportedLanguages = supported;
        SupportedLanguageCategories = supported
            .Select(ProjectAddClipViewModel.ExtractLanguageCategory)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        LanguageDisplay = (string.IsNullOrWhiteSpace(MainSupportedLanguage), extras.Length) switch
        {
            (false, > 0) => $"{MainSupportedLanguage} (+{string.Join(", ", extras)})",
            (false, 0) => MainSupportedLanguage,
            (true, > 0) => string.Join(", ", extras),
            _ => string.Empty
        };

        string? pluginName = PluginManager.LoadedPlugins.TryGetValue(PluginId, out var plugin) ? plugin.Name : null;
        ProviderDisplay = string.IsNullOrWhiteSpace(pluginName) || string.Equals(pluginName, ProviderTypeName, StringComparison.OrdinalIgnoreCase)
            ? ProviderTypeName
            : $"{ProviderTypeName} · {pluginName}";

        PreviewCommand = new Command(async () => await _parent.PreviewTtsTimbreAsync(this), () => CanPreview);
        AddCommand = new Command(() => _parent.AddTtsClip(this));
    }

    internal void NotifyPreviewStateChanged()
    {
        OnPropertyChanged(nameof(CanPreview));
        PreviewCommand.ChangeCanExecute();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public bool SupportsLanguageCategory(string primaryCode) =>
        SupportedLanguageCategories.Any(c => string.Equals(c, primaryCode, StringComparison.OrdinalIgnoreCase));

    public bool Matches(string query) =>
        DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Description.Contains(query, StringComparison.OrdinalIgnoreCase)
        || MainSupportedLanguage.Contains(query, StringComparison.OrdinalIgnoreCase)
        || AdditionalSupportedLanguages.Contains(query, StringComparison.OrdinalIgnoreCase)
        || ProviderTypeName.Contains(query, StringComparison.OrdinalIgnoreCase)
        || ProviderDisplay.Contains(query, StringComparison.OrdinalIgnoreCase)
        || TimbreIdentifier.Contains(query, StringComparison.OrdinalIgnoreCase);
}
