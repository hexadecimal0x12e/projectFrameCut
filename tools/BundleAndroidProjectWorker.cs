#:property TargetFramework=net11.0

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args is not [var publishDirectory, var outputDirectory, var workerArchivePath, var privateKeyPath, var publicKeyPath])
    throw new ArgumentException("Expected the worker publish directory, launcher output directory, worker archive path, and RSA private and public PEM paths.");

using var signingKey = RSA.Create();
signingKey.ImportFromPem(File.ReadAllText(privateKeyPath));
using var pinnedKey = RSA.Create();
pinnedKey.ImportFromPem(File.ReadAllText(publicKeyPath));
var publicKey = pinnedKey.ExportSubjectPublicKeyInfo();
if (pinnedKey.KeySize < 2048 || !publicKey.AsSpan().SequenceEqual(signingKey.ExportSubjectPublicKeyInfo()))
    throw new InvalidDataException("The worker signing key must match the configured RSA public key and be at least 2048 bits.");

const string depsName = "pjfc-android-worker.deps.json";
using var deps = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(publishDirectory, depsName)));
var targets = deps.RootElement.GetProperty("targets")
    .GetProperty(deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString()!);
var libraries = deps.RootElement.GetProperty("libraries");
var filesToSign = new SortedSet<string>(StringComparer.Ordinal) { depsName };
foreach (var library in targets.EnumerateObject())
{
    if (libraries.GetProperty(library.Name).GetProperty("type").GetString() == "runtimepack") continue;
    if (library.Value.TryGetProperty("runtime", out var runtime))
        foreach (var asset in runtime.EnumerateObject())
            if (asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                filesToSign.Add(Path.GetFileName(asset.Name));
    if (library.Value.TryGetProperty("resources", out var resources))
        foreach (var asset in resources.EnumerateObject())
            filesToSign.Add(asset.Value.GetProperty("locale").GetString() + "/" + Path.GetFileName(asset.Name));
}
if (!filesToSign.Contains("pjfc-android-worker.dll"))
    throw new InvalidDataException("The worker dependencies do not declare pjfc-android-worker.dll.");

Directory.CreateDirectory(outputDirectory);
const string apkLibrariesName = "apk-native-libraries.txt";
var apkLibraries = File.ReadLines(Path.Combine(publishDirectory, apkLibrariesName)).ToHashSet(StringComparer.Ordinal);
using (var archive = new ZipArchive(File.Create(workerArchivePath), ZipArchiveMode.Create))
{
    using var manifestStream = new MemoryStream();
    using var manifestWriter = new Utf8JsonWriter(manifestStream);
    manifestWriter.WriteStartObject();
    foreach (var relative in filesToSign)
    {
        var data = File.ReadAllBytes(Path.Combine(publishDirectory, relative));
        manifestWriter.WriteString(relative, Convert.ToHexString(SHA256.HashData(data)));
        WriteEntry(archive, relative, data);
    }
    manifestWriter.WriteEndObject();
    manifestWriter.Flush();
    var manifest = manifestStream.ToArray();
    WriteEntry(archive, "worker.manifest.json", manifest);
    WriteEntry(archive, "worker.manifest.sig", signingKey.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));

    foreach (var path in Directory.EnumerateFiles(publishDirectory, "*", SearchOption.AllDirectories))
    {
        var relative = Path.GetRelativePath(publishDirectory, path).Replace(Path.DirectorySeparatorChar, '/');
        if (relative is not (apkLibrariesName or "worker.manifest.json" or "worker.manifest.sig") &&
            !filesToSign.Contains(relative) && !apkLibraries.Contains(relative))
            archive.CreateEntryFromFile(path, relative);
    }
    WriteEntry(archive, apkLibrariesName, Encoding.UTF8.GetBytes(string.Join("\n", apkLibraries) + "\n"));
}
File.WriteAllBytes(Path.Combine(outputDirectory, "public-key.der"), publicKey);
WriteChecksum(workerArchivePath);

static void WriteEntry(ZipArchive archive, string name, byte[] data)
{
    using var stream = archive.CreateEntry(name).Open();
    stream.Write(data);
}

static void WriteChecksum(string path)
{
    using var input = File.OpenRead(path);
    File.WriteAllText(path + ".sha256", Convert.ToHexString(SHA256.HashData(input)));
}
