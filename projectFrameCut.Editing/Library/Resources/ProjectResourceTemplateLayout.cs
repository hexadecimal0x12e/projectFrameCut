using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.Editing;

/// <summary>
/// Helpers for the extracted template payload layout: a resource folder keeps the unpacked
/// <c>.pjfcTemplate</c> content under <c>template.pjfct/</c> and rebuilds the archive on demand.
/// </summary>
internal static class ProjectResourceTemplateLayout
{
    internal const string ListingFileName = ProjectResourceKinds.TemplateListing;
    internal const string ArchiveFileName = ProjectResourceKinds.TemplatePayload;
    internal const string BackupDirectoryName = "existing_extracted_payload";

    /// <summary>True when a stored archive still has to be unpacked or the declaration is missing.</summary>
    internal static bool NeedsNormalize(string directory, ProjectResourceManifest manifest)
        => File.Exists(Path.Combine(directory, ArchiveFileName))
           || (manifest.Archives.Count == 0
               && (manifest.Files.Any(file => file.Path == ArchiveFileName)
                   || Directory.Exists(Path.Combine(directory, ProjectResourceKinds.TemplateArchiveDirectory))));

    /// <summary>Unpacks a stored archive (if any) and rebuilds the file list plus archive declaration.</summary>
    internal static ProjectResourceManifest Normalize(string directory, ProjectResourceManifest manifest)
    {
        var archivePath = Path.Combine(directory, ArchiveFileName);
        var archiveDirectory = Path.Combine(directory, ProjectResourceKinds.TemplateArchiveDirectory);
        if (File.Exists(archivePath))
        {
            // Extract next to the archive first: the archive file and its extracted folder share a name.
            var staging = Path.Combine(directory, ".extract-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                ZipFile.ExtractToDirectory(archivePath, staging, overwriteFiles: true);
                ReplaceExtractedData(directory, staging);
                if (File.Exists(archivePath)) File.Delete(archivePath);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
        }
        if (!Directory.Exists(archiveDirectory)) return manifest;
        manifest.Files = CollectPayloadFiles(directory);
        manifest.Archives = [new() { Path = ArchiveFileName, Directory = ProjectResourceKinds.TemplateArchiveDirectory }];
        return manifest;
    }

    /// <summary>
    /// Moves a freshly extracted payload into place. An existing extracted payload folder is not
    /// overwritten: it is moved to <c>&lt;大类目录&gt;/existing_extracted_payload/</c> as a backup.
    /// </summary>
    internal static void ReplaceExtractedData(string resourceDirectory, string stagedDirectory)
    {
        var target = Path.Combine(resourceDirectory, ProjectResourceKinds.TemplateArchiveDirectory);
        if (File.Exists(target)) File.Delete(target);
        if (Directory.Exists(target)) BackupExtractedData(resourceDirectory, target);
        Directory.Move(stagedDirectory, target);
    }

    private static void BackupExtractedData(string resourceDirectory, string extractedDirectory)
    {
        var categoryDirectory = Path.GetDirectoryName(resourceDirectory);
        if (string.IsNullOrEmpty(categoryDirectory)) categoryDirectory = resourceDirectory;
        var backupRoot = Path.Combine(categoryDirectory, BackupDirectoryName);
        Directory.CreateDirectory(backupRoot);
        var name = Path.GetFileName(resourceDirectory);
        var target = Path.Combine(backupRoot, name);
        for (int suffix = 2; Directory.Exists(target) || File.Exists(target); suffix++)
            target = Path.Combine(backupRoot, $"{name}-{suffix}");
        Directory.Move(extractedDirectory, target);
    }

    /// <summary>Every payload file of a resource folder, relative and slash separated.</summary>
    internal static List<ProjectResourcePackageFile> CollectPayloadFiles(string directory)
    {
        var root = Path.GetFullPath(directory);
        var files = new List<ProjectResourcePackageFile>();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            if (name == ProjectResourceManifest.FileName || name == "preview.png" || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = File.OpenRead(file);
            files.Add(new()
            {
                Path = Path.GetRelativePath(root, file).Replace('\\', '/'),
                Length = stream.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()
            });
        }
        return files;
    }

    internal static byte[] BuildArchiveBytes(string directory)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                var entryName = Path.GetRelativePath(directory, file).Replace('\\', '/');
                var entry = archive.CreateEntry(entryName, CompressionLevel.SmallestSize);
                entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var target = entry.Open();
                using var source = File.OpenRead(file);
                source.CopyTo(target);
            }
        }
        return output.ToArray();
    }

    internal static bool IsInsideArchiveDirectory(string path) => path.StartsWith(
        ProjectResourceKinds.TemplateArchiveDirectory + "/", StringComparison.OrdinalIgnoreCase);

    internal static async Task WriteManifestAsync(string directory, ProjectResourceManifest manifest, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, ProjectResourceManifest.FileName);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(manifest, ProjectResourceJson.Options), ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    internal static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }
}
