using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Holds user-defined text style presets stored as <see cref="TextClipPreset"/> JSON files
/// under <c>{userDataRoot}/My TextStyles</c>.
/// </summary>
internal sealed class TextStyleLibraryService(string? userDataRoot)
{
    private const string DirectoryName = "My TextStyles";
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal string? UserDataRoot { get; } = string.IsNullOrWhiteSpace(userDataRoot)
        ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDataRoot));

    internal string? DirectoryPath => UserDataRoot is null ? null : Path.Combine(UserDataRoot, DirectoryName);

    internal Task<List<string>> ListAsync()
    {
        var items = new List<string>();
        if (DirectoryPath is not { } directory || !Directory.Exists(directory)) return Task.FromResult(items);
        foreach (var path in EnumerateStyleFiles(directory))
        {
            try { items.Add(File.ReadAllText(path)); }
            catch (Exception ex) { Logger.Log(ex, $"Load text style {path}"); }
        }
        return Task.FromResult(items);
    }

    /// <summary>Style files may live in the flat legacy layout or inside a resource folder; keep the newest copy per id.</summary>
    private static List<string> EnumerateStyleFiles(string directory)
    {
        var files = new List<string>();
        var seen = new HashSet<Guid>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories)
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            Guid id = Guid.Empty;
            try { id = Parse(File.ReadAllText(path)).Id; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Logger.Log(ex, $"Read text style {path}");
            }
            if (id == Guid.Empty || seen.Add(id)) files.Add(path);
        }
        return files;
    }

    internal async Task SaveAsync(string presetJson)
    {
        var preset = Parse(presetJson);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { Write(preset); }
        finally { _gate.Release(); }
    }

    internal async Task DeleteAsync(Guid id)
    {
        if (id == Guid.Empty) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (DirectoryPath is not { } directory) return;
            var path = Path.Combine(directory, $"{id}.json");
            if (File.Exists(path)) File.Delete(path);
            var resourceDirectory = Path.Combine(directory, id.ToString());
            if (Directory.Exists(resourceDirectory)) Directory.Delete(resourceDirectory, recursive: true);
        }
        finally { _gate.Release(); }
    }

    internal async Task ImportAsync(string presetJson)
    {
        var preset = Parse(presetJson);
        preset.Id = Guid.NewGuid();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var names = ReadNames();
            var baseName = string.IsNullOrWhiteSpace(preset.Name) ? "Text style" : preset.Name;
            var name = baseName;
            for (int i = 2; names.Contains(name); i++) name = $"{baseName} ({i})";
            preset.Name = name;
            Write(preset);
        }
        finally { _gate.Release(); }
    }

    private void Write(TextClipPreset preset)
    {
        var directory = DirectoryPath ?? throw new InvalidOperationException("The editing server does not have a text style library root.");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{preset.Id}.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, ProjectPersistenceService.Encode(preset));
        File.Move(temp, path, overwrite: true);
    }

    private HashSet<string> ReadNames()
    {
        var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        if (DirectoryPath is not { } directory || !Directory.Exists(directory)) return names;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories))
        {
            try { names.Add(Parse(File.ReadAllText(path)).Name); }
            catch (Exception ex) { Logger.Log(ex, $"Read text style name {path}"); }
        }
        return names;
    }

    private static TextClipPreset Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("Empty text style file.");
        TextClipPreset preset;
        try { preset = ProjectPersistenceService.Decode<TextClipPreset>(json); }
        catch (Exception ex) { throw new InvalidDataException($"Invalid text style file: {ex.Message}", ex); }
        if (preset.Version != 1 || preset.Id == Guid.Empty || string.IsNullOrWhiteSpace(preset.Name)
            || preset.Style is null || preset.Clip is null)
            throw new InvalidDataException("Invalid text style file or version.");
        return preset;
    }
}
