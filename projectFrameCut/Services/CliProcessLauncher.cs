using System.Diagnostics;
using System.Reflection;
using projectFrameCut.Shared;

namespace projectFrameCut.Services;

internal static class CliProcessLauncher
{
    public static IReadOnlyList<string> GetExecutableCandidates(string? worker = null)
    {
#if HEADLESS
        if (string.IsNullOrWhiteSpace(Environment.ProcessPath)) return [];
        return Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [Assembly.GetExecutingAssembly().Location]
            : [Environment.ProcessPath];
#elif WINDOWS
        List<string> candidates = [];
        if (worker is not null && FindWorkerAppHost(worker) is { } appHost)
            candidates.Add(appHost);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "pjfc-cli.exe"));
        try
        {
            candidates.Add($"projectFrameCutCompatible_{AppInfo.PackageName}_{Assembly.GetExecutingAssembly().GetName().Version}.exe");
        }
        catch
        {
            var fallback = Environment.GetCommandLineArgs().FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(fallback))
                candidates.Add(fallback);
        }
        return candidates;

#elif MACOS
        return [Path.Combine(Foundation.NSBundle.MainBundle.BundlePath, "Contents", "MacOS", "projectFrameCut_cli")];
#elif LINUX
        return [Path.Combine(AppContext.BaseDirectory, "projectFrameCut")];
#else
        return [];
#endif
    }

#if WINDOWS
    internal static string? FindWorkerAppHost(string worker)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "workers", $"pjfc-{worker}-worker.exe");
        return File.Exists(path) ? path : null;
    }
#endif

    public static ProcessStartInfo CreateStartInfo(string executablePath, bool noConsole)
    {
        var info = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = noConsole,
            RedirectStandardError = noConsole,
            RedirectStandardOutput = noConsole,
        };
        info.Environment[ProjectCachePaths.EnvironmentKey] = ProjectCachePaths.RedirectRoot;
        if (Path.GetExtension(executablePath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var processPath = Environment.ProcessPath;
            info.FileName = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
                ? processPath! : "dotnet";
            info.ArgumentList.Add(executablePath);
        }
        return info;
    }
}
