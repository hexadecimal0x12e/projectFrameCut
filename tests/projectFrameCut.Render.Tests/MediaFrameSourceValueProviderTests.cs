using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Tests;

[TestClass]
public sealed class MediaFrameSourceValueProviderTests
{
    private const string TestFfmpegDir = @"C:\Users\user\Downloads\ffmpeg_8.1.2";

    [ClassInitialize]
    public static void InitFfmpeg(TestContext _)
    {
        if (Directory.Exists(TestFfmpegDir))
        {
            FFmpeg.AutoGen.DynamicallyLoadedBindings.EnableAutoInitialization = false;
            FFmpeg.AutoGen.ffmpeg.RootPath = TestFfmpegDir;
            FFmpeg.AutoGen.DynamicallyLoadedBindings.Initialize();
        }
        PluginManager.Init([new InternalPluginBase()]);
    }

    private sealed class FakeVideoSource : IVideoSource<Half>
    {
        public string Path { get; }
        public bool IsDeterministic => true;
        public string TypeName => nameof(FakeVideoSource);
        public int? ResultBitPerPixel => IPicture.PicturePixelMode.Float16Picture;
        public string[] PreferredExtension => [".mp4"];
        public uint Index { get; set; }
        public long TotalFrames { get; }
        public double Fps => 30.0;
        public int Width => 2;
        public int Height => 2;
        public bool Disposed { get; private set; }
        public bool EnableLock { get; set; }
        public bool StrictMode { get; set; }
        public int GetFrameCalls { get; private set; }

        public FakeVideoSource(string path, long totalFrames)
        {
            Path = path;
            TotalFrames = totalFrames;
        }

        public void Initialize() { }
        public IVideoSource CreateNew(string newSource) => new FakeVideoSource(newSource, TotalFrames);
        public IVideoSource FromStream(Stream source, long length, bool leaveOpen = false) => throw new NotSupportedException();

        public IPicture<Half> GetFrame(uint targetFrame)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            GetFrameCalls++;
            var pic = new PictureFP16(Width, Height);
            pic.r[0] = (Half)targetFrame;
            return pic;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeAudioSource : IAudioSource<float>
    {
        public string Path { get; }
        public bool IsDeterministic => true;
        public string[] PreferredExtension => [".wav"];
        public uint Duration => (uint)Math.Ceiling(DurationSeconds ?? 0);
        public double? DurationSeconds { get; }
        public int ChannelCount => 2;
        public int SamplePerSecond { get; }
        public bool Disposed { get; private set; }
        public int GetSampleCalls { get; private set; }
        public long LastCount { get; private set; }

        public FakeAudioSource(string path, int sampleRate, double durationSeconds)
        {
            Path = path;
            SamplePerSecond = sampleRate;
            DurationSeconds = durationSeconds;
        }

        public void Initialize() { }
        public IAudioSource<float> CreateNew(string newSource) => new FakeAudioSource(newSource, SamplePerSecond, DurationSeconds ?? 0);

        public IAudioSamples<float> GetSample(uint startIndex, long count)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            GetSampleCalls++;
            LastCount = count;
            var left = new float[count];
            var right = new float[count];
            for (int i = 0; i < count; i++)
            {
                left[i] = startIndex + i;
                right[i] = -(startIndex + i);
            }
            return new FloatStereoAudioSamples
            {
                Left = left,
                Right = right,
                SampleCount = (int)count,
                SamplePerSecond = SamplePerSecond,
            };
        }

        public float GetSingleSample(uint index) => index;
        public void Dispose() => Disposed = true;
    }

    private static EffectExecutionContext CreateVideoContext() => new()
    {
        OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
        {
            [VideoFramesSourceProvider.FramesKey] = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
            [VideoFramesSourceProvider.TotalFramesKey] = EffectArgumentFieldType.Long,
        },
    };

    private static EffectExecutionContext CreateAudioContext() => new()
    {
        OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
        {
            [AudioSamplesSourceProvider.SamplesKey] = EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
            [AudioSamplesSourceProvider.TotalSamplesKey] = EffectArgumentFieldType.Long,
        },
    };

    [TestMethod]
    public void VideoFramesSourceReturnsDynamicArrayAndTotalFrames()
    {
        var opened = new List<FakeVideoSource>();
        using var effect = new VideoFramesSourceEffect(path =>
        {
            var src = new FakeVideoSource(path, totalFrames: 5);
            opened.Add(src);
            return src;
        });

        var outputs = effect.Evaluate(CreateVideoContext(), [
            new(VideoFramesSourceProvider.FilePathKey, EffectArgumentFieldType.String, "a.mp4"),
        ]);

        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryFindInput(outputs, VideoFramesSourceProvider.FramesKey, out var framesField));
        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryFindInput(outputs, VideoFramesSourceProvider.TotalFramesKey, out var totalField));
        Assert.AreEqual(5L, totalField.Payload.Value);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsReadOnlyArray(framesField.Payload, out var getter));

        var frame2 = getter(2);
        Assert.IsInstanceOfType<IPicture<Half>>(frame2.Value);
        using var pic = (IPicture<Half>)frame2.Value!;
        Assert.AreEqual((Half)2, pic.r[0]);

        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(getter(-1), out var negInactive));
        Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, negInactive.Reason);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(getter(5), out var endInactive));
        Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, endInactive.Reason);

        // Same path reuses decoder.
        effect.Evaluate(CreateVideoContext(), [
            new(VideoFramesSourceProvider.FilePathKey, EffectArgumentFieldType.String, "a.mp4"),
        ]);
        Assert.HasCount(1, opened);
        Assert.IsFalse(opened[0].Disposed);

        // Changing path disposes previous decoder.
        effect.Evaluate(CreateVideoContext(), [
            new(VideoFramesSourceProvider.FilePathKey, EffectArgumentFieldType.String, "b.mp4"),
        ]);
        Assert.HasCount(2, opened);
        Assert.IsTrue(opened[0].Disposed);
        Assert.IsFalse(opened[1].Disposed);

        effect.Dispose();
        Assert.IsTrue(opened[1].Disposed);
    }

    [TestMethod]
    public void VideoFramesSourceHandlesMissingPathAndOpenFailure()
    {
        using var missingEffect = new VideoFramesSourceEffect(_ => throw new InvalidOperationException("should not open"));
        var missingOutputs = missingEffect.Evaluate(CreateVideoContext(), []);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(missingOutputs[0].Payload));
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(missingOutputs[1].Payload));

        using var failEffect = new VideoFramesSourceEffect(_ => throw new FileNotFoundException("missing"));
        var failOutputs = failEffect.Evaluate(CreateVideoContext(), [
            new(VideoFramesSourceProvider.FilePathKey, EffectArgumentFieldType.String, "nope.mp4"),
        ]);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(failOutputs[0].Payload, out var err));
        Assert.IsInstanceOfType<FileNotFoundException>(err.Exception);
    }

    [TestMethod]
    public void AudioSamplesSourceReturnsDynamicArrayAndTotalSamples()
    {
        var opened = new List<FakeAudioSource>();
        using var effect = new AudioSamplesSourceEffect(path =>
        {
            var src = new FakeAudioSource(path, sampleRate: 100, durationSeconds: 0.1);
            opened.Add(src);
            return src;
        });

        var outputs = effect.Evaluate(CreateAudioContext(), [
            new(AudioSamplesSourceProvider.FilePathKey, EffectArgumentFieldType.String, "a.wav"),
            new(AudioSamplesSourceProvider.SamplesPerChunkKey, EffectArgumentFieldType.Integer, 4),
        ]);

        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryFindInput(outputs, AudioSamplesSourceProvider.SamplesKey, out var samplesField));
        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryFindInput(outputs, AudioSamplesSourceProvider.TotalSamplesKey, out var totalField));
        Assert.AreEqual(10L, totalField.Payload.Value);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsReadOnlyArray(samplesField.Payload, out var getter));

        var chunk = getter(8);
        Assert.IsInstanceOfType<IAudioSamples<float>>(chunk.Value);
        var audio = (IAudioSamples<float>)chunk.Value!;
        Assert.AreEqual(2, audio.SampleCount); // clamped to remaining samples (10 - 8 = 2)
        Assert.AreEqual(8f, audio.GetSamples(0)[0]);
        Assert.AreEqual(9f, audio.GetSamples(0)[1]);
        Assert.AreEqual(-8f, audio.GetSamples(1)[0]);

        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(getter(-1), out var negInactive));
        Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, negInactive.Reason);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(getter(10), out var endInactive));
        Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, endInactive.Reason);

        effect.Dispose();
        Assert.IsTrue(opened[0].Disposed);
    }

    [TestMethod]
    public void InternalPluginRegistersMediaSourceProvidersAndEffects()
    {
        var plugin = new InternalPluginBase();
        Assert.IsTrue(plugin.EffectProviderProvider.ContainsKey(VideoFramesSourceProvider.ProviderTypeName));
        Assert.IsTrue(plugin.EffectProviderProvider.ContainsKey(AudioSamplesSourceProvider.ProviderTypeName));

        Assert.IsTrue(plugin.EffectImplementationProvider.TryGetValue(
            new(VideoFramesSourceProvider.ProviderTypeName, EffectImplementType.FullDynamicValueProvider),
            out var videoFactory));
        using var videoEffect = (VideoFramesSourceEffect)videoFactory();
        Assert.AreEqual(VideoFramesSourceProvider.ProviderTypeName, videoEffect.TypeName);

        Assert.IsTrue(plugin.EffectImplementationProvider.TryGetValue(
            new(AudioSamplesSourceProvider.ProviderTypeName, EffectImplementType.FullDynamicValueProvider),
            out var audioFactory));
        using var audioEffect = (AudioSamplesSourceEffect)audioFactory();
        Assert.AreEqual(AudioSamplesSourceProvider.ProviderTypeName, audioEffect.TypeName);

        Assert.IsTrue(plugin.EffectProviderProvider.ContainsKey(RenderContextFramesSourceProvider.ProviderTypeName));
        Assert.IsTrue(plugin.EffectProviderProvider.ContainsKey(RenderContextAudioSourceProvider.ProviderTypeName));

        Assert.IsTrue(plugin.EffectImplementationProvider.TryGetValue(
            new(RenderContextFramesSourceProvider.ProviderTypeName, EffectImplementType.FullDynamicValueProvider),
            out var rcFramesFactory));
        var rcFramesEffect = (RenderContextFramesSourceEffect)rcFramesFactory();
        Assert.AreEqual(RenderContextFramesSourceProvider.ProviderTypeName, rcFramesEffect.TypeName);

        Assert.IsTrue(plugin.EffectImplementationProvider.TryGetValue(
            new(RenderContextAudioSourceProvider.ProviderTypeName, EffectImplementType.FullDynamicValueProvider),
            out var rcAudioFactory));
        var rcAudioEffect = (RenderContextAudioSourceEffect)rcAudioFactory();
        Assert.AreEqual(RenderContextAudioSourceProvider.ProviderTypeName, rcAudioEffect.TypeName);
    }

    private sealed class FakeRenderContext : IRenderContext
    {
        public double Progress => 0.5;
        public IClip[] Clips => [];
        public IAudioSource ComposedAudio { get; }
        public int TargetWidth => 2;
        public int TargetHeight => 2;
        public double TargetSecondPerFrame => 0.1; // 10 fps

        public FakeRenderContext(IAudioSource composedAudio) => ComposedAudio = composedAudio;

        public IPicture? RenderSpecificFrame(uint frameIndex, CancellationToken token)
        {
            if (frameIndex == 99) return null;
            var pic = new PictureFP16(TargetWidth, TargetHeight);
            pic.r[0] = (Half)frameIndex;
            return pic;
        }
    }

    [TestMethod]
    public void RenderContextSourcesReturnInactiveWhenContextUnavailable()
    {
        var previous = IRenderContext.Current;
        try
        {
            IRenderContext.Current = null;

            var framesOutputs = new RenderContextFramesSourceEffect().Evaluate(new EffectExecutionContext
            {
                OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                {
                    [RenderContextFramesSourceProvider.FramesKey] = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
                },
            }, []);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(framesOutputs[0].Payload, out var framesInactive));
            Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, framesInactive.Reason);

            var audioOutputs = new RenderContextAudioSourceEffect().Evaluate(new EffectExecutionContext
            {
                OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                {
                    [RenderContextAudioSourceProvider.SamplesKey] = EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
                },
            }, []);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(audioOutputs[0].Payload, out var audioInactive));
            Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, audioInactive.Reason);
        }
        finally
        {
            IRenderContext.Current = previous;
        }
    }

    [TestMethod]
    public void RenderContextSourcesReturnFramesAndPerFrameAudio()
    {
        var previous = IRenderContext.Current;
        using var audio = new FakeAudioSource("composed", sampleRate: 100, durationSeconds: 2.0);
        try
        {
            IRenderContext.Current = new FakeRenderContext(audio);

            var framesOutputs = new RenderContextFramesSourceEffect().Evaluate(new EffectExecutionContext
            {
                OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                {
                    [RenderContextFramesSourceProvider.FramesKey] = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
                },
            }, []);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsReadOnlyArray(framesOutputs[0].Payload, out var frameGetter));

            using var pic = (IPicture<Half>)frameGetter(3).Value!;
            Assert.AreEqual((Half)3, pic.r[0]);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(frameGetter(-1), out var negFrame));
            Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, negFrame.Reason);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(frameGetter(99), out var nullFrame));
            Assert.AreEqual(DynamicValueProviderInactiveReason.NullOutput, nullFrame.Reason);

            var audioOutputs = new RenderContextAudioSourceEffect().Evaluate(new EffectExecutionContext
            {
                OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
                {
                    [RenderContextAudioSourceProvider.SamplesKey] = EffectArgumentFieldType.AudioSample | EffectArgumentFieldType.Array,
                },
            }, []);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsReadOnlyArray(audioOutputs[0].Payload, out var audioGetter));

            // 100 Hz * 0.1 s/frame = 10 samples/frame; frame 3 starts at sample 30.
            var samples = (IAudioSamples<float>)audioGetter(3).Value!;
            Assert.AreEqual(10, samples.SampleCount);
            Assert.AreEqual(30f, samples.GetSamples(0)[0]);
            Assert.AreEqual(-30f, samples.GetSamples(1)[0]);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(audioGetter(-1), out var negAudio));
            Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, negAudio.Reason);
        }
        finally
        {
            IRenderContext.Current = previous;
        }
    }

    [TestMethod]
    public void VideoFramesSourceConnectedToArrayGetInFullDynamicPipeline()
    {
        var videoProvider = new VideoFramesSourceProvider
        {
            Id = Guid.NewGuid(),
            Stage = EffectStage.Render,
        };
        var arrayGetProvider = new ArrayGetProvider
        {
            Id = Guid.NewGuid(),
            Stage = EffectStage.Render,
        };
        var outputProvider = new RenderOutputProvider
        {
            Id = Guid.NewGuid(),
            Stage = EffectStage.Render,
        };

        var fpField = (StaticEffectArgumentField)videoProvider.Fields[VideoFramesSourceProvider.FilePathKey];
        fpField.Value = "does-not-exist.mp4";
        videoProvider.Fields = new Dictionary<string, IEffectArgumentField>
        {
            [VideoFramesSourceProvider.FilePathKey] = fpField,
        };
        arrayGetProvider.AnchorsBindingState[ArrayGetProvider.ArrayKey] =
            EffectProviderOutputExtensions.CreateOutputSourceId(videoProvider.Id, VideoFramesSourceProvider.FramesKey);
        arrayGetProvider.AnchorsBindingState[EffectProviderAnchorExtensions.OutputKey] =
            IEffectProvider.OutputAnchorGUID.ToString();

        var providers = new Dictionary<Guid, IEffectProvider>
        {
            [videoProvider.Id] = videoProvider,
            [arrayGetProvider.Id] = arrayGetProvider,
            [outputProvider.Id] = outputProvider,
        };

        var built = EffectBindingHelper.RebuildAllEffects(providers, null,
            extraData: new Dictionary<string, object> { [DynamicEffectCalculation.ModeKey] = "dynamic" })!;
        var pipeline = built.Values.OfType<FullDynamicEffectPipeline>().Single();

        using var source = PictureFP16.GenerateSolidColor(2, 2, Half.Zero, Half.Zero, Half.Zero, Half.One);
        var observed = new List<string>();
        Assert.ThrowsExactly<FileNotFoundException>(() =>
            pipeline.Evaluate(source, null, 20, 2, 2, 2, 2, new(0, 0, 2, 2, false),
                afterNode: (eff, val) => observed.Add($"{eff.TypeName} => {val?.GetType().Name ?? "null"}")));
    }

    [TestMethod]
    public void ArrayGetDoesNotReturnEmptyStringPlaceholderForNonStringOutput()
    {
        Func<int, ValueProviderFieldPayload> getter = _ =>
            ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

        var arrayGet = new ArrayGetEffect
        {
            Parameters = new Dictionary<string, object> { [ArrayGetProvider.DefaultValueKey] = "" },
        };
        var outputs = arrayGet.Evaluate(new EffectExecutionContext
        {
            OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal)
            {
                [EffectProviderAnchorExtensions.OutputKey] = EffectArgumentFieldType.IPicture,
            },
        }, [
            new(ArrayGetProvider.ArrayKey, EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array, getter),
            new(ArrayGetProvider.IndexKey, EffectArgumentFieldType.Integer, 0),
        ]);

        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(outputs[0].Payload, out var inactive));
        Assert.AreEqual(DynamicValueProviderInactiveReason.OutOfScope, inactive.Reason);
    }

    [TestMethod]
    public void VideoFramesSourceDecodesRealMp4ViaArrayGetInFullDynamicPipeline()
    {
        const string mp4Path = @"C:\Users\user\.gemini\antigravity\brain\86704607-4710-4f2f-ac7e-98dc61e89cfa\scratch\test.mp4";
        if (!Directory.Exists(TestFfmpegDir) || !File.Exists(mp4Path))
            Assert.Inconclusive("FFmpeg or scratch test.mp4 not present.");

        var videoProvider = new VideoFramesSourceProvider { Id = Guid.NewGuid(), Stage = EffectStage.Render };
        var arrayGetProvider = new ArrayGetProvider { Id = Guid.NewGuid(), Stage = EffectStage.Render };
        var outputProvider = new RenderOutputProvider { Id = Guid.NewGuid(), Stage = EffectStage.Render };

        var fpField = (StaticEffectArgumentField)videoProvider.Fields[VideoFramesSourceProvider.FilePathKey];
        fpField.Value = mp4Path;
        videoProvider.Fields = new Dictionary<string, IEffectArgumentField>
        {
            [VideoFramesSourceProvider.FilePathKey] = fpField,
        };
        arrayGetProvider.AnchorsBindingState[ArrayGetProvider.ArrayKey] =
            EffectProviderOutputExtensions.CreateOutputSourceId(videoProvider.Id, VideoFramesSourceProvider.FramesKey);
        arrayGetProvider.AnchorsBindingState[EffectProviderAnchorExtensions.OutputKey] =
            IEffectProvider.OutputAnchorGUID.ToString();

        var providers = new Dictionary<Guid, IEffectProvider>
        {
            [videoProvider.Id] = videoProvider,
            [arrayGetProvider.Id] = arrayGetProvider,
            [outputProvider.Id] = outputProvider,
        };

        var built = EffectBindingHelper.RebuildAllEffects(providers, null,
            extraData: new Dictionary<string, object> { [DynamicEffectCalculation.ModeKey] = "dynamic" })!;
        var pipeline = built.Values.OfType<FullDynamicEffectPipeline>().Single();

        using var source = PictureFP16.GenerateSolidColor(64, 64, Half.Zero, Half.Zero, Half.Zero, Half.One);
        var result = pipeline.Evaluate(source, null, 20, 64, 64, 64, 64, new(0, 0, 64, 64, false));
        Assert.IsInstanceOfType<IPicture<Half>>(result.Picture);
        Assert.AreEqual(64, result.Picture.Width);
        Assert.AreEqual(64, result.Picture.Height);
    }

    [TestMethod]
    public void ArrayGetStaticWrapperIgnoresEmptyStringDefaultValuePlaceholder()
    {
        Func<int, ValueProviderFieldPayload> getter = _ =>
            ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.OutOfScope);

        var plugin = new InternalPluginBase();
        var factory = plugin.EffectImplementationProvider[
            new("ArrayGet", EffectImplementType.StaticOrHalfDynamicValueProvider)];
        var wrapper = (FullDynamicToStaticValueProviderWrapper)factory();
        wrapper.Parameters[ArrayGetProvider.ArrayKey] = getter;
        wrapper.Parameters[ArrayGetProvider.IndexKey] = 0;
        wrapper.Parameters[ArrayGetProvider.DefaultValueKey] = "";

        object? result = wrapper.GetGetter()();
        Assert.IsNull(result);
    }

    [TestMethod]
    public void VideoFramesSourceDecodesRealMp4ViaArrayGetInHalfDynamicGraph()
    {
        const string mp4Path = @"C:\Users\user\.gemini\antigravity\brain\86704607-4710-4f2f-ac7e-98dc61e89cfa\scratch\test.mp4";
        if (!Directory.Exists(TestFfmpegDir) || !File.Exists(mp4Path))
            Assert.Inconclusive("FFmpeg or scratch test.mp4 not present.");

        var videoProvider = new VideoFramesSourceProvider { Id = Guid.NewGuid(), Stage = EffectStage.Render };
        var arrayGetProvider = new ArrayGetProvider { Id = Guid.NewGuid(), Stage = EffectStage.Render };
        var outputProvider = new RenderOutputProvider { Id = Guid.NewGuid(), Stage = EffectStage.Render };

        var fpField = (StaticEffectArgumentField)videoProvider.Fields[VideoFramesSourceProvider.FilePathKey];
        fpField.Value = mp4Path;
        videoProvider.Fields = new Dictionary<string, IEffectArgumentField>
        {
            [VideoFramesSourceProvider.FilePathKey] = fpField,
        };
        arrayGetProvider.AnchorsBindingState[ArrayGetProvider.ArrayKey] =
            EffectProviderOutputExtensions.CreateOutputSourceId(videoProvider.Id, VideoFramesSourceProvider.FramesKey);
        arrayGetProvider.AnchorsBindingState[EffectProviderAnchorExtensions.OutputKey] =
            IEffectProvider.OutputAnchorGUID.ToString();

        var providers = new Dictionary<Guid, IEffectProvider>
        {
            [videoProvider.Id] = videoProvider,
            [arrayGetProvider.Id] = arrayGetProvider,
            [outputProvider.Id] = outputProvider,
        };

        var built = EffectBindingHelper.RebuildAllEffects(providers, null,
            extraData: new Dictionary<string, object> { [DynamicEffectCalculation.ModeKey] = "original" })!;
        var graph = built.Values.OfType<IRenderEffectPipeline>().Single();
        Assert.IsInstanceOfType<DynamicEffectGraph>(graph);

        using var source = PictureFP16.GenerateSolidColor(64, 64, Half.Zero, Half.Zero, Half.Zero, Half.One);
        var observed = new List<string>();
        EffectPipelineFrameResult result;
        try
        {
            result = graph.Evaluate(source, null, 20, 64, 64, 64, 64, new(0, 0, 64, 64, false),
                afterNode: (eff, val) => observed.Add($"{eff.TypeName}({eff.GetType().Name}) => {val?.GetType().Name ?? "null"} ({val})"));
        }
        catch (Exception ex)
        {
            Assert.Fail($"{ex.Message} || OBSERVED: {string.Join(" | ", observed)}");
            return;
        }
        Assert.IsInstanceOfType<IPicture<Half>>(result.Picture, string.Join(" | ", observed));
        Assert.AreEqual(64, result.Picture.Width);
        Assert.AreEqual(64, result.Picture.Height);
    }
}
