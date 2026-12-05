using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace projectFrameCut.Services;

internal sealed class PluginPackageVerificationResult : IDisposable
{
    public required PluginMetadata Metadata { get; init; }
    public required PluginPackageManifest Manifest { get; init; }
    public required PluginTrustReport TrustReport { get; init; }
    public required byte[] AssemblyBytes { get; init; }
    public X509Certificate2? SigningCertificate { get; init; }
    public required string PluginEncryptionKey { get; init; }

    public void Dispose() => SigningCertificate?.Dispose();
}

internal sealed class PluginPublisherTrustRecord
{
    public string PublisherId { get; set; } = string.Empty;
    public string? PublisherName { get; set; }
    public string RootCertificateFingerprint { get; set; } = string.Empty;
    public DateTimeOffset TrustedAtUtc { get; set; }
}

internal sealed class DevelopmentPluginRootRecord
{
    public string Fingerprint { get; set; } = string.Empty;
    public string? Label { get; set; }
    public string CertificateDerBase64 { get; set; } = string.Empty;
}

internal static class PluginPackageSecurityService
{
    public const string ManifestFileName = "manifest.json";
    public const string ManifestSignatureFileName = "manifest.sig";
    public const string PublisherChainFileName = "publisher-chain.pem";
    public const string DisablePluginTrustSetting = "Debug_DisablePluginTrust";

    public static bool IsPluginTrustDisabled =>
#if DEBUG
        SettingsManager.Settings is not null && SettingsManager.IsBoolSettingTrue(DisablePluginTrustSetting);
#else
        false;
#endif

    private const string BuiltInRootCertificateSha256 = "C3E7349066D93C16E45C292B34B9CDD3ADB32F9067315EA0ECB43C51839EF491";
    private const string BuiltInRootResourceName = "projectFrameCut.PluginTrust.builtin-root-ca.cer";

    private const string DevelopmentRootsStorageKey = "plugin_development_roots_v1";
    private const string PublisherTrustStoragePrefix = "plugin_publisher_trust_v1_";
    private const int MaximumArchiveEntries = 4096;
    private const long MaximumExtractedPackageBytes = 2L * 1024 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static IPluginRevocationSource RevocationSource { get; set; } = EmptyPluginRevocationSource.Instance;

#if HEADLESS
    internal static HashSet<string> AndroidWorkerApprovedManifests { get; set; } = new(StringComparer.Ordinal);
    internal static string[] AndroidWorkerDevelopmentRoots { get; set; } = [];
#elif ANDROID
    internal static async Task<string[]> GetAndroidWorkerPluginApprovalsAsync(CancellationToken cancellationToken)
    {
        var approved = new List<string>();
        foreach (var item in PluginService.ReadPluginItems().Where(item => item.Enabled && !item.ShouldRemove && !item.IsMsixExtension))
        {
            try
            {
                var path = Path.Combine(MauiProgram.BasicDataPath, "Plugins", item.Id, ManifestFileName);
                if (!File.Exists(path)) continue;
                await using var file = File.OpenRead(path);
                var manifest = await JsonSerializer.DeserializeAsync<PluginPackageManifest>(file, JsonOptions, cancellationToken).ConfigureAwait(false);
                if (manifest?.PluginId == item.Id && await IsPublisherTrustedAsync(manifest.PublisherId, item.Id).ConfigureAwait(false))
                    approved.Add(PluginTrustValidator.ComputeSha256Hex(PluginTrustValidator.GetCanonicalManifestBytes(manifest)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log(ex, $"read Android worker plugin approval for '{item.Id}'");
            }
        }
        return approved.ToArray();
    }
#endif

    public static async Task<PluginPackageVerificationResult> VerifyExtractedPackageAsync(
        string pluginRoot,
        bool requirePublisherTrust,
        CancellationToken cancellationToken = default) =>
        await VerifyExtractedPackageCoreAsync(pluginRoot, requirePublisherTrust, null, cancellationToken);

    public static async Task<PluginPackageVerificationResult> VerifyExtractedProjectPackageAsync(
        string pluginRoot,
        byte[] publisherCertificateDer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publisherCertificateDer);
        return await VerifyExtractedPackageCoreAsync(pluginRoot, false, publisherCertificateDer, cancellationToken);
    }

    private static async Task<PluginPackageVerificationResult> VerifyExtractedPackageCoreAsync(
        string pluginRoot,
        bool requirePublisherTrust,
        byte[]? projectPublisherCertificateDer,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginRoot);

        var metadataPath = Path.Combine(pluginRoot, "metadata.json");
        var manifestPath = Path.Combine(pluginRoot, ManifestFileName);
        var signaturePath = Path.Combine(pluginRoot, ManifestSignatureFileName);
        var chainPath = Path.Combine(pluginRoot, PublisherChainFileName);

        RequireFile(metadataPath);

        var metadata = JsonSerializer.Deserialize<PluginMetadata>(
            await File.ReadAllTextAsync(metadataPath, cancellationToken),
            JsonOptions) ?? throw new InvalidDataException("metadata.json is invalid.");
        ValidateMetadata(metadata);
        if (projectPublisherCertificateDer is not null && metadata.BackendKind == PluginBackendKind.External)
            throw new NotSupportedException("External backend packages cannot be installed as project plugins.");

#if DEBUG
        if (IsPluginTrustDisabled)
        {
            Log($"Plugin trust validation is disabled for '{metadata.PluginID}' in this Debug build.", "warn");
            return new PluginPackageVerificationResult
            {
                Metadata = metadata,
                Manifest = new PluginPackageManifest
                {
                    FormatVersion = metadata.PackageFormatVersion,
                    PluginId = metadata.PluginID,
                    BackendKind = metadata.BackendKind,
                    PublisherId = metadata.PublisherId,
                    SigningCertificateFingerprint = metadata.SigningCertificateFingerprint,
                    PluginHash = metadata.PluginHash
                },
                TrustReport = new PluginTrustReport(PluginTrustLevel.Bypassed, metadata.PluginID,
                    metadata.PublisherId, metadata.Author, metadata.SigningCertificateFingerprint, null),
                AssemblyBytes = metadata.BackendKind == PluginBackendKind.External ? [] : FileCryptoService.DecryptToFileWithPassword(
                    metadata.PluginKey, await File.ReadAllBytesAsync(Path.Combine(pluginRoot, metadata.PluginID + ".dll.enc"), cancellationToken)),
                PluginEncryptionKey = metadata.PluginKey
            };
        }
#endif

        RequireFile(manifestPath);
        RequireFile(signaturePath);
        RequireFile(chainPath);
        var manifest = JsonSerializer.Deserialize<PluginPackageManifest>(
            await File.ReadAllTextAsync(manifestPath, cancellationToken),
            JsonOptions) ?? throw new InvalidDataException("manifest.json is invalid.");

        ValidateManifestAndMetadata(metadata, manifest);

        var packageCertificates = PluginTrustValidator.LoadCertificateChainFromPem(
            await File.ReadAllTextAsync(chainPath, cancellationToken));
        var trustedRoots = projectPublisherCertificateDer is null
            ? await LoadTrustedRootsAsync(cancellationToken)
            : new X509Certificate2Collection(X509CertificateLoader.LoadCertificate(projectPublisherCertificateDer));
        var publisherTrusted = projectPublisherCertificateDer is not null ||
            await IsPublisherTrustedAsync(manifest.PublisherId, manifest.PluginId);
#if HEADLESS
        if (!publisherTrusted && AndroidWorkerApprovedManifests.Count > 0)
            publisherTrusted = AndroidWorkerApprovedManifests.Contains(
                PluginTrustValidator.ComputeSha256Hex(PluginTrustValidator.GetCanonicalManifestBytes(manifest)));
#endif
        PluginCertificateValidationResult certificateValidation;
        try
        {
            certificateValidation = PluginTrustValidator.ValidateCertificateChain(
                manifest.PluginId,
                manifest.PublisherId,
                manifest.SigningCertificateFingerprint,
                packageCertificates,
                trustedRoots.Cast<X509Certificate2>().ToArray(),
                publisherTrusted);
        }
        finally
        {
            DisposeCertificateCollection(packageCertificates);
            DisposeCertificateCollection(trustedRoots);
        }
        using (certificateValidation)
        {

            if (certificateValidation.Report.Level == PluginTrustLevel.Invalid || certificateValidation.SigningCertificate is null)
            {
                throw new CryptographicException(certificateValidation.Report.FailureReason ?? "The plugin certificate chain is invalid.");
            }

            if (await RevocationSource.IsRevokedAsync(
                    manifest.PublisherId,
                    manifest.PluginId,
                    manifest.SigningCertificateFingerprint,
                    cancellationToken))
            {
                throw new CryptographicException("The plugin publisher, signing certificate, or plugin id has been revoked.");
            }

            if (requirePublisherTrust && !publisherTrusted)
            {
                throw new CryptographicException("The plugin certificate chain is valid, but the publisher has not been trusted by the user.");
            }

            var signature = await File.ReadAllTextAsync(signaturePath, cancellationToken);
            if (!PluginTrustValidator.VerifyManifestSignature(manifest, signature, certificateValidation.SigningCertificate))
            {
                throw new CryptographicException("The plugin manifest signature is invalid.");
            }

            var packageDigest = PluginTrustValidator.ComputeSha256Hex(
                PluginTrustValidator.GetCanonicalManifestBytes(manifest));
            if (RevocationSource is IPluginPackageRevocationSource packageRevocationSource &&
                await packageRevocationSource.IsPackageRevokedAsync(packageDigest, cancellationToken))
            {
                throw new CryptographicException("This plugin package version has been revoked.");
            }

            await ValidateManifestFilesAsync(pluginRoot, manifest, cancellationToken);

            if (metadata.BackendKind == PluginBackendKind.External)
            {
                return new PluginPackageVerificationResult
                {
                    Metadata = metadata,
                    Manifest = manifest,
                    TrustReport = certificateValidation.Report with
                    {
                        Level = publisherTrusted ? PluginTrustLevel.PublisherTrusted : PluginTrustLevel.ChainValid
                    },
                    AssemblyBytes = [],
                    PluginEncryptionKey = string.Empty,
                    SigningCertificate = X509CertificateLoader.LoadCertificate(certificateValidation.SigningCertificate.RawData)
                };
            }

            var expectedEncryptionKey = PluginTrustValidator.DerivePluginEncryptionKey(certificateValidation.SigningCertificate);
            if (!string.Equals(metadata.PluginKey, expectedEncryptionKey, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException("The plugin encryption key does not match the signing certificate public key.");
            }

            var encryptedAssemblyPath = Path.Combine(pluginRoot, metadata.PluginID + ".dll.enc");
            var assemblySignaturePath = Path.Combine(pluginRoot, metadata.PluginID + ".dll.sig");
            RequireFile(encryptedAssemblyPath);
            RequireFile(assemblySignaturePath);

            var encryptedAssembly = await File.ReadAllBytesAsync(encryptedAssemblyPath, cancellationToken);
            var assemblyBytes = FileCryptoService.DecryptToFileWithPassword(expectedEncryptionKey, encryptedAssembly);
            var assemblyHash = PluginTrustValidator.ComputeSha256Hex(assemblyBytes);
            if (!string.Equals(assemblyHash, manifest.PluginHash, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(assemblyHash, metadata.PluginHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException("The decrypted plugin assembly hash does not match the signed manifest.");
            }

            if (!VerifyAssemblySignature(
                    assemblyBytes,
                    await File.ReadAllTextAsync(assemblySignaturePath, cancellationToken),
                    certificateValidation.SigningCertificate))
            {
                throw new CryptographicException("The decrypted plugin assembly signature is invalid.");
            }

            return new PluginPackageVerificationResult
            {
                Metadata = metadata,
                Manifest = manifest,
                TrustReport = certificateValidation.Report with
                {
                    Level = publisherTrusted ? PluginTrustLevel.PublisherTrusted : PluginTrustLevel.ChainValid
                },
                AssemblyBytes = assemblyBytes,
                PluginEncryptionKey = expectedEncryptionKey,
                SigningCertificate = X509CertificateLoader.LoadCertificate(certificateValidation.SigningCertificate.RawData)
            };
        }
    }

    public static async Task TrustPublisherAsync(PluginTrustReport report, string rootCertificateFingerprint = "")
    {
#if HEADLESS
        throw new PlatformNotSupportedException("Publisher trust cannot be changed by the headless client.");
#else
        if (report.Level is not (PluginTrustLevel.ChainValid or PluginTrustLevel.PublisherTrusted))
        {
            throw new InvalidOperationException("Only a publisher with a valid certificate chain can be trusted.");
        }

        var record = new PluginPublisherTrustRecord
        {
            PublisherId = report.PublisherId,
            PublisherName = report.PublisherName,
            RootCertificateFingerprint = rootCertificateFingerprint,
            TrustedAtUtc = DateTimeOffset.UtcNow
        };
        await SecureStorage.Default.SetAsync(GetPublisherTrustStorageKey(report.PublisherId), JsonSerializer.Serialize(record));
        // Compatibility marker for the existing non-UTF8 settings page. The value is a
        // publisher fingerprint, never a PEM key. Removing it revokes this plugin binding.
        await SecureStorage.Default.SetAsync($"plugin_pem_{report.PluginId}", report.PublisherId);
#endif
    }

    public static Task ForgetPublisherAsync(string publisherId)
    {
#if HEADLESS
        throw new PlatformNotSupportedException("Publisher trust cannot be changed by the headless client.");
#else
        SecureStorage.Default.Remove(GetPublisherTrustStorageKey(publisherId));
        return Task.CompletedTask;
#endif
    }

    public static async Task<bool> IsPublisherTrustedAsync(string publisherId, string pluginId)
    {
#if HEADLESS
        return false;
#else
        if (string.IsNullOrWhiteSpace(publisherId))
        {
            return false;
        }

        var value = await SecureStorage.Default.GetAsync(GetPublisherTrustStorageKey(publisherId));
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            var record = JsonSerializer.Deserialize<PluginPublisherTrustRecord>(value, JsonOptions);
            if (!string.Equals(record?.PublisherId, publisherId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var pluginBinding = await SecureStorage.Default.GetAsync($"plugin_pem_{pluginId}");
            return string.Equals(pluginBinding, publisherId, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
#endif
    }

    public static async Task RegisterDevelopmentRootCertificateAsync(byte[] certificateDer, string? label = null)
    {
#if HEADLESS
        throw new PlatformNotSupportedException("Development trust roots cannot be changed by the headless client.");
#else
        ArgumentNullException.ThrowIfNull(certificateDer);
        using var certificate = X509CertificateLoader.LoadCertificate(certificateDer);
        if (!certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => extension.CertificateAuthority))
        {
            throw new CryptographicException("A development plugin root must be a CA certificate.");
        }

        var fingerprint = PluginTrustValidator.GetCertificateSha256Fingerprint(certificate);
        var roots = await ReadDevelopmentRootsAsync();
        roots.RemoveAll(root => string.Equals(root.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
        roots.Add(new DevelopmentPluginRootRecord
        {
            Fingerprint = fingerprint,
            Label = string.IsNullOrWhiteSpace(label) ? certificate.GetNameInfo(X509NameType.SimpleName, false) : label,
            CertificateDerBase64 = Convert.ToBase64String(certificate.RawData)
        });
        await SecureStorage.Default.SetAsync(DevelopmentRootsStorageKey, JsonSerializer.Serialize(roots));
        Log($"Registered development plugin root '{label}': {fingerprint}.");
#endif
    }

    public static async Task RemoveDevelopmentRootCertificateAsync(string fingerprint)
    {
#if HEADLESS
        throw new PlatformNotSupportedException("Development trust roots cannot be changed by the headless client.");
#else
        var roots = await ReadDevelopmentRootsAsync();
        roots.RemoveAll(root => string.Equals(root.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
        await SecureStorage.Default.SetAsync(DevelopmentRootsStorageKey, JsonSerializer.Serialize(roots));
        Log($"Removed development plugin root: {fingerprint}.");
#endif
    }

    internal static async Task<List<DevelopmentPluginRootRecord>> GetDevelopmentRootCertificatesAsync()
    {
#if !HEADLESS
        return await ReadDevelopmentRootsAsync();
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException("Custom plugin trust roots can only be managed by the GUI client.");
#endif
    }

    public static async Task ExtractPackageSafelyAsync(
        string packagePath,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destinationRoot);
        var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var packageStream = File.OpenRead(packagePath);
        using var archive = new ZipArchive(packageStream, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > MaximumArchiveEntries)
        {
            throw new InvalidDataException($"The plugin package contains more than {MaximumArchiveEntries} entries.");
        }

        long extractedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            extractedBytes = checked(extractedBytes + entry.Length);
            if (extractedBytes > MaximumExtractedPackageBytes)
            {
                throw new InvalidDataException("The uncompressed plugin package is too large.");
            }

            var relativePath = PluginTrustValidator.NormalizeManifestPath(entry.FullName);
            if (!seenEntries.Add(relativePath))
            {
                throw new InvalidDataException($"The plugin package contains a duplicate entry: {relativePath}");
            }

            var destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!destinationPath.StartsWith(destinationRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The plugin package contains an unsafe path: {entry.FullName}");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await using var input = entry.Open();
            await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await input.CopyToAsync(output, cancellationToken);
        }
    }

    private static async Task ValidateManifestFilesAsync(
        string pluginRoot,
        PluginPackageManifest manifest,
        CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, PluginManifestFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            var normalizedPath = PluginTrustValidator.NormalizeManifestPath(file.Path);
            if (!entries.TryAdd(normalizedPath, file))
            {
                throw new InvalidDataException($"The plugin manifest contains a duplicate file entry: {normalizedPath}");
            }
        }

        var requiredFiles = manifest.BackendKind == PluginBackendKind.External
            ? new[] { "metadata.json", PublisherChainFileName }
            : new[] { "metadata.json", PublisherChainFileName, manifest.PluginId + ".dll.enc", manifest.PluginId + ".dll.sig" };
        foreach (var requiredFile in requiredFiles)
        {
            if (!entries.ContainsKey(requiredFile))
            {
                throw new InvalidDataException($"The plugin manifest does not cover required file '{requiredFile}'.");
            }
        }

        var rootPath = Path.GetFullPath(pluginRoot);
        foreach (var entry in entries)
        {
            var filePath = Path.GetFullPath(Path.Combine(rootPath, entry.Key.Replace('/', Path.DirectorySeparatorChar)));
            if (!filePath.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
            {
                throw new InvalidDataException($"Manifest file '{entry.Key}' is missing or outside the plugin directory.");
            }

            await using var stream = File.OpenRead(filePath);
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
            if (!string.Equals(actualHash, entry.Value.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException($"Manifest file hash mismatch for '{entry.Key}'.");
            }
        }

        foreach (var filePath in Directory.EnumerateFiles(pluginRoot, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(pluginRoot, filePath).Replace('\\', '/');
            if (relativePath is ManifestFileName or ManifestSignatureFileName or "option.json" ||
                relativePath.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!entries.ContainsKey(relativePath))
            {
                throw new InvalidDataException($"The plugin package contains an unsigned file: {relativePath}");
            }
        }
    }

    private static void ValidateManifestAndMetadata(PluginMetadata metadata, PluginPackageManifest manifest)
    {
        if (metadata.PackageFormatVersion != manifest.FormatVersion ||
            manifest.FormatVersion is not (PluginPackageManifest.ManagedAssemblyFormatVersion or PluginPackageManifest.ExternalBackendFormatVersion))
        {
            throw new NotSupportedException("Only managed plugin package v2 and external backend package v3 are supported.");
        }

        var external = manifest.FormatVersion == PluginPackageManifest.ExternalBackendFormatVersion;
        if (metadata.BackendKind != manifest.BackendKind ||
            !string.Equals(metadata.PluginID, manifest.PluginId, StringComparison.Ordinal) ||
            !string.Equals(metadata.PublisherId, manifest.PublisherId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(metadata.SigningCertificateFingerprint, manifest.SigningCertificateFingerprint, StringComparison.OrdinalIgnoreCase) ||
            (!external && !string.Equals(metadata.PluginHash, manifest.PluginHash, StringComparison.OrdinalIgnoreCase)) ||
            !IsSha256Fingerprint(manifest.PublisherId) ||
            !IsSha256Fingerprint(manifest.SigningCertificateFingerprint) ||
            (!external && !IsSha256Fingerprint(manifest.PluginHash)))
        {
            throw new InvalidDataException("metadata.json does not match the signed plugin manifest.");
        }

        if (!external) return;
        if (!string.IsNullOrWhiteSpace(metadata.PluginHash) || !string.IsNullOrWhiteSpace(metadata.PluginKey) || !string.IsNullOrWhiteSpace(manifest.PluginHash))
            throw new InvalidDataException("An external backend package cannot declare a managed assembly hash or encryption key.");
        if (metadata.ExternalBackend!.AndroidAssembly is { } androidAssembly)
        {
            var path = PluginTrustValidator.NormalizeAndroidBackendAssemblyPath(androidAssembly);
            if (!manifest.Files.Any(file => PluginTrustValidator.NormalizeManifestPath(file.Path) == path))
                throw new InvalidDataException($"Android backend assembly '{path}' is not covered by the signed manifest.");
        }
        foreach (var launch in new[] { metadata.ExternalBackend!.Windows, metadata.ExternalBackend.MacOS, metadata.ExternalBackend.Linux }.OfType<ExternalPluginBackendLaunchOption>())
        {
            if (launch.UseShellExecute || Path.IsPathRooted(launch.EntryPoint)) continue;
            var normalized = PluginTrustValidator.NormalizeManifestPath(launch.EntryPoint);
            if (!manifest.Files.Any(x => string.Equals(PluginTrustValidator.NormalizeManifestPath(x.Path), normalized, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"External backend entry point '{launch.EntryPoint}' is not covered by the signed manifest.");
        }
    }

    internal static void ValidateMetadata(PluginMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(metadata.PluginID) || metadata.PluginID is "." or ".." ||
            metadata.PluginID != Path.GetFileName(metadata.PluginID) || metadata.PluginID.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            metadata.PluginAPIVersion != PluginService.PluginAPIVersion || !Enum.IsDefined(metadata.BackendKind) ||
            metadata.PackageFormatVersion != (metadata.BackendKind == PluginBackendKind.External
                ? PluginPackageManifest.ExternalBackendFormatVersion : PluginPackageManifest.ManagedAssemblyFormatVersion) ||
            (metadata.BackendKind == PluginBackendKind.ManagedAssembly && !Enum.IsDefined(metadata.MaximumSupportedIsolationMode)))
            throw new InvalidDataException("The plugin metadata has an invalid id, package format, isolation mode, or API version.");

        if (metadata.BackendKind != PluginBackendKind.External) return;
        if (metadata.IsAppLevelPlugin != false || metadata.ExternalBackend is null ||
            (metadata.ExternalBackend.AndroidAssembly is null &&
                new[] { metadata.ExternalBackend.Windows, metadata.ExternalBackend.MacOS, metadata.ExternalBackend.Linux }.All(x => x is null)) ||
            (metadata.ExternalBackend.Capabilities & ~ExternalPluginCapabilities.All) != 0)
            throw new InvalidDataException("The external backend metadata is invalid.");
        if (metadata.ExternalBackend.AndroidAssembly is { } androidAssembly)
            PluginTrustValidator.NormalizeAndroidBackendAssemblyPath(androidAssembly);
        foreach (var launch in new[] { metadata.ExternalBackend.Windows, metadata.ExternalBackend.MacOS, metadata.ExternalBackend.Linux }.OfType<ExternalPluginBackendLaunchOption>())
        {
            if (string.IsNullOrWhiteSpace(launch.EntryPoint))
                throw new InvalidDataException("External backend entry points cannot be empty.");
            if (!launch.UseShellExecute && !Path.IsPathRooted(launch.EntryPoint))
                PluginTrustValidator.NormalizeManifestPath(launch.EntryPoint);
        }
    }

    private static bool VerifyAssemblySignature(byte[] assemblyBytes, string signatureBase64, X509Certificate2 signingCertificate)
    {
        using var rsa = signingCertificate.GetRSAPublicKey();
        if (rsa is null)
        {
            return false;
        }

        try
        {
            return rsa.VerifyData(
                assemblyBytes,
                Convert.FromBase64String(signatureBase64.Trim()),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static async Task<X509Certificate2Collection> LoadTrustedRootsAsync(CancellationToken cancellationToken)
    {
        var roots = new X509Certificate2Collection();
        if (!string.IsNullOrWhiteSpace(BuiltInRootCertificateSha256))
        {
            await using var stream = typeof(PluginPackageSecurityService).Assembly
                .GetManifestResourceStream(BuiltInRootResourceName)
                ?? throw new CryptographicException(
                    $"The embedded plugin root CA resource '{BuiltInRootResourceName}' was not found.");
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, cancellationToken);
            var certificate = X509CertificateLoader.LoadCertificate(memory.ToArray());
            var fingerprint = PluginTrustValidator.GetCertificateSha256Fingerprint(certificate);
            if (!string.Equals(fingerprint, BuiltInRootCertificateSha256, StringComparison.OrdinalIgnoreCase))
            {
                certificate.Dispose();
                throw new CryptographicException("The embedded plugin root CA fingerprint does not match the pinned fingerprint.");
            }

            roots.Add(certificate);
        }

#if HEADLESS
        foreach (var root in AndroidWorkerDevelopmentRoots)
            roots.Add(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(root)));
#else
        foreach (var root in await ReadDevelopmentRootsAsync())
        {
            try
            {
                var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(root.CertificateDerBase64));
                if (string.Equals(
                        PluginTrustValidator.GetCertificateSha256Fingerprint(certificate),
                        root.Fingerprint,
                        StringComparison.OrdinalIgnoreCase))
                {
                    roots.Add(certificate);
                }
                else
                {
                    certificate.Dispose();
                }
            }
            catch (Exception ex) when (root.CertificateDerBase64.Length > 0)
            {
                Log(ex, $"Load development plugin root '{root.Fingerprint}'");
            }
        }
#endif
        return roots;
    }

    private static async Task<List<DevelopmentPluginRootRecord>> ReadDevelopmentRootsAsync()
    {
#if HEADLESS
        return [];
#else
        var value = await SecureStorage.Default.GetAsync(DevelopmentRootsStorageKey);
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<DevelopmentPluginRootRecord>>(value, JsonOptions) ?? [];
        }
        catch (JsonException ex)
        {
            Log(ex, "Read development plugin roots");
            return [];
        }
#endif
    }

    private static string GetPublisherTrustStorageKey(string publisherId)
    {
        var normalized = publisherId.Trim().ToLowerInvariant();
        return PublisherTrustStoragePrefix + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    private static void RequireFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("A required plugin package file is missing.", path);
        }
    }

    private static bool IsSha256Fingerprint(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length == 64 && value.All(Uri.IsHexDigit);

    private static void DisposeCertificateCollection(X509Certificate2Collection certificates)
    {
        foreach (var certificate in certificates.Cast<X509Certificate2>())
        {
            certificate.Dispose();
        }
    }
}
