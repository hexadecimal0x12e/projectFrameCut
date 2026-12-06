using System.Security.Cryptography;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class FilePayloadAssetTests
{
    [TestMethod]
    public async Task ImportAndReadAssetByPersistentPayloadId()
    {
        var root = Path.Combine(Path.GetTempPath(), "pjfc-file-payload-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var content = RandomNumberGenerator.GetBytes(300_000);
            var provider = new MemoryFilePayloadProvider("clip.bin", content);
            await using var host = new EditingServerHost(userDataRoot: root);
            EditingClient.DefaultFilePayloadProvider = provider;
            await using var client = host.ConnectGui("payload-test");

            var capability = await client.GetFilePayloadCapabilityAsync();
            Assert.IsTrue(capability.Available);
            Assert.AreEqual("payload-test", capability.ClientId);

            var picked = await client.PickFilePayloadsAsync(new FilePayloadPickRequest { AllowMultiple = false });
            Assert.AreEqual(1, picked.Files.Count);
            var descriptor = picked.Files[0];

            var importedResponse = await client.ManageAssetsAsync(new AssetLibraryRequest
            {
                Operation = AssetLibraryOperation.Import,
                Name = "clip",
                AssetType = AssetType.Other,
                FilePayloadId = descriptor.Id,
                Copy = false,
            });
            var imported = LocalDecode(importedResponse.Json);
            Assert.AreEqual(descriptor.Id, imported.FilePayloadId);
            Assert.IsTrue(FilePayloadReference.IsPath(imported.Path));
            Assert.AreEqual(FilePayloadReference.CreatePath(descriptor.Id), imported.Path);
            Assert.IsFalse(File.Exists(imported.Path));

            var info = await client.ManageAssetsAsync(new AssetLibraryRequest
            {
                Operation = AssetLibraryOperation.FileInfo,
                AssetId = imported.AssetId!,
            });
            Assert.AreEqual(content.LongLength, info.Length);
            Assert.IsFalse(string.IsNullOrWhiteSpace(info.ETag));

            var range = await client.ManageAssetsAsync(new AssetLibraryRequest
            {
                Operation = AssetLibraryOperation.ReadFile,
                AssetId = imported.AssetId!,
                ETag = info.ETag,
                Offset = 0,
                Length = 65536,
            });
            CollectionAssert.AreEqual(content[..65536], range.Content);

            var tail = await client.ManageAssetsAsync(new AssetLibraryRequest
            {
                Operation = AssetLibraryOperation.ReadFile,
                AssetId = imported.AssetId!,
                ETag = info.ETag,
                Offset = content.LongLength - 1024,
                Length = 1024,
            });
            CollectionAssert.AreEqual(content[^1024..], tail.Content);

            var listed = await client.ManageAssetsAsync(new AssetLibraryRequest { Operation = AssetLibraryOperation.List });
            StringAssert.Contains(listed.Json, descriptor.Id);
        }
        finally
        {
            EditingClient.DefaultFilePayloadProvider = null;
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static AssetItem LocalDecode(string json)
        => System.Text.Json.JsonSerializer.Deserialize<AssetItem>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            {
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
            })!;

    private sealed class MemoryFilePayloadProvider(string name, byte[] content) : IFilePayloadProvider
    {
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly DateTime _modified = DateTime.UtcNow;

        public FilePayloadCapabilityInfo Capability => new()
        {
            Available = true, ProviderName = "memory", Persistent = true, SupportsAnyFileType = true
        };

        public ValueTask<FilePayloadPickResponse> PickAsync(FilePayloadPickRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new FilePayloadPickResponse { Files = [Descriptor] });

        public ValueTask<FilePayloadImportResponse> ImportAsync(FilePayloadImportRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new FilePayloadImportResponse { Files = [Descriptor] });

        public ValueTask<FilePayloadStatResponse> StatAsync(FilePayloadStatRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Id != _id) throw new FileNotFoundException(request.Id);
            return ValueTask.FromResult(new FilePayloadStatResponse { File = Descriptor });
        }

        public ValueTask<FilePayloadReadResponse> ReadAsync(FilePayloadReadRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Id != _id) throw new FileNotFoundException(request.Id);
            int length = (int)Math.Min(request.Length, content.Length - request.Offset);
            var buffer = length <= 0 ? [] : content.AsSpan((int)request.Offset, length).ToArray();
            return ValueTask.FromResult(new FilePayloadReadResponse
            {
                Content = buffer, Length = content.Length, ETag = DescriptorETag(),
            });
        }

        public ValueTask ReleaseAsync(FilePayloadReleaseRequest request, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        private FilePayloadDescriptor Descriptor => new()
        {
            Id = _id, Name = name, Length = content.Length, Extension = Path.GetExtension(name),
            MimeType = "application/octet-stream", ModifiedAt = _modified,
        };

        private string DescriptorETag() => $"\"{content.Length:x}-{_modified.Ticks:x}\"";
    }
}
