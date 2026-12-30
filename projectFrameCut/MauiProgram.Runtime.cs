using projectFrameCut.Render.RenderAPIBase.Plugins;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace projectFrameCut;
#pragma warning disable CA2211 // we need to expose these stuff
#pragma warning disable CS8618 // these will be initialized in the initializer

public static partial class MauiProgram
{
    internal static IReadOnlyList<IPluginBase> IntegratedPlugins { get; private set; } = [];

    public static StreamWriter LogWriter;

    public static string LogPath { get; private set; }

    public static string DataPath { get; private set; }

    public static string BasicDataPath { get; private set; }

    internal static void SetRenderDataRoot(string dataRoot) => BasicDataPath = Path.GetFullPath(dataRoot);

    internal static void SetCliRuntimePaths(string dataRoot, string appDataRoot, string cacheRoot)
    {
        DataPath = Path.GetFullPath(dataRoot);
        BasicDataPath = Path.GetFullPath(appDataRoot);
        if (!string.IsNullOrWhiteSpace(cacheRoot)) CachePath = Path.GetFullPath(cacheRoot);
    }

    public static string CachePath { get; private set; }

    public static string FFmpegRoot { get; private set; }

    public static string ProgramConfig = "?", ProgramCommit = "?", AssemblyName = "projectFrameCut", ProgramVersion = "0.0.0.0";

    public const string ReleaseCodeName = "GA 1";

    public static string AppIdentifier =>
#if MAUISDK
        AppInfo.PackageName;
#else
        "hexadecimal0x12e.projectFrameCut";
#endif

    private static readonly string[] FoldersNeedInUserdata =
    [
        "My Drafts",
        "My Assets",
        "My Templates",
        "My TextStyles",
        "My EffectGroups",
        "My VectorCompositions",
        "My AssemblySource",
        "RenderCache",
        "ResourceDatabase",
#if WINDOWS
        "My Assets\\.database",
        "My Assets\\.thumbnails",
        "My Assets\\.perAssetThumb",
#else
        "My Assets/.database",
        "My Assets/.thumbnails",
        "My Assets/.perAssetThumb",
        "Logs",
        "AppData",
#endif
    ];

    public static string[] CmdlineArgs = Array.Empty<string>();
    internal static bool NoCrashHandler { get; set; }

    public static bool IsStoreMode { get; private set; } = true;

#pragma warning disable CA2255 // yes this is application
    [ModuleInitializer]
#pragma warning restore CA2255 
    public static void LoadModuleConfig()
    {
        try
        {
            ProgramConfig = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown config";
            ProgramCommit = (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.2+unknown commit").Split('+').Last();
            AssemblyName = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyTitleAttribute>()?.Title ?? "projectFrameCut";
            CachePath = GetInitialCachePath();
            ProgramVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";
        }
        catch { }
    }

    private static string GetInitialCachePath()
    {
#if WINDOWS
        try
        {
            if (WinUI.App.IsPackaged())
                return Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path;
        }
        catch { }
#endif
        return Path.Combine(Path.GetTempPath(), new string(AssemblyName.Select(t => char.IsAsciiLetterOrDigit(t) ? t : '_').ToArray()));
    }

}
