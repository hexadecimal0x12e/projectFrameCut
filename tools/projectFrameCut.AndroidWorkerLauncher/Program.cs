using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

namespace projectFrameCut.AndroidWorkerLauncher;

internal static class Program
{
    private const string EntryAssembly = "pjfc-android-worker.dll";
    private const string Dependencies = "pjfc-android-worker.deps.json";

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is not [var entryPath, "project", "Editing" or "Rendering" or "Export"] ||
                !Path.IsPathFullyQualified(entryPath) || Path.GetFileName(entryPath) != EntryAssembly)
                throw new ArgumentException("Expected an absolute pjfc-android-worker.dll path and a project worker role.");

            var root = Path.GetDirectoryName(Path.GetFullPath(entryPath))!;
            var manifest = File.ReadAllBytes(GetPackageFile(root, "worker.manifest.json"));
            var signature = File.ReadAllBytes(GetPackageFile(root, "worker.manifest.sig"));
            using var publicKey = typeof(Program).Assembly.GetManifestResourceStream("WorkerPublicKey")
                ?? throw new InvalidOperationException("The worker signing public key is missing.");
            using var keyBytes = new MemoryStream();
            publicKey.CopyTo(keyBytes);
            using var key = RSA.Create();
            key.ImportSubjectPublicKeyInfo(keyBytes.ToArray(), out _);
            if (!key.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new InvalidDataException("The worker package signature is invalid.");

            var files = JsonSerializer.Deserialize<Dictionary<string, string>>(manifest);
            if (files is null || !files.ContainsKey(EntryAssembly) || !files.ContainsKey(Dependencies))
                throw new InvalidDataException("The signed worker manifest is incomplete.");
            var embedded = LauncherBundle.ReadMatchingAssemblies(files, EntryAssembly);
            var duplicates = new List<string>();
            foreach (var (name, digest) in files)
            {
                if (name != Dependencies && !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unexpected file in the worker manifest: {name}");
                try
                {
                    using var input = File.OpenRead(GetPackageFile(root, name));
                    VerifyHash(name, digest, SHA256.HashData(input));
                    if (embedded.ContainsKey(name)) duplicates.Add(name);
                }
                catch (FileNotFoundException) when (embedded.ContainsKey(name))
                {
                    // Another launch may have already removed this verified copy.
                }
            }

            var context = new WorkerLoadContext(root, files, embedded);
            AppContext.SetSwitch("projectFrameCut.AndroidBuiltInWorker", true);
            using var scope = context.EnterContextualReflection();
            var entry = context.LoadSignedAssembly(EntryAssembly).EntryPoint
                ?? throw new InvalidDataException("The signed worker has no managed entry point.");
            RemoveDuplicateAssemblies(root, duplicates);
            return entry.Invoke(null, entry.GetParameters().Length == 0 ? null : [args[1..]]) switch
            {
                int code => code,
                Task<int> task => await task.ConfigureAwait(false),
                Task task => await WaitAsync(task).ConfigureAwait(false),
                null => 0,
                _ => throw new InvalidDataException("Unsupported worker entry point return type."),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetBaseException());
            return 1;
        }
    }

    private static void RemoveDuplicateAssemblies(string root, List<string> duplicates)
    {
        if (duplicates.Count == 0) return;
        var package = new DirectoryInfo(root);
        var packages = package.Parent;
        if (packages?.Name != "packages" || packages.Parent?.Name != "project-workers" ||
            package.Name.Length != 64 || !package.Name.All(Uri.IsHexDigit))
            return;

        foreach (var name in duplicates)
        {
            try { File.Delete(GetPackageFile(root, name)); }
            catch (FileNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not remove the duplicate Android worker assembly {name}: {ex.Message}");
            }
        }
    }

    private static async Task<int> WaitAsync(Task task)
    {
        await task.ConfigureAwait(false);
        return 0;
    }

    private static string GetPackageFile(string root, string name)
    {
        var attributes = File.GetAttributes(root);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("Invalid worker package directory.");
        var path = root;
        foreach (var part in name.Split('/'))
        {
            if (part is "" or "." or ".." || part.IndexOfAny(['\\', ':']) >= 0 || part.Any(char.IsControl))
                throw new InvalidDataException($"Invalid worker package path: {name}");
            path = Path.Combine(path, part);
            attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Unexpected symbolic link in worker package: {name}");
        }
        if ((attributes & FileAttributes.Directory) != 0)
            throw new InvalidDataException($"Expected a worker package file: {name}");
        return path;
    }

    private static void VerifyHash(string name, string expected, byte[] hash)
    {
        if (!string.Equals(Convert.ToHexString(hash), expected, StringComparison.Ordinal))
            throw new InvalidDataException($"The worker package file failed verification: {name}");
    }

    private sealed class WorkerLoadContext(
        string root, Dictionary<string, string> files, Dictionary<string, byte[]> embedded) : AssemblyLoadContext
    {
        internal Assembly LoadSignedAssembly(string name)
        {
            if (!embedded.TryGetValue(name, out var data))
            {
                data = File.ReadAllBytes(GetPackageFile(root, name));
                VerifyHash(name, files[name], SHA256.HashData(data));
            }
            using var input = new MemoryStream(data, writable: false);
            return LoadFromStream(input);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var name = assemblyName.Name + ".dll";
            if (!string.IsNullOrEmpty(assemblyName.CultureName))
                name = assemblyName.CultureName + "/" + name;
            // The default context supplies the framework embedded in the launcher.
            return files.ContainsKey(name) ? LoadSignedAssembly(name) : null;
        }
    }
}
