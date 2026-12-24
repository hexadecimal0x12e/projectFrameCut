using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace projectFrameCut.Render.RenderAPIBase.Resources;

/// <summary>
/// Helpers for building and reading <c>.pjfcr</c> resource packages.
/// </summary>
public static class ProjectResourcePackageIO
{
    public static byte[] BuildPackage(string kind, int payloadSchema, string name, string description,
        IReadOnlyDictionary<string, byte[]> files)
    {
        if (files.Count == 0) throw new ArgumentException("A resource package needs at least one payload file.", nameof(files));
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var now = DateTimeOffset.UtcNow;
            var manifest = new ProjectResourcePackageManifest
            {
                Kind = kind, PayloadSchema = payloadSchema, Name = name, Description = description
            };
            var resourceManifest = new ProjectResourceManifest
            {
                Id = Guid.NewGuid(), Kind = kind, PayloadSchema = payloadSchema,
                Name = name, Description = description, Origin = "package",
                CreatedAtUtc = now, ModifiedAtUtc = now
            };
            foreach (var (path, content) in files)
            {
                var normalized = NormalizePayloadPath(path);
                var file = new ProjectResourcePackageFile
                {
                    Path = normalized, Length = content.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()
                };
                manifest.Files.Add(file);
                resourceManifest.Files.Add(new()
                {
                    Path = normalized["files/".Length..], Length = file.Length, Sha256 = file.Sha256
                });
                using var entry = archive.CreateEntry(normalized, CompressionLevel.Optimal).Open();
                entry.Write(content);
            }
            using (var manifestEntry = archive.CreateEntry(ProjectResourcePackageManifest.FileName, CompressionLevel.Optimal).Open())
                JsonSerializer.Serialize(manifestEntry, manifest, ProjectResourceJson.Options);
            using (var resourceMarker = archive.CreateEntry(ProjectResourceManifest.FileName, CompressionLevel.Optimal).Open())
                JsonSerializer.Serialize(resourceMarker, resourceManifest, ProjectResourceJson.Options);
        }
        return output.ToArray();
    }

    public static ProjectResourcePackageContent ReadPackage(byte[] package)
    {
        using var input = new MemoryStream(package, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var manifestEntry = archive.GetEntry(ProjectResourcePackageManifest.FileName)
            ?? throw new InvalidDataException("The resource package has no manifest.");
        var markerEntry = archive.GetEntry(ProjectResourceManifest.FileName)
            ?? throw new InvalidDataException("The resource package has no resource.pjfc marker.");
        using (var stream = manifestEntry.Open())
        {
            var manifest = JsonSerializer.Deserialize<ProjectResourcePackageManifest>(stream, ProjectResourceJson.Options)
                ?? throw new InvalidDataException("The resource package manifest is empty.");
            if (manifest.Format != ProjectResourcePackageManifest.FormatVersion)
                throw new InvalidDataException("Unsupported resource package format.");
            if (manifest.Files is null || manifest.Files.Count == 0)
                throw new InvalidDataException("The resource package has no payload files.");
            ProjectResourceManifest marker;
            using (var markerStream = markerEntry.Open())
                marker = JsonSerializer.Deserialize<ProjectResourceManifest>(markerStream, ProjectResourceJson.Options)
                    ?? throw new InvalidDataException("The resource.pjfc marker is empty.");
            if (marker.Format != ProjectResourceManifest.FormatVersion || marker.Id == Guid.Empty
                || !string.Equals(marker.Kind, manifest.Kind, StringComparison.OrdinalIgnoreCase)
                || marker.PayloadSchema != manifest.PayloadSchema || marker.Name != manifest.Name
                || marker.Description != manifest.Description || marker.Files is null
                || marker.Files.Count != manifest.Files.Count)
                throw new InvalidDataException("The resource.pjfc marker does not match the package manifest.");
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var file in manifest.Files)
            {
                var relativePath = file.Path.StartsWith("files/", StringComparison.Ordinal)
                    ? file.Path["files/".Length..] : file.Path;
                var markerFile = marker.Files.FirstOrDefault(item => item.Path == relativePath);
                if (markerFile is null || markerFile.Length != file.Length
                    || !string.Equals(markerFile.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The resource.pjfc marker does not match: {file.Path}");
                var entry = archive.GetEntry(file.Path) ?? throw new InvalidDataException($"Missing resource file: {file.Path}");
                using var content = new MemoryStream();
                using (var source = entry.Open()) source.CopyTo(content);
                var bytes = content.ToArray();
                if (bytes.Length != file.Length || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Resource file failed validation: {file.Path}");
                // 包内路径统一带 files/ 前缀，对调用方暴露资源内的相对路径
                files[file.Path.StartsWith("files/", StringComparison.Ordinal) ? file.Path["files/".Length..] : file.Path] = bytes;
            }
            return new() { Manifest = manifest, Files = files };
        }
    }

    private static string NormalizePayloadPath(string path)
    {
        var normalized = "files/" + path.Replace('\\', '/').TrimStart('/');
        if (normalized.EndsWith('/') || normalized.Split('/').Any(part => part is "" or "." or ".."))
            throw new ArgumentException("The resource payload path is invalid.", nameof(path));
        return normalized;
    }
}
