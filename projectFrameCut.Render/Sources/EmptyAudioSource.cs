namespace projectFrameCut.Render.Sources;

public static class EmptyAudioSource
{
    private const string Path = "#EmptyAudioSource";

    public static string CreatePath() => Path;

    public static bool IsPath(string? path) => path == Path;
}
