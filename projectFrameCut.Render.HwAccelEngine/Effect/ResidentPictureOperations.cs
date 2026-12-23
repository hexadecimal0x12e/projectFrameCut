using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.HwAccelEngine.Effect;
internal enum ResidentOperation
{
    Convert,
    Resize,
    Crop,
    Rotation,
    Flip,
    BlurHorizontal,
    BlurVertical,
    Sharpen,
    Vignette,
    Opacity,
    ColorAdjustment,
    RemoveColor,
    Mixture,
    Crossfade,
    Hdr,
    Place,
    CompositeLayer,
    CompositeBatch,
}

internal static class ResidentPictureOperations
{
    internal static ResidentPicture Own(IHwAccelPicture source)
    {
        if (source is ResidentPicture picture)
            return (ResidentPicture)picture.Retain();
        using var context = CreateContext();
        return (ResidentPicture)context.Upload(source);
    }

    internal static ResidentPictureContext CreateContext()
    {
        try
        {
#if ANDROID_WORKER
            return projectFrameCut.Platforms.Headless.AndroidGpu.AndroidWorkerExecutionHelper.CreateResidentPictureContext();
#elif WINDOWS || LINUX || HEADLESS
            return new ILGPUResidentPictureContext();
#elif ANDROID
            return Platforms.Android.AndroidExecutionHelper.UseVulkanBackend
                ? new Platforms.Android.Native.HeadlessVulkanResidentPictureContext()
                : new Platforms.Android.Native.HeadlessOpenGLResidentPictureContext();
#elif IOS || MACCATALYST
            return new Platforms.iOS.MetalResidentPictureContext();
#else
            throw new PlatformNotSupportedException("No hardware picture backend is available.");
#endif
        }
        catch (Exception ex)
        {
            projectFrameCut.Shared.Logger.Log(ex, "Initialize hardware picture context", "HwAccelEngine");
            throw;
        }
    }

    internal static ResidentPicture Run(IHwAccelPicture source, ResidentOperation operation, float[] args, int? width = null, int? height = null, bool? alpha = null)
    {
        using var input = Own(source);
        return input.Storage.Context.Run(input, operation, width ?? input.Width, height ?? input.Height, args, alpha);
    }

    internal static ResidentPicture Resize(IHwAccelPicture source, int width, int height, bool preserveAspect)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (preserveAspect)
        {
            if ((double)source.Width / source.Height > (double)width / height)
                height = Math.Max(1, (int)Math.Round((double)width * source.Height / source.Width, MidpointRounding.AwayFromZero));
            else
                width = Math.Max(1, (int)Math.Round((double)height * source.Width / source.Height, MidpointRounding.AwayFromZero));
        }

        return width == source.Width && height == source.Height ? Own(source) : Run(source, ResidentOperation.Resize, [], width, height);
    }

    internal static ResidentPicture Rotate(IHwAccelPicture source, float angle, bool expand, bool pixelCenters = false)
    {
        float a = angle * MathF.PI / 180, cos = MathF.Cos(a), sin = MathF.Sin(a);
        if (pixelCenters)
        {
            cos = (float)Math.Cos(angle * Math.PI / 180);
            sin = (float)Math.Sin(angle * Math.PI / 180);
            if (Math.Abs(cos) < 1e-10)
                cos = 0;
            if (Math.Abs(sin) < 1e-10)
                sin = 0;
        }

        int width = expand ? (int)MathF.Ceiling(source.Width * MathF.Abs(cos) + source.Height * MathF.Abs(sin)) : source.Width;
        int height = expand ? (int)MathF.Ceiling(source.Width * MathF.Abs(sin) + source.Height * MathF.Abs(cos)) : source.Height;
        return Run(source, ResidentOperation.Rotation, [cos, sin, pixelCenters ? 0.5f : 0], width, height);
    }

    internal static ResidentPicture Crop(IHwAccelPicture source, int x, int y, int width, int height, float angle)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (x < source.Width && y < source.Height && (long)x + width > 0 && (long)y + height > 0)
        {
            var rect = projectFrameCut.Render.Effect.CropEffectShared.BuildSafeCropRect(x, y, width, height, source.Width, source.Height);
            x = rect.X;
            y = rect.Y;
            width = rect.Width;
            height = rect.Height;
        }

        float a = angle * MathF.PI / 180;
        return Run(source, ResidentOperation.Crop, [x, y, MathF.Cos(a), MathF.Sin(a)], width, height, source.HasAlphaChannel || Math.Abs(angle) > float.Epsilon || x >= source.Width || y >= source.Height || x + width <= 0 || y + height <= 0);
    }

    internal static ResidentPicture Mix(IHwAccelPicture bottom, IHwAccelPicture top, int mode, int bits, int x, int y, int width, int height, bool approximate = false)
    {
        using var a = Own(bottom);
        using var b = (ResidentPicture)a.Context.Upload(top);
        Half peak = a.IsHdr ? b.IsHdr ? Half.Max(a.MaximumBrightness, b.MaximumBrightness) : a.MaximumBrightness : b.IsHdr ? b.MaximumBrightness : (Half)1000;
        bool alpha = a.HasAlphaChannel || b.HasAlphaChannel || a.Width != width || a.Height != height;
        return a.Storage.Context.Run(a, ResidentOperation.Mixture, width, height, [x, y, mode, approximate ? 1 : 0], alpha, bits, (a.IsHdr || b.IsHdr), peak, b);
    }

    internal static ResidentPicture MixBatch(IHwAccelPicture? basePicture, IReadOnlyList<MixtureLayer> layers, int mode, int bits, int targetWidth, int targetHeight, bool approximate = false)
    {
        if (targetWidth <= 0 || targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetWidth));

        // Choose dominant ResidentPictureContext without downloading any GPU picture.
        ResidentPictureContext? dominant = (basePicture as ResidentPicture)?.Storage.Context;
        if (dominant is null)
        {
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i].Picture is ResidentPicture rp)
                {
                    dominant = rp.Storage.Context;
                    break;
                }
            }
        }
        bool ownsDominant = dominant is null;
        dominant ??= CreateContext();
        try
        {
            using var baseResident = basePicture is null ? null : (ResidentPicture)dominant.Upload(basePicture);
            var resolved = new List<(ResidentPicture Picture, int DestX, int DestY, int DestW, int DestH, float Cos, float Sin, float Opacity, int MinX, int MinY, int MaxX, int MaxY, bool Transformed, bool Opaque)>(layers.Count);
            var uploaded = new List<ResidentPicture>(layers.Count);
            try
            {
                bool anyHdr = baseResident?.IsHdr == true;
                Half maxPeak = baseResident?.IsHdr == true ? baseResident.MaximumBrightness : (Half)203;

                for (int i = 0; i < layers.Count; i++)
                {
                    var layer = layers[i];
                    var pos = layer.Position;
                    float opacity = float.IsNaN(pos.Opacity) ? 1f : Math.Clamp(pos.Opacity, 0f, 1f);
                    if (opacity <= 0f) continue;

                    var pic = (ResidentPicture)dominant.Upload(layer.Picture);
                    uploaded.Add(pic);

                    int destW = pos.TargetWidth > 0 ? pos.TargetWidth : pic.Width;
                    int destH = pos.TargetHeight > 0 ? pos.TargetHeight : pic.Height;
                    if (layer.PreserveAspect && pos.TargetWidth > 0 && pos.TargetHeight > 0)
                    {
                        if ((double)pic.Width / pic.Height > (double)destW / destH)
                            destH = Math.Max(1, (int)Math.Round((double)destW * pic.Height / pic.Width, MidpointRounding.AwayFromZero));
                        else
                            destW = Math.Max(1, (int)Math.Round((double)destH * pic.Width / pic.Height, MidpointRounding.AwayFromZero));
                    }
                    if (destW <= 0 || destH <= 0) continue;

                    float angle = float.IsFinite(pos.Rotation) ? pos.Rotation % 360f : 0f;
                    if (angle < 0f) angle += 360f;
                    double rad = angle * Math.PI / 180d;
                    float cos = (float)Math.Cos(rad);
                    float sin = (float)Math.Sin(rad);
                    if (Math.Abs(cos) < 1e-10f) cos = 0f;
                    if (Math.Abs(sin) < 1e-10f) sin = 0f;
                    bool rotated = Math.Abs(angle) >= 0.0001f;
                    bool scaled = destW != pic.Width || destH != pic.Height;
                    bool transformed = rotated || scaled;

                    int minX, minY, maxX, maxY;
                    if (!rotated)
                    {
                        minX = Math.Clamp(pos.TargetX, 0, targetWidth);
                        minY = Math.Clamp(pos.TargetY, 0, targetHeight);
                        maxX = (int)Math.Clamp((long)pos.TargetX + destW, 0, targetWidth);
                        maxY = (int)Math.Clamp((long)pos.TargetY + destH, 0, targetHeight);
                    }
                    else
                    {
                        double absC = Math.Abs(cos), absS = Math.Abs(sin);
                        double rotW = destW * absC + destH * absS;
                        double rotH = destW * absS + destH * absC;
                        double cx = pos.TargetX + destW * 0.5d, cy = pos.TargetY + destH * 0.5d;
                        minX = Math.Clamp((int)Math.Floor(cx - rotW * 0.5d) - 1, 0, targetWidth);
                        minY = Math.Clamp((int)Math.Floor(cy - rotH * 0.5d) - 1, 0, targetHeight);
                        maxX = Math.Clamp((int)Math.Ceiling(cx + rotW * 0.5d) + 1, 0, targetWidth);
                        maxY = Math.Clamp((int)Math.Ceiling(cy + rotH * 0.5d) + 1, 0, targetHeight);
                    }

                    if (maxX <= minX || maxY <= minY) continue;

                    bool opaque = !pic.HasAlphaChannel && opacity >= (approximate ? 0.999f : 1f);

                    if (pic.IsHdr)
                    {
                        maxPeak = anyHdr ? Half.Max(maxPeak, pic.MaximumBrightness) : pic.MaximumBrightness;
                        anyHdr = true;
                    }
                    resolved.Add((pic, pos.TargetX, pos.TargetY, destW, destH, cos, sin, opacity, minX, minY, maxX, maxY, transformed, opaque));
                }

                // Full-canvas opaque occlusion pruning (Normal mode only).
                // Only invoke GPU opaque-bounds reduction when lower layers actually exist to prune.
                int startIndex = 0;
                bool useBase = baseResident is not null;
                if (mode == 0)
                {
                    for (int i = resolved.Count - 1; i >= 0; i--)
                    {
                        var r = resolved[i];
                        bool coversFullCanvas = r.Cos >= 0.999999f && Math.Abs(r.Sin) < 1e-6f
                            && r.MinX == 0 && r.MinY == 0 && r.MaxX == targetWidth && r.MaxY == targetHeight;
                        if (!coversFullCanvas) continue;
                        if (!r.Opaque && approximate && (i > 0 || baseResident is not null) && r.Opacity >= 0.999f
                            && dominant.TryDetectOpaqueBounds(r.Picture, out _, out _, out _, out _, out bool fullyOpaque) && fullyOpaque)
                        {
                            r = r with { Opaque = true };
                            resolved[i] = r;
                        }
                        if (r.Opaque)
                        {
                            startIndex = i;
                            useBase = false;
                            break;
                        }
                    }
                }

                if (startIndex >= resolved.Count)
                {
                    if (useBase && baseResident is not null)
                    {
                        if (baseResident.Width == targetWidth && baseResident.Height == targetHeight)
                            return (ResidentPicture)baseResident.Retain();
                        return dominant.Run(baseResident, ResidentOperation.CompositeLayer, targetWidth, targetHeight,
                            [0, 0, targetWidth, targetHeight, 1, 0, 0, mode, approximate ? 1 : 0, 0, 0, 0, 0, 0, 1],
                            alpha: true, bits: bits, hdr: baseResident.IsHdr, peak: baseResident.MaximumBrightness, second: baseResident);
                    }
                    using var transparent = dominant.Upload(projectFrameCut.Drawing.Base.Picture.PictureFP16.GenerateSolidColor(targetWidth, targetHeight, Half.Zero, Half.Zero, Half.Zero, Half.Zero));
                    return (ResidentPicture)transparent.Retain();
                }

                // Zero-copy fast path for a single full-canvas opaque layer.
                if (!useBase && startIndex == resolved.Count - 1)
                {
                    var only = resolved[startIndex];
                    if (!only.Transformed && only.Opacity >= 1f && only.DestX == 0 && only.DestY == 0
                        && only.DestW == targetWidth && only.DestH == targetHeight
                        && only.Picture.Width == targetWidth && only.Picture.Height == targetHeight)
                    {
                        return (ResidentPicture)only.Picture.Retain();
                    }
                }

                // Single-dispatch mega-kernel path: pack all layers into one pooled GPU buffer
                // and composite the entire stack in a single kernel launch (no ping-pong dispatches).
                int remainingCount = resolved.Count - startIndex;
                if (remainingCount >= 2 && dominant.SupportsBufferPack)
                {
                    long totalPackedPixels = 0;
                    for (int i = startIndex; i < resolved.Count; i++)
                        totalPackedPixels += resolved[i].Picture.Pixels;
                    if (totalPackedPixels <= 16_000_000)
                    {
                        var packedLayers = new List<ResidentPicture>(remainingCount);
                        var batchArgs = new float[5 + remainingCount * 18];
                        batchArgs[0] = remainingCount;
                        batchArgs[1] = useBase && baseResident is not null ? 1 : 0;
                        batchArgs[2] = mode;
                        batchArgs[3] = approximate ? 1 : 0;
                        batchArgs[4] = mode == 0 && approximate ? 1 : 0; // front-to-back per-pixel early-out

                        bool outHdr = useBase && baseResident is not null && baseResident.IsHdr;
                        Half peak = outHdr ? baseResident!.MaximumBrightness : (Half)203;
                        bool anyFullOpaque = false;
                        if (useBase && baseResident is not null && !baseResident.HasAlphaChannel
                            && baseResident.Width == targetWidth && baseResident.Height == targetHeight)
                            anyFullOpaque = true;

                        int pixelOffset = 0;
                        for (int i = startIndex; i < resolved.Count; i++)
                        {
                            var r = resolved[i];
                            packedLayers.Add(r.Picture);
                            if (r.Picture.IsHdr)
                            {
                                peak = outHdr ? Half.Max(peak, r.Picture.MaximumBrightness) : r.Picture.MaximumBrightness;
                                outHdr = true;
                            }
                            if (r.Opaque && r.Cos >= 0.999999f && Math.Abs(r.Sin) < 1e-6f
                                && r.MinX == 0 && r.MinY == 0 && r.MaxX == targetWidth && r.MaxY == targetHeight)
                                anyFullOpaque = true;

                            int b = 5 + (i - startIndex) * 18;
                            batchArgs[b + 0] = pixelOffset;
                            batchArgs[b + 1] = r.Picture.Width;
                            batchArgs[b + 2] = r.Picture.Height;
                            batchArgs[b + 3] = r.Picture.IsHdr ? 1 : 0;
                            batchArgs[b + 4] = r.DestX;
                            batchArgs[b + 5] = r.DestY;
                            batchArgs[b + 6] = r.DestW;
                            batchArgs[b + 7] = r.DestH;
                            batchArgs[b + 8] = r.Cos;
                            batchArgs[b + 9] = r.Sin;
                            batchArgs[b + 10] = r.Opacity;
                            batchArgs[b + 11] = r.Transformed ? 1 : 0;
                            batchArgs[b + 12] = r.MinX;
                            batchArgs[b + 13] = r.MinY;
                            batchArgs[b + 14] = r.MaxX;
                            batchArgs[b + 15] = r.MaxY;
                            batchArgs[b + 16] = 1f;
                            batchArgs[b + 17] = 0f;
                            pixelOffset += r.Picture.Pixels;
                        }
                        if (!outHdr) peak = (Half)1000;
                        bool outAlpha = !anyFullOpaque;
                        return dominant.RunPackedBatch(useBase ? baseResident : null, packedLayers,
                            targetWidth, targetHeight, batchArgs, outAlpha, bits, outHdr, peak);
                    }
                }

                ResidentPicture? current = useBase && baseResident is not null ? (ResidentPicture)baseResident.Retain() : null;
                try
                {
                    for (int i = startIndex; i < resolved.Count; i++)
                    {
                        var r = resolved[i];
                        bool hasBottom = current is not null;
                        ResidentPicture bottomArg = current ?? r.Picture;
                        Half peak = bottomArg.IsHdr ? (r.Picture.IsHdr ? Half.Max(bottomArg.MaximumBrightness, r.Picture.MaximumBrightness) : bottomArg.MaximumBrightness)
                            : (r.Picture.IsHdr ? r.Picture.MaximumBrightness : anyHdr ? maxPeak : (Half)1000);
                        bool outHdr = (hasBottom && bottomArg.IsHdr) || r.Picture.IsHdr;
                        bool coversCanvas = r.Opaque && r.Cos >= 0.999999f && Math.Abs(r.Sin) < 1e-6f
                            && r.MinX == 0 && r.MinY == 0 && r.MaxX == targetWidth && r.MaxY == targetHeight;
                        bool outAlpha = !coversCanvas && ((hasBottom && (bottomArg.HasAlphaChannel || bottomArg.Width != targetWidth || bottomArg.Height != targetHeight))
                            || !hasBottom || !r.Opaque);

                        var args = new float[]
                        {
                            r.DestX, r.DestY, r.DestW, r.DestH,
                            r.Cos, r.Sin, r.Opacity,
                            mode, approximate ? 1 : 0,
                            r.Transformed ? 1 : 0,
                            r.MinX, r.MinY, r.MaxX, r.MaxY,
                            hasBottom ? 1 : 0
                        };
                        var next = dominant.Run(bottomArg, ResidentOperation.CompositeLayer, targetWidth, targetHeight,
                            args, alpha: outAlpha, bits: bits, hdr: outHdr, peak: peak, second: r.Picture);
                        current?.Dispose();
                        current = next;
                    }
                    var result = current!;
                    current = null;
                    return result;
                }
                finally
                {
                    current?.Dispose();
                }
            }
            finally
            {
                for (int i = 0; i < uploaded.Count; i++) uploaded[i].Dispose();
            }
        }
        finally
        {
            if (ownsDominant) dominant.Dispose();
        }
    }

    internal static ResidentPicture Crossfade(IHwAccelPicture left, IHwAccelPicture right, float progress)
    {
        if (left.Width != right.Width || left.Height != right.Height)
            throw new ArgumentException("Crossfade input sizes must match.");
        using var a = Own(left);
        using var b = (ResidentPicture)a.Context.Upload(right);
        Half peak = Half.Max(a.MaximumBrightness, b.MaximumBrightness);
        return a.Storage.Context.Run(a, ResidentOperation.Crossfade, a.Width, a.Height, [(float)Half.Clamp((Half)progress, Half.Zero, Half.One), (float)peak], true, IPicture.PicturePixelMode.Float16Picture, a.IsHdr || b.IsHdr, peak, b);
    }
}
