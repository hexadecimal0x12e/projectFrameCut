using Microsoft.Maui.Controls;
using projectFrameCut.Services;

namespace projectFrameCut.Controls;

public sealed class RemoteSourcePicker : Picker
{
    private List<RemoteSource> _sources = [];
    private bool _refreshing;

    internal RemoteSource? Source { get; private set; }
    internal event EventHandler? SourceChanged;

    public RemoteSourcePicker()
    {
        MaximumWidthRequest = 240;
        IsVisible = MauiProgram.ShowRemoteSources;
        if (!IsVisible) return;

        SelectedIndexChanged += (_, _) =>
        {
            if (_refreshing || SelectedIndex < 0 || SelectedIndex > _sources.Count) return;
            Source = SelectedIndex == 0 ? null : _sources[SelectedIndex - 1];
            RemoteSources.SelectedSourceId = Source?.Id;
            SourceChanged?.Invoke(this, EventArgs.Empty);
        };
    }

    internal bool Refresh(string localName, bool selectLocal = false)
    {
        if (!MauiProgram.ShowRemoteSources) return false;

        var previous = Source;
        _sources = RemoteSources.Read();
        var names = _sources.Select(source => source.Name).Prepend(localName).ToLookup(name => name, StringComparer.CurrentCultureIgnoreCase);
        var id = selectLocal ? null : RemoteSources.SelectedSourceId;
        var index = _sources.FindIndex(source => source.Id == id);
        _refreshing = true;
        try
        {
            ItemsSource = _sources.Select(source => names[source.Name].Count() > 1 ? $"{source.Name} ({source.Server})" : source.Name)
                .Prepend(localName).ToArray();
            Source = index < 0 ? null : _sources[index];
            SelectedIndex = index + 1;
        }
        finally { _refreshing = false; }
        return Source != previous;
    }
}
