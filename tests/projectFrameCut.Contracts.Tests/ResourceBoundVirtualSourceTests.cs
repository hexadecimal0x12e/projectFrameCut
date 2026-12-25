using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Editing;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class ResourceBoundVirtualSourceTests
{
    private const string TestKind = "test.resourceBoundVirtualSource";

    [TestMethod]
    public void Interfaces_InheritFromVirtualSourcesAndResourceBinding()
    {
        Assert.IsTrue(typeof(IVirtualVideoSource).IsAssignableFrom(typeof(IResourceBoundVirtualVideoSource)));
        Assert.IsTrue(typeof(IResourceBoundVirtualSource).IsAssignableFrom(typeof(IResourceBoundVirtualVideoSource)));
        Assert.IsTrue(typeof(IVirtualAudioSource).IsAssignableFrom(typeof(IResourceBoundVirtualAudioSource)));
        Assert.IsTrue(typeof(IResourceBoundVirtualSource).IsAssignableFrom(typeof(IResourceBoundVirtualAudioSource)));
    }

    [TestMethod]
    public void ProjectResourceBinding_TryParse_SupportsDirectJsonElementAndString()
    {
        var id = Guid.NewGuid();
        var original = new ProjectResourceBinding
        {
            Scope = "project",
            ResourceId = id,
            Kind = TestKind,
            Name = "Sample",
            ContentHash = "abc123"
        };

        Assert.IsTrue(ProjectResourceBinding.TryParse(original, out var fromDirect));
        Assert.AreSame(original, fromDirect);

        var json = JsonSerializer.Serialize(original, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var document = JsonDocument.Parse(json);
        Assert.IsTrue(ProjectResourceBinding.TryParse(document.RootElement, out var fromElement));
        Assert.AreEqual("project", fromElement.Scope);
        Assert.AreEqual(id, fromElement.ResourceId);
        Assert.AreEqual(TestKind, fromElement.Kind);
        Assert.AreEqual("Sample", fromElement.Name);
        Assert.AreEqual("abc123", fromElement.ContentHash);

        Assert.IsTrue(ProjectResourceBinding.TryParse(json, out var fromString));
        Assert.AreEqual(id, fromString.ResourceId);

        var emptyId = new ProjectResourceBinding { Scope = "global", ResourceId = Guid.Empty };
        Assert.IsFalse(ProjectResourceBinding.TryParse(emptyId, out _));
        Assert.IsFalse(ProjectResourceBinding.TryParse("not-json", out _));
        Assert.IsFalse(ProjectResourceBinding.TryParse(null, out _));
    }

    [TestMethod]
    public void VirtualSourceVideoClip_ReInit_ResolvesBoundResourceDirectlyAndFromExtraData()
    {
        var resourceId = Guid.NewGuid();
        var payload = Encoding.UTF8.GetBytes("200");
        var package = ProjectResourcePackageIO.BuildPackage(
            TestKind, 1, "Red200", "test",
            new Dictionary<string, byte[]> { ["value.txt"] = payload });
        var fakeClient = new FakeResourceClient(new() { [( "project", resourceId )] = package });
        var binding = new ProjectResourceBinding
        {
            Scope = "project",
            ResourceId = resourceId,
            Kind = TestKind,
            Name = "Red200"
        };

        using var scope = ProjectResourceSourceRuntime.Use(fakeClient);

        // Direct BoundResource property
        var directSource = new TestVideoSource();
        using var directClip = new VirtualSourceVideoClip
        {
            Id = Guid.NewGuid(),
            Name = "Direct",
            Duration = 5,
            TargetWidth = 2,
            TargetHeight = 2,
            VirtualSource = directSource,
            BoundResource = binding
        };
        ((IClip)directClip).ReInit(IPicture.PicturePixelMode.BytePicture);
        Assert.IsNotNull(directSource.ResourcePackage);
        Assert.AreEqual("200", directSource.LoadedValue);
        using var directFrame = directClip.GetUnrotatedFrame(0, 2, 2, IPicture.PicturePixelMode.BytePicture);
        Assert.AreEqual((byte)200, ((Picture8bpp)directFrame).r[0]);

        // Via ExtraData["BoundResource"] as JsonElement
        var jsonElement = JsonSerializer.SerializeToElement(binding);
        var extraSource = new TestVideoSource();
        using var extraClip = new VirtualSourceVideoClip
        {
            Id = Guid.NewGuid(),
            Name = "Extra",
            Duration = 5,
            TargetWidth = 2,
            TargetHeight = 2,
            VirtualSource = extraSource,
            ExtraData = new() { [VirtualSourceVideoClip.BoundResourceKey] = jsonElement }
        };
        ((IClip)extraClip).ReInit(IPicture.PicturePixelMode.BytePicture);
        Assert.IsNotNull(extraSource.ResourcePackage);
        Assert.AreEqual("200", extraSource.LoadedValue);
        using var extraFrame = extraClip.GetUnrotatedFrame(0, 2, 2, IPicture.PicturePixelMode.BytePicture);
        Assert.AreEqual((byte)200, ((Picture8bpp)extraFrame).r[0]);
    }

    [TestMethod]
    public void VirtualSourceAudioClip_WriteMetadataAndSoundTrackReInit_ResolvesBoundResource()
    {
        var resourceId = Guid.NewGuid();
        var package = ProjectResourcePackageIO.BuildPackage(
            TestKind, 1, "Tone05", "test",
            new Dictionary<string, byte[]> { ["amp.txt"] = Encoding.UTF8.GetBytes("0.5") });
        var fakeClient = new FakeResourceClient(new() { [("global", resourceId)] = package });
        var binding = new ProjectResourceBinding
        {
            Scope = "global",
            ResourceId = resourceId,
            Kind = TestKind,
            Name = "Tone05"
        };

        var audioSource = new TestAudioSource();
        using var clip = new VirtualSourceAudioClip
        {
            Id = Guid.NewGuid(),
            Name = "AudioBound",
            Duration = 10,
            VirtualSamplePerSecond = 48000,
            VirtualChannelCount = 1,
            VirtualSource = audioSource,
            BoundResource = binding,
            ExtraData = new()
        };

        var metadata = new Dictionary<string, object>();
        VirtualSourceAudioClip.WriteMetadata(metadata, clip);
        Assert.IsTrue(metadata.TryGetValue(VirtualSourceAudioClip.BoundResourceKey, out var written));
        Assert.AreSame(binding, written);

        using var scope = ProjectResourceSourceRuntime.Use(fakeClient);
        var track = new NormalSoundTrack
        {
            Id = clip.Id.ToString(),
            Name = clip.Name,
            Duration = clip.Duration,
            VirtualSource = audioSource,
            ExtraData = metadata
        };
        track.ReInit();
        Assert.IsNotNull(audioSource.ResourcePackage);
        var samples = track.GetAudioSamplesRelatedToStartPointOfSource(0, 4);
        Assert.IsInstanceOfType<FloatAudioSamples>(samples);
        var floatSamples = (FloatAudioSamples)samples;
        Assert.AreEqual(0.5f, floatSamples.Channels[0][0], 0.0001f);
        track.Dispose();
    }

    [TestMethod]
    public void VirtualSourceVideoClip_ReInit_MismatchedKindThrows()
    {
        var binding = new ProjectResourceBinding
        {
            Scope = "global",
            ResourceId = Guid.NewGuid(),
            Kind = "other.kind",
            Name = "WrongKind"
        };
        using var clip = new VirtualSourceVideoClip
        {
            Id = Guid.NewGuid(),
            Name = "Mismatch",
            Duration = 5,
            TargetWidth = 2,
            TargetHeight = 2,
            VirtualSource = new TestVideoSource(),
            BoundResource = binding
        };

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            ((IClip)clip).ReInit(IPicture.PicturePixelMode.BytePicture));
    }

    [TestMethod]
    public async Task EditingRenderEndpoint_AllowsReadPackageAndRejectsMutate()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pjfc-resource-readonly-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            await using var host = new EditingServerHost(userDataRoot: tempRoot);
            await using var gui = host.ConnectGui();
            await using var render = host.ConnectRender();
            var guiResources = new ProjectResourceClient(gui);
            var renderResources = new ProjectResourceClient(render);

            var packageBytes = ProjectResourcePackageIO.BuildPackage(
                TestKind, 1, "ReadOnlyTest", "desc",
                new Dictionary<string, byte[]> { ["value.txt"] = Encoding.UTF8.GetBytes("ok") });
            var uploaded = await guiResources.UploadAsync(new ProjectResourceUpload
            {
                Scope = "global",
                Kind = TestKind,
                Name = "ReadOnlyTest",
                Description = "desc"
            }, packageBytes);

            var binding = ProjectResourceBinding.FromRecord("global", uploaded);
            using (ProjectResourceSourceRuntime.Use(renderResources))
            {
                var loaded = ProjectResourceSourceRuntime.LoadPackage(binding);
                Assert.AreEqual("ok", Encoding.UTF8.GetString(loaded.Files["value.txt"]));
            }

            var ex = await Assert.ThrowsExactlyAsync<RenderRpcException>(() =>
                renderResources.MutateAsync("global", new ProjectResourceMutation
                {
                    Action = "renameResource",
                    Id = uploaded.Id,
                    Name = "ShouldFail"
                }));
            Assert.AreEqual(RenderErrorCode.Unsupported, ex.Error.Code);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class TestVideoSource : IResourceBoundVirtualVideoSource
    {
        private byte _red;
        private int _width = 2;
        private int _height = 2;

        public string ResourceKind => TestKind;
        public ProjectResourceBinding? BoundResource { get; set; }
        public ProjectResourcePackageContent? ResourcePackage { get; set; }
        public string LoadedValue { get; private set; } = "";

        public bool IsDeterministic => true;
        public string TypeName => nameof(TestVideoSource);
        public string FromPlugin => "test.plugin";

        public void Init(int width, int height, int fps, uint targetDuration, IPicture.PicturePixelMode targetPPB)
        {
            _width = width;
            _height = height;
            if (ResourcePackage?.Files.TryGetValue("value.txt", out var bytes) == true)
            {
                LoadedValue = Encoding.UTF8.GetString(bytes);
                _red = byte.Parse(LoadedValue);
            }
        }

        public IPicture Generate(uint index, bool hasAlpha) =>
            Picture8bpp.GenerateSolidColor(_width, _height, _red, 0, 0, Half.One);

        public void Dispose() { }
    }

    private sealed class TestAudioSource : IResourceBoundVirtualAudioSource
    {
        private float _amplitude;
        private int _sampleRate = 48000;
        private int _channels = 1;

        public string ResourceKind => TestKind;
        public ProjectResourceBinding? BoundResource { get; set; }
        public ProjectResourcePackageContent? ResourcePackage { get; set; }

        public bool IsDeterministic => true;
        public string TypeName => nameof(TestAudioSource);
        public string FromPlugin => "test.plugin";

        public void Init(int samplePerSecond, int channelCount, uint targetDuration)
        {
            _sampleRate = samplePerSecond;
            _channels = channelCount;
            if (ResourcePackage?.Files.TryGetValue("amp.txt", out var bytes) == true)
                _amplitude = float.Parse(Encoding.UTF8.GetString(bytes), System.Globalization.CultureInfo.InvariantCulture);
        }

        public IAudioSamples Generate(uint startIndex, int sampleCount)
        {
            var channels = Enumerable.Range(0, _channels).Select(_ =>
            {
                var buffer = new float[sampleCount];
                Array.Fill(buffer, _amplitude);
                return buffer;
            }).ToArray();
            return new FloatAudioSamples { Channels = channels, SampleCount = sampleCount, SamplePerSecond = _sampleRate };
        }

        public void Dispose() { }
    }

    private sealed class FakeResourceClient(Dictionary<(string Scope, Guid Id), byte[]> packages) : IProjectResourceClient
    {
        public Task<List<ProjectResourceLibraryInfo>> ListLibrariesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProjectResourcePage> QueryAsync(ProjectResourceQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProjectResourceRecord> GetAsync(string scope, Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProjectResourceLibraryInfo> MutateAsync(string scope, ProjectResourceMutation mutation, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProjectResourceScanResult> ScanAsync(string scope, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProjectResourceScanResult> RegisterDirectoryAsync(string scope, string path, string mode = "copy", bool recursive = true, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProjectResourceRecord> UploadAsync(ProjectResourceUpload upload, byte[] package, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]> DownloadPackageAsync(string scope, Guid id, string contentHash = "", CancellationToken ct = default) =>
            Task.FromResult(packages[(scope, id)]);
        public Task<byte[]?> GetPreviewAsync(string scope, Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetPreviewAsync(string scope, Guid id, byte[] png, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
