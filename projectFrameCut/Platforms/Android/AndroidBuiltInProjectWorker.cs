using projectFrameCut.Render.PluginIsolation;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace projectFrameCut.Platforms.Android;

internal static class AndroidBuiltInProjectWorker
{
    internal const string LauncherFileName = "libpjfc_worker.so";
    private static readonly SemaphoreSlim Deployment = new(1, 1);
    private static bool _cleanedPackages;

    internal static string FilesPath => global::Android.App.Application.Context.FilesDir?.AbsolutePath
        ?? throw new IOException("The Android private files directory is unavailable.");

    internal static async Task<string> ResolveEntryAsync(CancellationToken cancellationToken)
    {
        var abi = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64-v8a",
            Architecture.X64 => "x86_64",
            _ => throw new PlatformNotSupportedException("The built-in project worker requires arm64 or x64."),
        };
        var assets = global::Android.App.Application.Context.Assets
            ?? throw new IOException("The Android worker assets are unavailable.");
        var asset = $"pjfc-workers/{abi}.zip";
        using var checksum = new StreamReader(assets.Open(asset + ".sha256"));
        var hash = (await checksum.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).Trim();
        if (!AndroidWorkerProtocol.IsHash(hash)) throw new InvalidDataException("Invalid APK project worker package hash.");

        var packages = Path.Combine(FilesPath, "project-workers", "packages");
        var destination = Path.Combine(packages, hash);
        var entry = Path.Combine(destination, "pjfc-android-worker.dll");
        await Deployment.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(packages);
            if (!_cleanedPackages)
            {
                foreach (var package in Directory.EnumerateDirectories(packages))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!AndroidWorkerProtocol.IsHash(Path.GetFileName(package))) continue;
                    try
                    {
                        if ((File.GetAttributes(package) & FileAttributes.ReparsePoint) == 0)
                            RemoveRuntimeFiles(package);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log(ex, "clean up built-in Android worker runtime files");
                    }
                }
                _cleanedPackages = true;
            }
            if (File.Exists(entry)) return entry;
            var stage = Path.Combine(packages, Guid.NewGuid().ToString("N"));
            var zip = stage + ".zip";
            try
            {
                await using var archive = File.Open(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                using (var source = assets.Open(asset))
                    await source.CopyToAsync(archive, cancellationToken).ConfigureAwait(false);
                archive.Position = 0;
                if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(archive, cancellationToken).ConfigureAwait(false)),
                    hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The APK project worker package did not match its hash.");
                archive.Position = 0;
                await ExtractWorkerAssembliesAsync(archive, stage, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                try { Directory.Move(stage, destination); }
                catch (IOException) when (File.Exists(entry)) { }
                return entry;
            }
            finally
            {
                AndroidPluginWorkerHost.DeleteSessionDirectory(stage);
                File.Delete(zip);
            }
        }
        finally { Deployment.Release(); }
    }

    private static async Task ExtractWorkerAssembliesAsync(Stream archive, string stage, CancellationToken cancellationToken)
    {
        const string manifestName = "worker.manifest.json";
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        var manifest = zip.GetEntry(manifestName) ?? throw new InvalidDataException("Missing APK worker manifest.");
        Dictionary<string, string>? files;
        using (var manifestStream = manifest.Open())
            files = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(manifestStream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        if (files is null || !files.ContainsKey("pjfc-android-worker.dll") || !files.ContainsKey("pjfc-android-worker.deps.json"))
            throw new InvalidDataException("Incomplete APK worker manifest.");

        foreach (var name in files.Keys.Append(manifestName).Append("worker.manifest.sig"))
        {
            if (name.Split('/').Any(part => part is "" or "." or ".." ||
                part.IndexOfAny(['\\', ':']) >= 0 || part.Any(char.IsControl)))
                throw new InvalidDataException($"Invalid APK worker file path: {name}");

            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Missing APK worker file: {name}");
            var destination = Path.Combine(stage, name);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            await using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void RemoveRuntimeFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (Path.GetExtension(path) is ".so" or ".a" || Path.GetFileName(path) is "pjfc-android-worker" or "createdump")
                File.Delete(path);
        }
    }

    internal static global::Java.Lang.Process Start(string entry, string session, string logPath, AndroidWorkerRole role)
    {
        var app = global::Android.App.Application.Context;
        var directory = app.ApplicationInfo?.NativeLibraryDir ?? throw new IOException("The Android native library directory is unavailable.");
        var executable = Path.Combine(directory, LauncherFileName);
        if (!File.Exists(executable)) throw new FileNotFoundException("The built-in Android worker launcher is missing.", executable);

        // Bionic .NET probes for the versioned OpenSSL SONAME. The link points to the APK-installed library.
        var openssl = Path.Combine(session, "openssl");
        Directory.CreateDirectory(openssl);
        File.CreateSymbolicLink(Path.Combine(openssl, "libssl.so.3"), Path.Combine(directory, "libssl.so"));
        using var builder = new global::Java.Lang.ProcessBuilder(executable, entry, "project", role.ToString());
        using var workingDirectory = new global::Java.IO.File(session);
        using var log = new global::Java.IO.File(logPath);
        builder.Directory(workingDirectory);
        builder.RedirectErrorStream(true);
        builder.RedirectOutput(log);
        var environment = builder.Environment() ?? throw new IOException("The Android worker process environment is unavailable.");
        environment["LD_LIBRARY_PATH"] = $"{openssl}:{directory}";
        environment["TMPDIR"] = session;
        environment["DOTNET_OPENSSL_VERSION_OVERRIDE"] = "3";
        environment["DOTNET_EnableDiagnostics"] = "0";
        return builder.Start() ?? throw new IOException("The built-in Android worker could not start.");
    }
}
