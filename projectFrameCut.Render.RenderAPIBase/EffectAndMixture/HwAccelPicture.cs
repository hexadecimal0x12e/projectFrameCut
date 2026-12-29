using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
/// <summary>A device image snapshot. Retained handles share pixels and are disposed independently.</summary>
public interface IHwAccelPicture : IPicture
{
    IHwAccelPictureContext Context { get; }

    object ContentIdentity { get; }

    bool IsHdr { get; }

    Half MaximumBrightness { get; }

    IHwAccelPicture Retain();
    IPicture Download();
}

public interface IHwAccelPictureContext : IDisposable
{
    IDisposable Retain();
    IHwAccelPicture Upload(IPicture source);
}

/// <summary>Downloads linear scRGB as little-endian, premultiplied RGBA FP16.</summary>
public interface IHwAccelPictureScRgb
{
    byte[] DownloadScRgb(IHwAccelPicture source, Func<int, byte[]>? allocatePixels = null);
}

public interface IHwAccelPictureGeometry
{
    IHwAccelPicture Resize(IHwAccelPicture source, int width, int height, bool preserveAspect);
    IHwAccelPicture Rotate(IHwAccelPicture source, float angle, bool expandCanvas);
    IHwAccelPicture Opacity(IHwAccelPicture source, Half opacity);
    IHwAccelPicture ToHdr(IHwAccelPicture source, int brightness);
}

public interface IHwAccelPictureEffect : IEffect
{
    IHwAccelPicture RenderHwAccel(IHwAccelPicture source, EffectExecutionContext context);
}

public interface IHwAccelMixture : IMixture
{
    IHwAccelPicture MixHwAccel(IHwAccelPicture? basePicture, IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode pixelMode, int targetWidth, int targetHeight);

    IHwAccelPicture MixHwAccel(IHwAccelPicture bottom, IHwAccelPicture top, IPicture.PicturePixelMode pixelMode, int x, int y, int width, int height)
        => MixHwAccel(bottom, [new MixtureLayer(top, new projectFrameCut.Shared.ClipPositionTuple(x, y, top.Width, top.Height, false))], pixelMode, width, height);
}

public interface IHwAccelTransform : ITransform
{
    IHwAccelPicture RenderHwAccel(IHwAccelPicture left, IHwAccelPicture? right, float progress, TransformSide side, int width, int height);
}

/// <summary>Owns uploads and a device context for one frame, including parallel clip jobs.</summary>
public sealed class HwAccelPictureScope : IDisposable
{
    private static readonly AsyncLocal<HwAccelPictureScope?> current = new();
    private readonly object gate = new();
    private readonly Dictionary<object, IHwAccelPicture> uploads = new();
    private readonly HwAccelPictureSession? session;
    public HwAccelPictureScope() : this(null) { }
    public HwAccelPictureScope(HwAccelPictureSession? session) => this.session = session;
    private readonly Dictionary<IHwAccelPictureContext, IDisposable> contexts = new(ReferenceEqualityComparer.Instance);
    private IHwAccelPictureContext? context;
    private bool disposed;
    public static Func<IHwAccelPictureContext>? CreateContext { get; set; }
    public static HwAccelPictureScope? Current => current.Value;

    public IDisposable Enter()
    {
        var previous = current.Value;
        current.Value = this;
        return new Entry(previous);
    }

    private sealed class Entry(HwAccelPictureScope? previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }

    public IHwAccelPicture Upload(IPicture source)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (source is IHwAccelPicture gpu)
            {
                if (context is null) UseContext(gpu);
                return ReferenceEquals(gpu.Context, context) ? gpu.Retain() : context!.Upload(source);
            }

            if (context is null)
            {
                context = session?.GetContext() ?? (CreateContext ?? throw new NotSupportedException("No hardware picture backend is available."))();
                contexts.Add(context, session is null ? context : context.Retain());
            }
            if (session is not null) return session.Upload(context, source);
            if ((source as ISharedPicture)?.ContentIdentity is not { } identity)
                return context.Upload(source);
            var key = (identity, source.Width, source.Height, source.BitPerPixel, source.HasAlphaChannel,
                source is IHDRPicture<Half> or IHDRPicture<ushort>, (source as IHDRPicture<Half>)?.MaximumBrightness ?? (source as IHDRPicture<ushort>)?.MaximumBrightness ?? (Half)203);
            if (uploads.TryGetValue(key, out var cached))
            {
                var retained = cached.Retain();
                retained.Tag = source.Tag;
                retained.ProcessStack = source.ProcessStack.ToList();
                return retained;
            }
            var picture = context.Upload(source);
            uploads.Add(key, picture);
            return picture.Retain();
        }
    }

    internal void UseContext(IHwAccelPicture picture)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            context ??= session?.GetContext() ?? picture.Context;
            if (!contexts.ContainsKey(context))
                contexts.Add(context, context.Retain());
        }
    }

    public void Complete()
    {
        lock (gate)
            foreach (var c in contexts.Keys)
                if (c is IHwAccelPictureResources resources) resources.Complete();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            foreach (var picture in uploads.Values)
            {
                try
                {
                    picture.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Release hardware picture upload", nameof(HwAccelPictureScope));
                }
            }

            uploads.Clear();
            session?.ReleaseUnusedUploads();
            foreach (var lease in contexts.Values)
            {
                try
                {
                    lease.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Release hardware picture context", nameof(HwAccelPictureScope));
                }
            }

            contexts.Clear();
        }
    }
}

public static class EffectPictureProcessing
{
    public static IPicture RequireFP16(IPicture picture, string owner)
    {
        if (picture is IPicture<Half> || picture is IHwAccelPicture { BitPerPixel: var mode } && mode == IPicture.PicturePixelMode.Float16Picture) return picture;
        throw new NotSupportedException($"{owner} returned integer picture {picture.GetType().Name}; rendering requires FP16.");
    }
    public static IPicture Copy(IPicture picture)
    {
        if (picture is IHwAccelPicture gpu)
            return gpu.Retain();
        if (picture is ISharedPicture shared) return shared.Snapshot();
        if (picture is not IHDRPicture<ushort> hdr)
            return picture.Clone();
        using var copy = picture.Clone();
        return new HDRPicture16bpp((IPicture<ushort>)copy, true)
        {
            Brightness = hdr.Brightness.ToArray(),
            MaximumBrightness = hdr.MaximumBrightness,
            HasAlphaChannel = copy.HasAlphaChannel,
            Tag = copy.Tag,
            ProcessStack = copy.ProcessStack,
        };
    }

    public static IPicture Materialize(IPicture picture) => picture is IHwAccelPicture gpu ? gpu.Download() : picture;
    private static IHwAccelPicture Track(IHwAccelPicture picture, IHwAccelPicture? input = null, IHwAccelPicture? second = null)
    {
        if (ReferenceEquals(picture, input) || ReferenceEquals(picture, second))
            picture = picture.Retain();
        HwAccelPictureScope.Current?.UseContext(picture);
        return picture;
    }

    public static IPicture Resize(IPicture source, int width, int height, bool preserveAspect)
    {
        if (source is IHwAccelPicture gpu && gpu.Context is IHwAccelPictureGeometry geometry)
            return geometry.Resize(gpu, width, height, preserveAspect);
        var picture = Materialize(source);
        try
        {
            return PictureResizer.Default.Resize(picture, width, height, preserveAspect);
        }
        finally
        {
            if (!ReferenceEquals(picture, source))
                picture.Dispose();
        }
    }

    public static IPicture ToHdr(IPicture source, int brightness)
    {
        if (source is IHwAccelPicture gpu && gpu.Context is IHwAccelPictureGeometry geometry)
            return geometry.ToHdr(gpu, brightness);
        var picture = Materialize(source);
        try
        {
            return picture is IPicture<Half> fp ? HDRPictureFP16.ToHDRPictureBySignal(fp, brightness) : HDRPicture16bpp.ToHDRPictureBySignal(picture, brightness);
        }
        finally
        {
            if (!ReferenceEquals(picture, source))
                picture.Dispose();
        }
    }

    public static IHwAccelPicture Upload(IPicture source)
    {
        if (HwAccelPictureScope.Current is { } scope)
            return scope.Upload(source);
        if (source is IHwAccelPicture gpu)
            return gpu.Retain();
        using var context = (HwAccelPictureScope.CreateContext ?? throw new NotSupportedException("No hardware picture backend is available."))();
        return context.Upload(source);
    }

    public static IPicture Render(IEffect effect, IPicture source, int width, int height, float progress = 0)
    {
        if (effect is IHwAccelPictureEffect accelerated)
        {
            using var input = Upload(source);
            return Track(accelerated.RenderHwAccel(input, new() { Input = input, Progress = progress, TargetWidth = width, TargetHeight = height, RelativeWidth = effect.RelativeWidth, RelativeHeight = effect.RelativeHeight, CancellationToken = ValueProviderFrameContext.CancellationToken, }), input);
        }

        var picture = Materialize(source);
        try
        {
            var result = effect is IContinuousEffect continuous ? continuous.Render(picture, progress, width, height) : effect is IColorAdjustEffect color ? color.Process(picture) : ((INormalEffect)effect).Render(picture, width, height);
            RequireFP16(result, $"Plugin {effect.FromPlugin}, effect {effect.TypeName}/{effect.Id}");
            if (ReferenceEquals(result, picture))
                picture = null !;
            return result;
        }
        catch (InvalidCastException ex) when (source is IPicture<Half>)
        {
            throw new NotSupportedException($"Plugin {effect.FromPlugin}, effect {effect.TypeName}/{effect.Id} cannot process FP16 pictures.", ex);
        }
        finally
        {
            if (!ReferenceEquals(source, picture))
                picture?.Dispose();
        }
    }

    public static IPicture Mix(IMixture mixture, IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode pixelMode, int targetWidth, int targetHeight)
        => Mix(mixture, null, layers, pixelMode, targetWidth, targetHeight);

    public static IPicture Mix(IMixture mixture, IPicture? basePicture, IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode pixelMode, int targetWidth, int targetHeight)
    {
        if (mixture is IHwAccelMixture accelerated)
        {
            int totalCount = (basePicture is null ? 0 : 1) + layers.Count;
            int residentCount = (basePicture is IHwAccelPicture ? 1 : 0);
            for (int i = 0; i < layers.Count; i++)
                if (layers[i].Picture is IHwAccelPicture) residentCount++;

            bool useGpu = HwAccelPictureScope.Current is not null || totalCount == 0 || residentCount * 2 >= totalCount;
            if (useGpu)
            {
                var temporary = new List<IHwAccelPicture>();
                IHwAccelPicture? gpuBase = null;
                IHwAccelPicture? gpuResult = null;
                try
                {
                    if (basePicture is not null)
                    {
                        gpuBase = Upload(basePicture);
                        if (!ReferenceEquals(gpuBase, basePicture)) temporary.Add(gpuBase);
                    }
                    // Keep existing IHwAccelPicture layers untouched without downloading them.
                    var gpuLayers = new MixtureLayer[layers.Count];
                    for (int i = 0; i < layers.Count; i++)
                    {
                        var layer = layers[i];
                        var gpuLayer = Upload(layer.Picture);
                        if (!ReferenceEquals(gpuLayer, layer.Picture)) temporary.Add(gpuLayer);
                        gpuLayers[i] = new MixtureLayer(gpuLayer, layer.Position, layer.PreserveAspect);
                    }
                    gpuResult = accelerated.MixHwAccel(gpuBase, gpuLayers, pixelMode, targetWidth, targetHeight);
                    return Track(gpuResult, gpuBase);
                }
                finally
                {
                    foreach (var temp in temporary)
                        if (!ReferenceEquals(temp, gpuResult)) temp.Dispose();
                }
            }
        }

        if (mixture.AcceptsHwAccelPictures)
            return mixture.Mix(basePicture, layers, pixelMode, targetWidth, targetHeight);

        var cpuBase = basePicture is null ? null : Materialize(basePicture);
        var cpuLayers = new MixtureLayer[layers.Count];
        var cpuTemps = new List<IPicture>();
        if (cpuBase is not null && !ReferenceEquals(cpuBase, basePicture)) cpuTemps.Add(cpuBase);
        IPicture? result = null;
        try
        {
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                var mat = Materialize(layer.Picture);
                if (!ReferenceEquals(mat, layer.Picture)) cpuTemps.Add(mat);
                cpuLayers[i] = new MixtureLayer(mat, layer.Position, layer.PreserveAspect);
            }
            return result = RequireFP16(mixture.Mix(cpuBase, cpuLayers, pixelMode, targetWidth, targetHeight),
                $"Plugin {mixture.FromPlugin}, mixture {mixture.TypeName}/{mixture.Id}");
        }
        finally
        {
            foreach (var temp in cpuTemps)
                if (!ReferenceEquals(temp, result)) temp.Dispose();
        }
    }

    public static IPicture Mix(IMixture mixture, IPicture bottom, IPicture top, IPicture.PicturePixelMode pixelMode, int x, int y, int width, int height)
        => Mix(mixture, bottom, [new MixtureLayer(top, new projectFrameCut.Shared.ClipPositionTuple(x, y, top.Width, top.Height, false))], pixelMode, width, height);

    public static IPicture Transform(ITransform transform, IPicture left, IPicture? right, float progress, TransformSide side, int width, int height)
    {
        if (transform is IHwAccelTransform accelerated)
        {
            using var a = Upload(left);
            using var b = right is null ? null : Upload(right);
            return Track(accelerated.RenderHwAccel(a, b, progress, side, width, height), a, b);
        }

        var aCpu = Materialize(left);
        var bCpu = right is null ? null : Materialize(right);
        IPicture? result = null;
        try
        {
            return result = RequireFP16(transform.Render(aCpu, bCpu, progress, side, width, height), $"Plugin {transform.FromPlugin}, transform {transform.TypeName}/{transform.Id}");
        }
        finally
        {
            if (!ReferenceEquals(aCpu, left) && !ReferenceEquals(aCpu, result))
                aCpu.Dispose();
            if (!ReferenceEquals(bCpu, right) && !ReferenceEquals(bCpu, result))
                bCpu?.Dispose();
        }
    }

    public static object? Compute(IEffect effect, EffectExecutionContext context, IReadOnlyDictionary<string, object?>? bindings = null)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        bool hardware = effect is IHwAccelPictureEffect && context.Input is IPicture && !effect.IsPictureTransportBoundary;
        bool passthrough = !effect.IsPictureTransportBoundary && (effect.AcceptsHwAccelPictures || effect is IClipPositionProvider or IContinuousClipPositionProvider);
        var temporary = new List<IPicture>();
        var uploads = new Dictionary<IPicture, IPicture>(ReferenceEqualityComparer.Instance);
        var downloads = new Dictionary<IPicture, IPicture>(ReferenceEqualityComparer.Instance);
        object? ConvertValue(object? value, EffectArgumentFieldType type = EffectArgumentFieldType.Unknown)
        {
            bool upload = !effect.IsPictureTransportBoundary && (hardware || type.IsHwAccelPicture());
            if (value is not IPicture picture || !upload && (passthrough || picture is not IHwAccelPicture))
                return value;
            var converted = upload ? uploads : downloads;
            if (converted.TryGetValue(picture, out var cached))
                return cached;
            var convertedPicture = upload ? Upload(picture) : Materialize(picture);
            if (!ReferenceEquals(convertedPicture, picture))
                temporary.Add(convertedPicture);
            converted[picture] = convertedPicture;
            return convertedPicture;
        }

        object? ConvertBinding(string key, object? value) => value is IPicture picture && uploads.TryGetValue(picture, out var uploaded) ? uploaded : ConvertValue(value, context.InputTypes.GetValueOrDefault(key));
        object? result = null;
        var previous = IRenderContext.CurrentFrameBuffer;
        try
        {
            var input = ConvertValue(context.Input, context.InputTypes.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey));
            var parameters = context.Parameters.ToDictionary(p => p.Key, p => ConvertValue(p.Value, context.InputTypes.GetValueOrDefault(p.Key)));
            using var scope = ValueProviderFrameContext.PushValues((bindings ?? new Dictionary<string, object?>()).ToDictionary(p => p.Key, p => ConvertBinding(p.Key, p.Value)));
            var invocation = new EffectExecutionContext
            {
                Input = input,
                Parameters = parameters,
                Clip = context.Clip,
                FrameIndex = context.FrameIndex,
                AudioSampleIndex = context.AudioSampleIndex,
                Progress = context.Progress,
                ClipProgress = context.ClipProgress,
                TargetWidth = context.TargetWidth,
                TargetHeight = context.TargetHeight,
                RelativeWidth = context.RelativeWidth,
                RelativeHeight = context.RelativeHeight,
                CancellationToken = context.CancellationToken,
                InputTypes = context.InputTypes,
                OutputTypes = context.OutputTypes,
                OutputContracts = context.OutputContracts,
                PicturesPrepared = true,
            };
            IRenderContext.CurrentFrameBuffer = input as IPicture;
            result = hardware ? ((IHwAccelPictureEffect)effect).RenderHwAccel((IHwAccelPicture)input!, invocation) : effect is IMultipleOutputEffect multiple ? multiple.ComputeOutputs(invocation) : effect.Compute(invocation);
            if (result is IPicture output) RequireFP16(output, $"Plugin {effect.FromPlugin}, effect {effect.TypeName}/{effect.Id}");
            if (result is IReadOnlyDictionary<string, object?> pictureOutputs)
                foreach (var outputValue in pictureOutputs.Values.OfType<IPicture>()) RequireFP16(outputValue, $"Plugin {effect.FromPlugin}, effect {effect.TypeName}/{effect.Id}");
            if (result is IHwAccelPicture gpu)
                Track(gpu);
            return result;
        }
        catch (InvalidCastException ex) when (context.Input is IPicture<Half> || context.Parameters.Values.Any(v => v is IPicture<Half>))
        {
            throw new NotSupportedException($"Plugin {effect.FromPlugin}, effect {effect.TypeName}/{effect.Id} cannot process FP16 pictures.", ex);
        }
        finally
        {
            IRenderContext.CurrentFrameBuffer = previous;
            foreach (var picture in temporary)
                if (!ReferenceEquals(picture, result) && !(result is IReadOnlyDictionary<string, object?> outputs && outputs.Values.Any(v => ReferenceEquals(v, picture))))
                    picture.Dispose();
        }
    }
}
