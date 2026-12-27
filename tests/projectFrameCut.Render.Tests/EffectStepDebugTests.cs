using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class EffectStepDebugTests
{
    [TestMethod]
    public async Task StepDebugUsesSessionTimelineAndReturnsRichInputsAndOutputs()
    {
        EnsureInternalPluginLoaded();
        using var dir = new TempDir();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var clipId = Guid.NewGuid();
        var providerId = Guid.NewGuid();
        var session = await client.OpenProjectAsync(new OpenProjectRequest
        {
            SessionId = Guid.NewGuid(),
            ProjectRoot = dir.Path,
            ProjectWidth = 128,
            ProjectHeight = 96,
            FrameRate = 30,
            TimelineJson = JsonSerializer.Serialize(new
            {
                Duration = 60,
                SoundTracks = Array.Empty<object>(),
                Clips = new object[]
                {
                    new
                    {
                        Id = clipId,
                        Name = "Solid",
                        FromPlugin = InternalPluginBase.InternalPluginBaseID,
                        ClipType = (int)ClipMode.SolidColorClip,
                        TypeName = "SolidColorClip",
                        StartFrame = 0,
                        Duration = 60,
                        LayerIndex = 0,
                        SubLayerIndex = 0,
                        TargetWidth = 128,
                        TargetHeight = 96,
                        OutputWidth = 128,
                        OutputHeight = 96,
                        UseFixedOutputSize = true,
                        R = 65535,
                        G = 16384,
                        B = 0,
                        A = 1.0f,
                        EffectProviders = new object[]
                        {
                            new
                            {
                                Id = providerId,
                                TypeName = "SplitPictureChannels",
                                Name = "Split",
                                Stage = (int)EffectStage.Render,
                                Enabled = true,
                                AnchorsBindingState = new Dictionary<string, string>
                                {
                                    [EffectProviderAnchorExtensions.InputKey] = IEffectProvider.InputAnchorGUID.ToString(),
                                },
                                Fields = new Dictionary<string, object>(),
                                MetaData = new Dictionary<string, object>(),
                            },
                        },
                    },
                },
            }),
        });

        var response = await client.RenderEffectBindingPreviewAsync(new EffectBindingPreviewRequest
        {
            SessionId = session.SessionId,
            ClipId = clipId,
            TimelineJson = "", // Verify fallback to session timeline
            FrameIndex = 0,
            Width = 0, // Verify fallback to session dimensions
            Height = 0,
            ProjectWidth = 0,
            ProjectHeight = 0,
            Stage = (int)EffectStage.Render,
            RecordSteps = true,
        });

        Assert.IsNull(response.Error, response.Error);
        Assert.AreEqual("Render", response.Stage);
        Assert.AreEqual(0u, response.FrameIndex);
        Assert.IsTrue(response.ElapsedMilliseconds >= 0);

        Assert.IsTrue(response.Sources.TryGetValue("input", out var inputSrc));
        Assert.AreEqual("Picture", inputSrc.ValueKind);
        Assert.AreEqual(128, inputSrc.ImageWidth);
        Assert.AreEqual(96, inputSrc.ImageHeight);
        Assert.IsNotEmpty(inputSrc.Png);

        Assert.IsTrue(response.Sources.TryGetValue("output", out var outputSrc));
        Assert.AreEqual("Picture", outputSrc.ValueKind);
        Assert.IsNotEmpty(outputSrc.Png);

        Assert.IsTrue(response.Sources.TryGetValue("position", out var posSrc));
        Assert.AreEqual("Position", posSrc.ValueKind);
        Assert.IsFalse(string.IsNullOrWhiteSpace(posSrc.JsonValue));

        var splitStep = response.Steps.FirstOrDefault(s => s.ProviderId == providerId);
        Assert.IsNotNull(splitStep, "Expected SplitPictureChannels step to be recorded.");
        Assert.AreEqual("SplitPictureChannels", splitStep.TypeName);
        Assert.AreEqual("Render", splitStep.Stage);
        Assert.IsFalse(splitStep.Inactive);
        Assert.IsNull(splitStep.Error);

        Assert.IsTrue(splitStep.Inputs.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var stepInput));
        Assert.AreEqual("Picture", stepInput.ValueKind);
        Assert.AreEqual(IEffectProvider.InputAnchorGUID.ToString(), stepInput.SourceId);
        Assert.IsNotEmpty(stepInput.Png, "Recorded step input should carry preview PNG bytes.");

        foreach (var port in new[] { "R", "G", "B", "A", "Brightness" })
        {
            Assert.IsTrue(splitStep.Outputs.TryGetValue(port, out var stepOut), $"Missing output '{port}'.");
            Assert.AreEqual("Picture", stepOut.ValueKind);
            Assert.IsFalse(stepOut.Inactive);
            Assert.IsNotEmpty(stepOut.Png);
        }
    }

    [TestMethod]
    public async Task StepDebugCompositionCapturesUnderAndImplicitClassicOverlayMixture()
    {
        EnsureInternalPluginLoaded();
        using var dir = new TempDir();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var lowerClipId = Guid.NewGuid();
        var upperClipId = Guid.NewGuid();
        var session = await client.OpenProjectAsync(new OpenProjectRequest
        {
            SessionId = Guid.NewGuid(),
            ProjectRoot = dir.Path,
            ProjectWidth = 128,
            ProjectHeight = 96,
            FrameRate = 30,
            TimelineJson = JsonSerializer.Serialize(new
            {
                Duration = 60,
                SoundTracks = Array.Empty<object>(),
                Clips = new object[]
                {
                    new
                    {
                        Id = lowerClipId,
                        Name = "Lower",
                        FromPlugin = InternalPluginBase.InternalPluginBaseID,
                        ClipType = (int)ClipMode.SolidColorClip,
                        TypeName = "SolidColorClip",
                        StartFrame = 0,
                        Duration = 60,
                        LayerIndex = 0,
                        SubLayerIndex = 0,
                        TargetWidth = 128,
                        TargetHeight = 96,
                        OutputWidth = 128,
                        OutputHeight = 96,
                        UseFixedOutputSize = true,
                        R = 0,
                        G = 0,
                        B = 65535,
                        A = 1.0f,
                    },
                    new
                    {
                        Id = upperClipId,
                        Name = "Upper",
                        FromPlugin = InternalPluginBase.InternalPluginBaseID,
                        ClipType = (int)ClipMode.SolidColorClip,
                        TypeName = "SolidColorClip",
                        StartFrame = 0,
                        Duration = 60,
                        LayerIndex = 1,
                        SubLayerIndex = 0,
                        TargetWidth = 64,
                        TargetHeight = 48,
                        OutputWidth = 64,
                        OutputHeight = 48,
                        UseFixedOutputSize = true,
                        R = 65535,
                        G = 0,
                        B = 0,
                        A = 1.0f,
                    },
                },
            }),
        });

        var response = await client.RenderEffectBindingPreviewAsync(new EffectBindingPreviewRequest
        {
            SessionId = session.SessionId,
            ClipId = upperClipId,
            TimelineJson = "",
            FrameIndex = 0,
            Stage = (int)EffectStage.Composition,
            RecordSteps = true,
        });

        Assert.IsNull(response.Error, response.Error);
        Assert.AreEqual("Composition", response.Stage);
        Assert.IsTrue(response.Sources.ContainsKey("input"));
        Assert.IsTrue(response.Sources.ContainsKey("under"));
        Assert.IsNotEmpty(response.Sources["under"].Png);
        Assert.IsTrue(response.Sources.ContainsKey("output"));

        var mixStep = response.Steps.FirstOrDefault(s => s.TypeName == "ClassicOverlayMixture");
        Assert.IsNotNull(mixStep, "Expected implicit ClassicOverlayMixture step to be recorded.");
        Assert.IsTrue(mixStep.Inputs.ContainsKey(projectFrameCut.Render.Compose.MixtureProviderBase.UpperInputKey));
        Assert.IsTrue(mixStep.Inputs.ContainsKey(projectFrameCut.Render.Compose.MixtureProviderBase.LowerInputKey));
        Assert.IsTrue(mixStep.Inputs.ContainsKey(projectFrameCut.Render.Compose.MixtureProviderBase.ContentPositionKey));
        Assert.IsTrue(mixStep.Inputs.ContainsKey("AccuracyMode"));
        Assert.IsNotEmpty(mixStep.Inputs[projectFrameCut.Render.Compose.MixtureProviderBase.UpperInputKey].Png);
        Assert.IsNotEmpty(mixStep.Inputs[projectFrameCut.Render.Compose.MixtureProviderBase.LowerInputKey].Png);
        Assert.IsTrue(mixStep.Outputs.ContainsKey(EffectProviderAnchorExtensions.OutputKey));
    }

    private static void EnsureInternalPluginLoaded()
    {
        if (!PluginManager.Inited)
            PluginManager.Init([new InternalPluginBase()]);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-stepdebug-test-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
