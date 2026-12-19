using projectFrameCut.Render.Contracts;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace projectFrameCut.Services;

internal static class ProjectExternalSourceSystemAuthorization
{
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbDefaultButton2 = 0x00000100;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopMost = 0x00040000;
    private const int IdYes = 6;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async ValueTask<bool> AuthorizeAsync(string projectRoot, IReadOnlyList<ProjectExternalSourceAsset> sources, CancellationToken cancellationToken)
    {
        if (sources.Count == 0) return true;
        cancellationToken.ThrowIfCancellationRequested();
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var text = BuildText(sources);
            var projectName = Clean(Path.GetFileName(Path.TrimEndingDirectorySeparator(projectRoot)), 128);
            var title = string.IsNullOrWhiteSpace(projectName)
                ? MauiProgram.AssemblyName
                : $"{MauiProgram.AssemblyName} - {projectName}";
            bool approved;
            if (OperatingSystem.IsWindows())
            {
                if (!Environment.UserInteractive)
                {
                    Logger.Log("Project external sources cannot be confirmed in a non-interactive Windows session.", "warning");
                    return false;
                }
#pragma warning disable CA1416 // already guarded
                approved = await Task.Factory.StartNew(() => ShowWindows(title, text), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
#pragma warning restore CA1416 
            }
            else if (OperatingSystem.IsLinux())
            {
                approved = await ShowLinuxAsync(title, text, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Logger.Log("Project external source confirmation is not supported on this platform; loading was denied.", "warning");
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Logger.Log($"User {(approved ? "approved" : "declined")} loading {sources.Count} project external source(s) for '{projectRoot}'.");
            return approved;
        }
        finally { Gate.Release(); }
    }

    private static string BuildText(IReadOnlyList<ProjectExternalSourceAsset> sources)
    {
        var text = new StringBuilder();
        text.AppendLine(Localized.ProjectExternalSource_LoadWarn_RemoteOrDaemon);
        text.AppendLine();
        foreach (var source in sources)
        {
            text.Append("• ").Append(Clean(source.Manifest.Name));
            var metadata = string.Join(" · ", new[] { Clean(source.Manifest.Author), Clean(source.Manifest.Version) }
                .Where(static value => value.Length > 0));
            if (metadata.Length > 0) text.Append(" · ").Append(metadata);
            text.AppendLine();
            var description = Clean(source.Manifest.Description);
            if (description.Length > 0) text.Append("  ").AppendLine(description);
            var manifestId = Clean(source.Manifest.Id);
            if (manifestId.Length > 0) text.Append("  ").AppendLine(manifestId);
        }
        text.AppendLine();
        text.Append(Localized.ProjectExternalSource_LoadWarn_RemoteOrDaemon2);
        return text.ToString();
    }

    private static string Clean(string? value, int maxLength = 512)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var chars = value.Select(static c => CharUnicodeInfo.GetUnicodeCategory(c)
            is UnicodeCategory.Control or UnicodeCategory.Format ? ' ' : c).ToArray();
        var cleaned = new string(chars).Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength] + "…";
    }

    [SupportedOSPlatform("windows")]
    private static bool ShowWindows(string title, string text)
    {
        var result = MessageBoxW(IntPtr.Zero, text, title, MbYesNo | MbIconWarning | MbDefaultButton2 | MbSetForeground | MbTopMost);
        if (result == 0)
            Logger.Log("Windows could not display the project external source confirmation dialog; loading was denied.", "warning");
        return result == IdYes;
    }

    private static async Task<bool> ShowLinuxAsync(string title, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            Logger.Log("Project external sources require an interactive desktop confirmation; loading was denied.", "warning");
            return false;
        }

        var markup = text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
        var zenity = await RunDialogAsync("zenity", ["--question", "--title", title, "--text", markup,
            "--ok-label", Localized.ProjectExternalSource_LoadSelected, "--cancel-label", Localized.ProjectExternalSource_SkipAll,
            "--width", "640"], cancellationToken).ConfigureAwait(false);
        if (zenity.HasValue) return zenity.Value;
        var kdialog = await RunDialogAsync("kdialog", ["--title", title, "--yesno", text,
            "--yes-label", Localized.ProjectExternalSource_LoadSelected, "--no-label", Localized.ProjectExternalSource_SkipAll], cancellationToken).ConfigureAwait(false);
        if (kdialog.HasValue) return kdialog.Value;
        Logger.Log("No usable system dialog program (zenity or kdialog) was found; project external sources were not loaded.", "warning");
        return false;
    }

    private static async Task<bool?> RunDialogAsync(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        Process? process;
        try
        {
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            process = Process.Start(info);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return null;
        }
        if (process is null) return null;
        using (process)
        {
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return process.ExitCode switch { 0 => true, 1 => false, _ => null };
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
