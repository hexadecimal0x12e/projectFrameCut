using System.Text.Json;

namespace projectFrameCut;

public static partial class MauiProgram
{
    internal static void InitializeHeadless(string[] args)
    {
        CmdlineArgs = args;
        IsStoreMode = false;
        var platformDataPath = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hexadecimal0x12e", AppIdentifier)
            : OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "projectFrameCut")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".projectFrameCut", "AppData");
        var command = args.FirstOrDefault()?.ToLowerInvariant();
        if ((command is "server" or "headless") && args.Any(arg => arg.Equals("--projectsRoot", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("--projectsRoot=", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Use --dataRoot=<path> to set the headless user data directory.");
        string? Option(string name) => CLIProgram.GetOption(args, name, required: false);
        var dataRoot = Option("dataRoot") ?? args.FirstOrDefault(a => a.StartsWith("-dataRoot=", StringComparison.OrdinalIgnoreCase))?["-dataRoot=".Length..];
        bool managesProjects = command == "server";
        var workerUserDataRoot = command is "editing_server" or "managed_render_server" or "rpc_server" or "render" ? Option("userDataRoot") : null;
        var userDataRoot = workerUserDataRoot ?? (command == "rpc_server" ? null : dataRoot);
        if (userDataRoot is null)
        {
            var overridePath = Path.Combine(command == "rpc_server" && dataRoot is not null ? Path.GetFullPath(dataRoot) : platformDataPath, "OverrideUserDataPath.txt");
            if (File.Exists(overridePath)) userDataRoot = File.ReadAllText(overridePath).Trim();
            if (string.IsNullOrWhiteSpace(userDataRoot))
            {
                var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
                if (string.IsNullOrWhiteSpace(documents))
                    documents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
                userDataRoot = Path.Combine(documents, "projectFrameCut");
            }
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataRoot);
        DataPath = Path.GetFullPath(userDataRoot);
        bool usesServerLayout = managesProjects || workerUserDataRoot is not null || command == "rpc_server";
        BasicDataPath = platformDataPath;
        if (usesServerLayout)
        {
            BasicDataPath = !managesProjects && dataRoot is not null
                ? Path.GetFullPath(dataRoot) : Path.Combine(DataPath, "AppData");
            CachePath = Path.Combine(DataPath, "RenderCache");
        }
        Directory.CreateDirectory(BasicDataPath);
        Directory.CreateDirectory(CachePath);
        foreach (var folder in FoldersNeedInUserdata) Directory.CreateDirectory(Path.Combine(DataPath, folder));
        if (usesServerLayout) SettingsManager.InitializeReadOnly(BasicDataPath);
        else
        {
            var settingsPath = Path.Combine(BasicDataPath, "settings.json");
            SettingsManager.Settings = File.Exists(settingsPath)
                ? new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(settingsPath)) ?? [])
                : new();
        }
        Log($"Headless client initialized: BasicDataPath={BasicDataPath}, DataPath={DataPath}, CachePath={CachePath}.");
    }
}
