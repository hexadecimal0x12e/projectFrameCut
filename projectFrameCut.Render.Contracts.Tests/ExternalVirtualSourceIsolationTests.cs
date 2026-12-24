using System.Text;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
[DoNotParallelize]
public sealed class ExternalVirtualSourceIsolationTests
{
    private const string TestPluginId = "test.external-virtual-source";
    private const string TestKind = "test.external-virtual-source.ThreeJSContent";
    private const string TestSourceType = "TestResourceBoundVirtualVideoSource";

    [TestMethod]
    public void ExternalPluginCapabilities_IncludesResourceKindsAndVirtualVideoSources()
    {
        Assert.IsTrue(ExternalPluginCapabilities.All.HasFlag(ExternalPluginCapabilities.ResourceKinds));
        Assert.IsTrue(ExternalPluginCapabilities.All.HasFlag(ExternalPluginCapabilities.VirtualVideoSources));
        Assert.IsTrue(ExternalPluginCapabilities.All.HasFlag(ExternalPluginCapabilities.VirtualAudioSources));
    }

    [TestMethod]
    [DataRow(IsolationPayloadKind.Inline)]
    [DataRow(IsolationPayloadKind.LocalFile)]
    [DataRow(IsolationPayloadKind.SharedMemory)]
    public async Task ResourceKindsAndResourceBoundVirtualVideoSource_CrossIsolationBoundary(IsolationPayloadKind payloadKind)
    {
        using var files = new ProjectExternalSourceTests.SourceFiles();
        using var lifetime = new CancellationTokenSource();
        var root = files.Directory("session");

        await using var payloads = new SessionPayloadExchange(root);
        await using var resources = new SessionResourceBroker(root);
        var plugin = new TestPlugin();
        await using var communication = new NamedPipePluginCommunicationService(plugin.PluginID, lifetime.Token);
        using var worker = new PluginIsolationWorkerService(
            "secret",
            Environment.ProcessId,
            root,
            plugin.PluginID,
            root,
            "",
            payloads,
            resources,
            communication,
            lifetime,
            _ => plugin);

        await using var control = new DirectIsolationControlChannel(worker);
        var negotiated = await control.SendAsync(new()
        {
            Operation = RenderOperation.IsolationNegotiate,
            Payload = RenderRpcSerializer.Serialize(new IsolationNegotiateRequest
            {
                AuthenticationToken = "secret",
                HostProcessId = Environment.ProcessId,
                PreferredPayloadKind = payloadKind,
            }),
        });
        Assert.IsNull(negotiated.Error);

        await using var session = new PluginIsolationSession(
            plugin.PluginID,
            control,
            payloads,
            resources,
            RenderRpcSerializer.Deserialize<IsolationChannelCapabilities>(negotiated.Payload),
            new() { PayloadMode = payloadKind },
            _ => ValueTask.CompletedTask);

        var client = new PluginIsolationClient(session);
        await client.LoadAsync("en-US", new());

        var kinds = client.CreateResourceKinds();
        Assert.AreEqual(1, kinds.Count);
        Assert.AreEqual(TestKind, kinds[0].Kind);
        Assert.AreEqual("ThreeJSContent", kinds[0].DisplayName);
        Assert.AreEqual("scene.js", kinds[0].CanonicalPayloadPath);
        CollectionAssert.AreEqual(new[] { ".js", ".mjs" }, kinds[0].ImportExtensions!.ToArray());

        var sources = client.CreateVirtualVideoSources();
        Assert.IsTrue(sources.TryGetValue(TestSourceType, out var factory));

        using var source = factory();
        Assert.IsInstanceOfType<IResourceBoundVirtualVideoSource>(source);
        var bound = (IResourceBoundVirtualVideoSource)source;
        Assert.AreEqual(TestKind, bound.ResourceKind);
        Assert.IsTrue(bound.ArgumentFields.ContainsKey("Seed"));

        var resourceId = Guid.NewGuid();
        bound.BoundResource = new ProjectResourceBinding
        {
            Scope = "project",
            ResourceId = resourceId,
            Kind = TestKind,
            Name = "ColorScene",
            ContentHash = "hash123",
        };
        var packageBytes = ProjectResourcePackageIO.BuildPackage(
            TestKind,
            1,
            "ColorScene",
            "test",
            new Dictionary<string, byte[]> { ["scene.js"] = Encoding.UTF8.GetBytes("180") });
        bound.ResourcePackage = ProjectResourcePackageIO.ReadPackage(packageBytes);

        bound.Init(4, 4, 30, 10, IPicture.PicturePixelMode.Float16Picture, new Dictionary<string, object> { ["Seed"] = 12 });
        using var frame = bound.Generate(3, hasAlpha: true, new Dictionary<string, object> { ["Seed"] = 12 });
        Assert.AreEqual(4, frame.Width);
        Assert.AreEqual(4, frame.Height);
        var fp16 = (PictureFP16)frame;
        Assert.AreEqual(195f / 255f, (float)fp16.r[0], 0.01f); // 180 + 12 (seed) + 3 (frameIndex)
    }

    [TestMethod]
    public async Task VirtualSourceVideoClip_ReInit_WorksWithRemoteVirtualVideoSourceArguments()
    {
        using var files = new ProjectExternalSourceTests.SourceFiles();
        using var lifetime = new CancellationTokenSource();
        var root = files.Directory("session");

        await using var payloads = new SessionPayloadExchange(root);
        await using var resources = new SessionResourceBroker(root);
        var plugin = new TestPlugin();
        await using var communication = new NamedPipePluginCommunicationService(plugin.PluginID, lifetime.Token);
        using var worker = new PluginIsolationWorkerService(
            "secret",
            Environment.ProcessId,
            root,
            plugin.PluginID,
            root,
            "",
            payloads,
            resources,
            communication,
            lifetime,
            _ => plugin);

        await using var control = new DirectIsolationControlChannel(worker);
        var negotiated = await control.SendAsync(new()
        {
            Operation = RenderOperation.IsolationNegotiate,
            Payload = RenderRpcSerializer.Serialize(new IsolationNegotiateRequest
            {
                AuthenticationToken = "secret",
                HostProcessId = Environment.ProcessId,
                PreferredPayloadKind = IsolationPayloadKind.Inline,
            }),
        });
        Assert.IsNull(negotiated.Error);

        await using var session = new PluginIsolationSession(
            plugin.PluginID,
            control,
            payloads,
            resources,
            RenderRpcSerializer.Deserialize<IsolationChannelCapabilities>(negotiated.Payload),
            new() { PayloadMode = IsolationPayloadKind.Inline },
            _ => ValueTask.CompletedTask);

        var client = new PluginIsolationClient(session);
        await client.LoadAsync("en-US", new());
        var source = client.CreateVirtualVideoSources()[TestSourceType]();

        var resourcePackage = ProjectResourcePackageIO.ReadPackage(
            ProjectResourcePackageIO.BuildPackage(
                TestKind,
                1,
                "ColorScene",
                "test",
                new Dictionary<string, byte[]> { ["scene.js"] = Encoding.UTF8.GetBytes("100") }));
        ((IResourceBoundVirtualVideoSource)source).ResourcePackage = resourcePackage;

        using var clip = new VirtualSourceVideoClip
        {
            Id = Guid.NewGuid(),
            Name = "RemoteThreeJSClip",
            Duration = 10,
            TargetWidth = 4,
            TargetHeight = 4,
            VirtualSource = source,
        };

        ((IClip)clip).ReInit(IPicture.PicturePixelMode.Float16Picture);
        using var frame = clip.GetUnrotatedFrame(2, 4, 4, IPicture.PicturePixelMode.Float16Picture);
        var fp16 = (PictureFP16)frame;
        Assert.AreEqual(107f / 255f, (float)fp16.r[0], 0.01f); // 100 (base) + 5 (default Boost init arg) + 2 (frameIndex)
    }

    private sealed class TestPlugin : IPluginBase
    {
        public string PluginID => TestPluginId;
        public int PluginAPIVersion => IPluginBase.CurrentPluginAPIVersion;
        public string Name => "Test External Virtual Source Plugin";
        public string Author => "test";
        public string Description => "test";
        public Version Version => new(1, 0, 0, 0);
        public string AuthorUrl => "";
        public string? PublishingUrl => null;
        public Dictionary<string, Dictionary<string, string>> LocalizationProvider => [];
        public Dictionary<string, Func<IEffectProvider>> EffectProviderProvider => [];
        public Dictionary<string, Func<string, string, ISoundTrack>> SoundTrackProvider => [];
        public Dictionary<string, IVideoSource> VideoSourceProvider => [];
        public Dictionary<string, Func<string, IAudioSource>> AudioSourceProvider => [];
        public Dictionary<string, Func<IMaskSource>> MaskSourceProvider => [];
        public Dictionary<string, Func<string, IVideoWriter>> VideoWriterProvider => [];
        public Dictionary<string, string> Configuration { get; set; } = [];
        public Dictionary<string, Dictionary<string, string>> ConfigurationDisplayString => [];

        public IReadOnlyList<ProjectResourceKindDescriptor> ResourceKindCapabilities =>
        [
            new(
                Kind: TestKind,
                DisplayName: "ThreeJSContent",
                Icon: "3D",
                Description: "Test 3D content",
                CategoryDirectory: "My ThreeJSContents",
                CanonicalPayloadPath: "scene.js",
                ImportExtensions: [".js", ".mjs"])
        ];

        public Dictionary<string, Func<IVirtualVideoSource>> VirtualVideoSourceProvider => new()
        {
            [TestSourceType] = () => new TestVirtualVideoSource()
        };
    }

    private sealed class TestVirtualVideoSource : IResourceBoundVirtualVideoSource
    {
        private byte _baseRed;
        private int _width = 2;
        private int _height = 2;
        private int _seed;
        private int _boost;

        public string TypeName => TestSourceType;
        public string FromPlugin => TestPluginId;
        public string ResourceKind => TestKind;
        public ProjectResourceBinding? BoundResource { get; set; }
        public ProjectResourcePackageContent? ResourcePackage { get; set; }
        public bool IsDeterministic => true;
        public bool IsFrameIndependent => false;

        public IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields { get; } =
            new Dictionary<string, ClipArgumentFieldDescriptor>(StringComparer.Ordinal)
            {
                ["Boost"] = new()
                {
                    Id = "Boost",
                    DisplayName = "Boost",
                    FieldType = EffectArgumentFieldType.Integer,
                    DefaultValue = "5",
                    Evaluation = ClipArgumentEvaluation.Initialization,
                },
                ["Seed"] = new()
                {
                    Id = "Seed",
                    DisplayName = "Seed",
                    FieldType = EffectArgumentFieldType.Integer,
                    DefaultValue = "0",
                    Evaluation = ClipArgumentEvaluation.PerFrame,
                },
            };

        public void Init(int width, int height, int fps, uint targetDuration, IPicture.PicturePixelMode targetPPB)
            => Init(width, height, fps, targetDuration, targetPPB, new Dictionary<string, object>());

        public void Init(int width, int height, int fps, uint targetDuration, IPicture.PicturePixelMode targetPPB,
            IReadOnlyDictionary<string, object> arguments)
        {
            _width = width;
            _height = height;
            if (arguments.TryGetValue("Boost", out var boostObj))
                _boost = Convert.ToInt32(boostObj);
            if (arguments.TryGetValue("Seed", out var seedObj))
                _seed = Convert.ToInt32(seedObj);
            if (ResourcePackage?.Files.TryGetValue("scene.js", out var bytes) == true)
                _baseRed = byte.Parse(Encoding.UTF8.GetString(bytes));
        }

        public IPicture Generate(uint index, bool hasAlpha)
            => Generate(index, hasAlpha, new Dictionary<string, object>());

        public IPicture Generate(uint index, bool hasAlpha, IReadOnlyDictionary<string, object> arguments)
        {
            var seed = arguments.TryGetValue("Seed", out var seedObj) ? Convert.ToInt32(seedObj) : _seed;
            var r = (byte)Math.Clamp(_baseRed + _boost + seed + (int)index, 0, 255);
            return Picture8bpp.GenerateSolidColor(_width, _height, r, 0, 0, Half.One);
        }

        public void Dispose() { }
    }
}
