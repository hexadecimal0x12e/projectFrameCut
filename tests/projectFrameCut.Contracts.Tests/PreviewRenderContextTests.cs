using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class PreviewRenderContextTests
{
    private const string ProbePluginId = "PreviewRenderContextTests.ProbePlugin";
    private const string ProbeEffectTypeName = "PreviewRenderContextProbeEffect";

    private sealed class ProbeResult
    {
        public bool HasContext;
        public int TargetWidth;
        public int TargetHeight;
        public double TargetSecondPerFrame;
        public int ClipCount;
        public bool Frame0Rendered;
        public int Frame0Width;
        public int Frame0Height;
        public bool RecursiveFrameWasInactive;
        public bool OutOfRangeFrameWasInactive;
        public bool AudioReadSucceeded;
        public int AudioSampleCount;
    }

    private sealed class ProbePlugin : IPluginBase
    {
        public string PluginID => ProbePluginId;
        public int PluginAPIVersion => IPluginBase.CurrentPluginAPIVersion;
        public string Name => "PreviewRenderContextProbe";
        public Version Version => new(1, 0, 0);
        public string Author => "Tests";
        public string Description => "Probes IRenderContext.Current during preview rendering.";
        public string AuthorUrl => string.Empty;
        public string? PublishingUrl => null;
        public Dictionary<string, Dictionary<string, string>> LocalizationProvider => [];
        public Dictionary<string, Func<IEffectProvider>> EffectProviderProvider => new()
        {
            [ProbeEffectTypeName] = () => new ProbeEffectProvider(),
        };
        public IReadOnlyDictionary<EffectImplementationKey, Func<IEffect>> EffectImplementationProvider =>
            new Dictionary<EffectImplementationKey, Func<IEffect>>
            {
                [new EffectImplementationKey(ProbeEffectTypeName, EffectImplementType.IPicture)] = () => new ProbeEffect(),
            };
        public Dictionary<string, Func<string, string, ISoundTrack>> SoundTrackProvider => [];
        public Dictionary<string, IVideoSource> VideoSourceProvider => [];
        public Dictionary<string, Func<string, IAudioSource>> AudioSourceProvider => [];
        public Dictionary<string, Func<IMaskSource>> MaskSourceProvider => [];
        public Dictionary<string, Func<string, IVideoWriter>> VideoWriterProvider => [];
        public Dictionary<string, string> Configuration { get; set; } = [];
        public Dictionary<string, Dictionary<string, string>> ConfigurationDisplayString => [];
    }

    private sealed class ProbeEffectProvider : EffectProviderBase
    {
        public override string TypeName => ProbeEffectTypeName;
        public override EffectType TypeOfEffect => EffectType.NormalEffect;
        public override EffectTarget Target => EffectTarget.Video;
        public override string FromPlugin => ProbePluginId;
        public override bool IsDeterministic => false;
        public override bool IsFrameIndependent => false;
        public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];
        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
        protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.IPicture];
    }

    private sealed class ProbeEffect : INormalEffect
    {
        public static ProbeResult? LastResult;

        public bool IsDeterministic => false;
        public bool IsFrameIndependent => false;
        public bool Enabled { get; set; } = true;
        public int Index { get; set; }
        public string Name { get; set; } = "Probe";
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string TypeName => ProbeEffectTypeName;
        public string? BindedEffectProvidingSystemID { get; set; }
        public string FromPlugin => ProbePluginId;
        public EffectImplementType ImplementType => EffectImplementType.IPicture;
        public bool IsReorderable => false;
        public int RelativeWidth { get; set; }
        public int RelativeHeight { get; set; }
        public Dictionary<string, object> Parameters { get; set; } = new();

        public IEffect WithParameters(Dictionary<string, object> parameters) =>
            new ProbeEffect { Parameters = parameters ?? new() };

        public void Initialize() { }

        public IPicture Render(IPicture input, int width, int height)
        {
            var ctx = IRenderContext.Current;
            var result = new ProbeResult
            {
                HasContext = ctx is not null,
                TargetWidth = ctx?.TargetWidth ?? 0,
                TargetHeight = ctx?.TargetHeight ?? 0,
                TargetSecondPerFrame = ctx?.TargetSecondPerFrame ?? 0,
                ClipCount = ctx?.Clips?.Length ?? 0,
            };

            if (ctx is not null)
            {
                var framesOutputs = new RenderContextFramesSourceEffect().Evaluate(new EffectExecutionContext
                {
                    OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                    {
                        [RenderContextFramesSourceProvider.FramesKey] = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
                    },
                }, []);

                if (ValueProviderFieldPayloadHelper.IsReadOnlyArray(framesOutputs[0].Payload, out var frameGetter))
                {
                    var frame0Payload = frameGetter(0);
                    if (frame0Payload.Value is IPicture frame0)
                    {
                        using (frame0)
                        {
                            result.Frame0Rendered = true;
                            result.Frame0Width = frame0.Width;
                            result.Frame0Height = frame0.Height;
                        }
                    }

                    var selfPayload = frameGetter(1);
                    result.RecursiveFrameWasInactive = ValueProviderFieldPayloadHelper.IsInactive(selfPayload, out _);

                    var outOfRangePayload = frameGetter(99);
                    result.OutOfRangeFrameWasInactive = ValueProviderFieldPayloadHelper.IsInactive(outOfRangePayload, out _);
                }

                var audioOutputs = new RenderContextAudioSourceEffect().Evaluate(new EffectExecutionContext
                {
                    OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                    {
                        [RenderContextAudioSourceProvider.SamplesKey] = EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
                    },
                }, []);

                if (ValueProviderFieldPayloadHelper.IsReadOnlyArray(audioOutputs[0].Payload, out var audioGetter))
                {
                    var audioPayload = audioGetter(0);
                    if (audioPayload.Value is IAudioSamples<float> samples)
                    {
                        result.AudioReadSucceeded = true;
                        result.AudioSampleCount = samples.SampleCount;
                    }
                }
            }

            LastResult = result;
            return input;
        }
    }

    private static void EnsureProbePluginRegistered()
    {
        if (!PluginManager.LoadedPlugins.ContainsKey(InternalPluginBase.InternalPluginBaseID))
            PluginManager.LoadFrom(new InternalPluginBase());

        var plugins = (IDictionary<string, IPluginBase>)PluginManager.LoadedPlugins;
        if (!plugins.ContainsKey(ProbePluginId))
        {
            var plugin = new ProbePlugin();
            plugins[ProbePluginId] = plugin;
            IPluginBase.EffectImplementations.Register(ProbePluginId, plugin.EffectImplementationProvider);
        }
    }

    private static DraftStructureJSON CreateTwoFrameDraft(Guid probeClipId)
    {
        var frame0Clip = new ClipDraftDTO
        {
            Id = Guid.NewGuid(),
            Name = "frame0-bg",
            FromPlugin = InternalPluginBase.InternalPluginBaseID,
            ClipType = ClipMode.SolidColorClip,
            TypeName = nameof(SolidColorClip),
            StartFrame = 0,
            Duration = 1,
            TargetWidth = 16,
            TargetHeight = 12,
            MetaData = new Dictionary<string, object>
            {
                ["Color"] = "#FF336699",
            },
        };

        var frame1ProbeClip = new ClipDraftDTO
        {
            Id = probeClipId,
            Name = "frame1-probe",
            FromPlugin = InternalPluginBase.InternalPluginBaseID,
            ClipType = ClipMode.SolidColorClip,
            TypeName = nameof(SolidColorClip),
            StartFrame = 1,
            Duration = 1,
            TargetWidth = 16,
            TargetHeight = 12,
#pragma warning disable CS0618
            Effects =
            [
                new EffectAndMixtureJSONStructure
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = "Probe",
                    TypeName = ProbeEffectTypeName,
                    FromPlugin = ProbePluginId,
                    Enabled = true,
                    Index = 0,
                    Parameters = new Dictionary<string, object>(),
                },
            ],
#pragma warning restore CS0618
        };

        return new DraftStructureJSON
        {
            Clips = [frame0Clip, frame1ProbeClip],
            SoundTracks = [],
            Duration = 2,
        };
    }

    [TestMethod]
    public async Task RenderTimelineFrameRegistersRenderContextForEffects()
    {
        EnsureProbePluginRegistered();
        ProbeEffect.LastResult = null;
        IRenderContext.Current = null;

        using var files = new ProjectExternalSourceTests.SourceFiles();
        var root = files.Directory("project");
        var probeClipId = Guid.NewGuid();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service), "preview-context-timeline");
        var session = await client.OpenProjectAsync(new()
        {
            ProjectRoot = root,
            ProjectWidth = 16,
            ProjectHeight = 12,
            FrameRate = 24,
            TimelineJson = JsonSerializer.Serialize(CreateTwoFrameDraft(probeClipId)),
        });

        await client.RenderTimelineFrameAsync(new TimelineFrameRequest
        {
            SessionId = session.SessionId,
            FrameIndex = 1,
            Width = 16,
            Height = 12,
        });

        Assert.IsNull(IRenderContext.Current, "IRenderContext.Current must be restored after preview RPC.");
        var probe = ProbeEffect.LastResult;
        Assert.IsNotNull(probe);
        Assert.IsTrue(probe.HasContext);
        Assert.AreEqual(16, probe.TargetWidth);
        Assert.AreEqual(12, probe.TargetHeight);
        Assert.AreEqual(1d / 24, probe.TargetSecondPerFrame, 1e-6);
        Assert.AreEqual(2, probe.ClipCount);
        Assert.IsTrue(probe.Frame0Rendered, "RenderContextFramesSource should render another timeline frame.");
        Assert.AreEqual(16, probe.Frame0Width);
        Assert.AreEqual(12, probe.Frame0Height);
        Assert.IsTrue(probe.RecursiveFrameWasInactive, "Recursive self-frame render must return inactive instead of recursing.");
        Assert.IsTrue(probe.OutOfRangeFrameWasInactive, "Out-of-range frame must return inactive.");
        Assert.IsTrue(probe.AudioReadSucceeded, "RenderContextAudioSource should read composed preview audio.");
        Assert.AreEqual(2000, probe.AudioSampleCount); // 48000 Hz / 24 fps = 2000 samples/frame

        await client.CloseProjectAsync(session.SessionId);
    }

    [TestMethod]
    public async Task RenderClipPreviewRegistersRenderContextForEffects()
    {
        EnsureProbePluginRegistered();
        ProbeEffect.LastResult = null;
        IRenderContext.Current = null;

        using var files = new ProjectExternalSourceTests.SourceFiles();
        var root = files.Directory("project");
        var probeClipId = Guid.NewGuid();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service), "preview-context-clip");
        var session = await client.OpenProjectAsync(new()
        {
            ProjectRoot = root,
            ProjectWidth = 16,
            ProjectHeight = 12,
            FrameRate = 30,
            TimelineJson = JsonSerializer.Serialize(CreateTwoFrameDraft(probeClipId)),
        });

        await client.RenderClipPreviewAsync(new ClipPreviewRequest
        {
            SessionId = session.SessionId,
            ClipId = probeClipId,
            FrameIndex = 1,
            CanvasWidth = 16,
            CanvasHeight = 12,
            ProjectWidth = 16,
            ProjectHeight = 12,
        });

        Assert.IsNull(IRenderContext.Current, "IRenderContext.Current must be restored after clip preview RPC.");
        var probe = ProbeEffect.LastResult;
        Assert.IsNotNull(probe);
        Assert.IsTrue(probe.HasContext);
        Assert.AreEqual(16, probe.TargetWidth);
        Assert.AreEqual(12, probe.TargetHeight);
        Assert.AreEqual(1d / 30, probe.TargetSecondPerFrame, 1e-6);
        Assert.IsTrue(probe.Frame0Rendered);
        Assert.IsTrue(probe.RecursiveFrameWasInactive);
        Assert.IsTrue(probe.AudioReadSucceeded);
        Assert.AreEqual(1600, probe.AudioSampleCount); // 48000 Hz / 30 fps = 1600 samples/frame

        await client.CloseProjectAsync(session.SessionId);
    }

    [TestMethod]
    public async Task RenderClipPreviewBatchWithRendererProvidesComposedAudio()
    {
        EnsureProbePluginRegistered();
        ProbeEffect.LastResult = null;
        IRenderContext.Current = null;

        using var files = new ProjectExternalSourceTests.SourceFiles();
        var root = files.Directory("project");
        var probeClipId = Guid.NewGuid();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service), "preview-context-batch");
        var session = await client.OpenProjectAsync(new()
        {
            ProjectRoot = root,
            ProjectWidth = 16,
            ProjectHeight = 12,
            FrameRate = 25,
            TimelineJson = JsonSerializer.Serialize(CreateTwoFrameDraft(probeClipId)),
        });

        var batch = await client.RenderClipPreviewBatchAsync(new ClipPreviewBatchRequest
        {
            UseRenderer = true,
            Requests =
            [
                new ClipPreviewRequest
                {
                    SessionId = session.SessionId,
                    ClipId = probeClipId,
                    FrameIndex = 1,
                    CanvasWidth = 16,
                    CanvasHeight = 12,
                    ProjectWidth = 16,
                    ProjectHeight = 12,
                },
            ],
        });

        Assert.IsEmpty(batch.Errors);
        Assert.HasCount(1, batch.Artifacts);
        Assert.IsNull(IRenderContext.Current, "IRenderContext.Current must be restored after batch preview RPC.");
        var probe = ProbeEffect.LastResult;
        Assert.IsNotNull(probe);
        Assert.IsTrue(probe.HasContext);
        Assert.AreEqual(16, probe.TargetWidth);
        Assert.AreEqual(12, probe.TargetHeight);
        Assert.AreEqual(1d / 25, probe.TargetSecondPerFrame, 1e-6);
        Assert.IsTrue(probe.AudioReadSucceeded, "Renderer.ComposedAudio should fall back to AudioSamples in preview batch.");
        Assert.AreEqual(1920, probe.AudioSampleCount); // 48000 Hz / 25 fps = 1920 samples/frame

        await client.CloseProjectAsync(session.SessionId);
    }
}
