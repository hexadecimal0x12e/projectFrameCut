using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class EffectTryoutTests
{
    [TestMethod]
    public async Task CapabilitiesExposeRenderEffectTryout()
    {
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var caps = await client.GetCapabilitiesAsync();
        CollectionAssert.Contains(caps.Operations, nameof(RenderOperation.RenderEffectTryout));
    }

    [TestMethod]
    public async Task TryoutMultipleOutputProviderReturnsAllOutputsViaRpc()
    {
        EnsureInternalPluginLoaded();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var response = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            TypeName = "SplitPictureChannels",
            Width = 64,
            Height = 48,
            Inputs =
            {
                [EffectProviderAnchorExtensions.InputKey] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.PictureSolidColor,
                    TextValue = "#FF336699",
                },
            },
        });

        Assert.IsTrue(response.Success, response.Error);
        Assert.AreEqual("SplitPictureChannels", response.TypeName);
        foreach (var port in new[] { "R", "G", "B", "A", "Brightness" })
        {
            Assert.IsTrue(response.Outputs.TryGetValue(port, out var output), $"Missing output '{port}'.");
            Assert.IsFalse(output.Inactive, $"Output '{port}' should be active.");
            Assert.AreEqual("Picture", output.ValueKind);
            Assert.AreEqual(64, output.ImageWidth);
            Assert.AreEqual(48, output.ImageHeight);
            Assert.IsNotEmpty(output.Png, $"Output '{port}' should contain PNG bytes.");
        }
    }

    [TestMethod]
    public async Task TryoutConditionComputeNodeReportsActiveAndInactiveOutputs()
    {
        EnsureInternalPluginLoaded();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var responseTrue = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            TypeName = "ConditionComputeNode",
            Inputs =
            {
                [EffectProviderAnchorExtensions.InputKey] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Value,
                    JsonValue = "42",
                },
                ["Condition"] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Value,
                    JsonValue = "true",
                },
            },
        });

        Assert.IsTrue(responseTrue.Success, responseTrue.Error);
        Assert.IsTrue(responseTrue.Outputs.ContainsKey("True"));
        Assert.IsTrue(responseTrue.Outputs.ContainsKey("False"));
        Assert.IsFalse(responseTrue.Outputs["True"].Inactive);
        Assert.AreEqual("42", responseTrue.Outputs["True"].Text);
        Assert.IsTrue(responseTrue.Outputs["False"].Inactive);

        var responseFalse = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            TypeName = "ConditionComputeNode",
            Inputs =
            {
                [EffectProviderAnchorExtensions.InputKey] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Value,
                    JsonValue = "99",
                },
                ["Condition"] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Value,
                    JsonValue = "false",
                },
            },
        });

        Assert.IsTrue(responseFalse.Success, responseFalse.Error);
        Assert.IsTrue(responseFalse.Outputs["True"].Inactive);
        Assert.IsFalse(responseFalse.Outputs["False"].Inactive);
        Assert.AreEqual("99", responseFalse.Outputs["False"].Text);
    }

    [TestMethod]
    public async Task TryoutFallbackNodeHonorsInactiveInput()
    {
        EnsureInternalPluginLoaded();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var response = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            TypeName = "IsUpstreamAvailableOrDefault",
            Inputs =
            {
                [EffectProviderAnchorExtensions.InputKey] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Inactive,
                },
                ["DefaultValue"] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.Value,
                    JsonValue = "123",
                },
            },
        });

        Assert.IsTrue(response.Success, response.Error);
        var output = response.Outputs.Values.Single();
        Assert.IsFalse(output.Inactive);
        Assert.AreEqual("123", output.Text);
    }

    [TestMethod]
    public async Task TryoutProviderJsonPreservesConfiguredFieldsAndOverridesInputs()
    {
        EnsureInternalPluginLoaded();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var provider = EffectHelper.EffectsProviderEnum["IntArithmeticAdd"]();
        provider.Fields = new Dictionary<string, IEffectArgumentField>(provider.Fields)
        {
            ["A"] = new StaticEffectArgumentField(10, EffectArgumentFieldType.Integer),
            ["B"] = new StaticEffectArgumentField(5, EffectArgumentFieldType.Integer),
        };
        var providerJson = JsonSerializer.Serialize(EffectBindingHelper.SerializeProvider(provider));

        var first = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            ProviderJson = providerJson,
        });
        Assert.IsTrue(first.Success, first.Error);
        Assert.AreEqual("15", first.Outputs.Values.Single().Text);

        var overridden = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            ProviderJson = providerJson,
            Inputs =
            {
                ["B"] = new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, JsonValue = "25" },
            },
        });
        Assert.IsTrue(overridden.Success, overridden.Error);
        Assert.AreEqual("35", overridden.Outputs.Values.Single().Text);
    }

    [TestMethod]
    public async Task TryoutClipFrameInputWorksWithOpenSession()
    {
        EnsureInternalPluginLoaded();
        using var dir = new TempDir();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var clipId = Guid.NewGuid();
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
                        G = 0,
                        B = 0,
                        A = 1.0f,
                    },
                },
            }),
        });

        var response = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            SessionId = session.SessionId,
            TypeName = "SplitPictureChannels",
            Width = 64,
            Height = 48,
            Inputs =
            {
                [EffectProviderAnchorExtensions.InputKey] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.ClipFrame,
                    ClipId = clipId,
                    FrameIndex = 0,
                },
            },
        });

        Assert.IsTrue(response.Success, response.Error);
        Assert.AreEqual(64, response.Outputs["R"].ImageWidth);
        Assert.AreEqual(48, response.Outputs["R"].ImageHeight);
        Assert.IsNotEmpty(response.Outputs["R"].Png);
    }

    [TestMethod]
    public void TryoutCropHandlesHwAccelPictureLargerThanPreviewLimit()
    {
        EnsureInternalPluginLoaded();
        var clipId = Guid.NewGuid();
        var context = new FakeHwPictureContext();
        var response = EffectTryoutRunner.Run(new EffectTryoutRequest
        {
            TypeName = "Crop",
            Width = 320,
            Height = 240,
            MaxPreviewDimension = 128,
            Inputs =
            {
                [EffectProviderAnchorExtensions.InputKey] = new EffectTryoutInput
                {
                    Kind = EffectTryoutInputKind.ClipFrame,
                    ClipId = clipId,
                    FrameIndex = 0,
                },
                ["Width"] = new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, JsonValue = "200" },
                ["Height"] = new EffectTryoutInput { Kind = EffectTryoutInputKind.Value, JsonValue = "150" },
            },
        }, new EffectTryoutOptions
        {
            ClipFrameResolver = (_, _, width, height) => context.Upload(PictureFP16.GenerateSolidColor(width, height, Half.One, Half.Zero, Half.Zero, Half.One)),
        });

        Assert.IsTrue(response.Success, response.Error);
        Assert.IsTrue(response.Inputs.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var input));
        Assert.IsNotEmpty(input.Png);
        Assert.IsTrue(response.Outputs.TryGetValue(EffectProviderAnchorExtensions.OutputKey, out var output));
        Assert.AreEqual("Picture", output.ValueKind);
        Assert.AreEqual(200, output.ImageWidth);
        Assert.AreEqual(150, output.ImageHeight);
        Assert.IsNotEmpty(output.Png);
        Assert.IsGreaterThan(0, context.Resizes);
        Assert.IsGreaterThan(0, context.Downloads);
    }

    private sealed class FakeHwPictureContext : IHwAccelPictureContext, IHwAccelPictureGeometry
    {
        public int Resizes { get; private set; }
        public int Downloads { get; private set; }
        public IDisposable Retain() => this;
        public IHwAccelPicture Upload(IPicture source) => new FakeHwPicture(this, EffectPictureProcessing.Copy(source));
        public IHwAccelPicture Resize(IHwAccelPicture source, int width, int height, bool preserveAspect)
        {
            Resizes++;
            var backing = ((FakeHwPicture)source).Backing;
            return new FakeHwPicture(this, EffectPictureProcessing.Resize(backing, width, height, preserveAspect));
        }
        public IHwAccelPicture Opacity(IHwAccelPicture source, Half opacity) => throw new NotSupportedException();
        public IHwAccelPicture Rotate(IHwAccelPicture source, float angle, bool expandCanvas) => throw new NotSupportedException();
        public IHwAccelPicture ToHdr(IHwAccelPicture source, int brightness) => throw new NotSupportedException();
        public void RecordDownload() => Downloads++;
        public void Dispose() { }
    }

    private sealed class FakeHwPicture(FakeHwPictureContext context, IPicture backing) : IHwAccelPicture
    {
        public IPicture Backing { get; } = backing;
        public IHwAccelPictureContext Context => context;
        public object ContentIdentity => Backing;
        public int Width { get => Backing.Width; set => throw new NotSupportedException(); }
        public int Height { get => Backing.Height; set => throw new NotSupportedException(); }
        public int Pixels { get => Backing.Pixels; set => throw new NotSupportedException(); }
        public IPicture.PicturePixelMode BitPerPixel => Backing.BitPerPixel;
        public bool HasAlphaChannel { get => Backing.HasAlphaChannel; set => Backing.HasAlphaChannel = value; }
        public bool IsHdr => false;
        public Half MaximumBrightness => (Half)203;
        public string Tag { get => Backing.Tag; set => Backing.Tag = value; }
        public List<PictureProcessStack> ProcessStack { get => Backing.ProcessStack; set => Backing.ProcessStack = value; }
        public bool CanBeDisposed { get; set; } = true;
        public bool Disposed { get; private set; }
        public IHwAccelPicture Retain() => new FakeHwPicture(context, EffectPictureProcessing.Copy(Backing));
        public IPicture Download()
        {
            context.RecordDownload();
            return EffectPictureProcessing.Copy(Backing);
        }
        public IPicture ToBitPerPixel(IPicture.PicturePixelMode bits) => bits == BitPerPixel ? Retain() : Backing.ToBitPerPixel(bits);
        public object? GetSpecificChannel(IPicture.ChannelId id) => throw new NotSupportedException();
        public ulong GetUniqueID() => Backing.GetUniqueID();
        public string GetDiagnosticsInfo() => "FakeHwPicture";
        public void Dispose() => Dispose(false, false);
        public void Dispose(bool force = false, bool appendDisposedProcessStack = true)
        {
            if (Disposed || (!force && !CanBeDisposed)) return;
            Disposed = true;
            Backing.Dispose();
        }
    }

    [TestMethod]
    public async Task TryoutUnknownProviderReturnsErrorResponse()
    {
        EnsureInternalPluginLoaded();
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service));

        var response = await client.RenderEffectTryoutAsync(new EffectTryoutRequest
        {
            TypeName = "NonExistentEffectProvider_XYZ",
        });

        Assert.IsFalse(response.Success);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.Error));
    }

    private static void EnsureInternalPluginLoaded()
    {
        if (!PluginManager.Inited)
            PluginManager.Init([new InternalPluginBase()]);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-tryout-test-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
