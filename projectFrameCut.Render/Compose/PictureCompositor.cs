using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace projectFrameCut.Render.Compose;

internal enum CompositionMode
{
    Normal, Add, Subtract, Multiply, Screen, Overlay, Darken, Lighten, Difference
}

internal static class PictureCompositor
{
    internal delegate (Array Color, Half[] Alpha) ChannelBlend(float[] top, float[] bottom, Half[] topAlpha, Half[] bottomAlpha, int count);
    internal delegate (Half[] Color, Half[] Alpha) HalfChannelBlend(Half[] top, Half[] bottom, Half[] topAlpha, Half[] bottomAlpha, int count);

    internal static IPicture MixBatch(IPicture? basePicture, IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode pixelMode,
        int width, int height, CompositionMode mode, bool useApproximatePath = true, ChannelBlend? blend = null, HalfChannelBlend? blendBrightness = null)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentException("targetWidth and targetHeight must be positive.");

        if (layers.Count == 0)
        {
            if (basePicture is not null && basePicture.Width == width && basePicture.Height == height && (int)basePicture.BitPerPixel == (int)pixelMode)
                return EffectPictureProcessing.Copy(basePicture);
            return CreateBlankPicture(width, height, pixelMode, basePicture is IHDRPicture<Half> or IHDRPicture<ushort>);
        }

        // Fast path: single untransformed layer with an existing base picture keeps full compatibility with FP16Composer,
        // opaque-cover storage sharing, and inherited channel-blend hooks.
        if (layers.Count == 1 && basePicture is not null)
        {
            var single = layers[0];
            var sp = single.Position;
            float sOp = float.IsNaN(sp.Opacity) ? 1f : Math.Clamp(sp.Opacity, 0f, 1f);
            float sRot = Math.Abs(sp.Rotation % 360f);
            bool unrotated = sRot < 0.0001f || sRot > 359.9999f;
            bool unscaled = (sp.TargetWidth <= 0 || sp.TargetWidth == single.Picture.Width)
                && (sp.TargetHeight <= 0 || sp.TargetHeight == single.Picture.Height);
            bool sameFp16Kind = (basePicture is IPicture<Half>) == (single.Picture is IPicture<Half>);
            if (unrotated && unscaled && sOp >= 1f && sameFp16Kind)
            {
                return Mix(basePicture, single.Picture, pixelMode, sp.TargetX, sp.TargetY, width, height, mode, blend, blendBrightness);
            }
        }

        // Resolve layer transforms and prune invisible/off-canvas layers.
        bool anyHdr = (int)pixelMode != 8 && (basePicture is IHDRPicture<Half> or IHDRPicture<ushort>);
        Half peak = basePicture is IHDRPicture<Half> bfh ? bfh.MaximumBrightness
            : basePicture is IHDRPicture<ushort> bsh ? bsh.MaximumBrightness : (Half)203;
        bool anyAlpha = basePicture is null || basePicture.HasAlphaChannel || basePicture.Width != width || basePicture.Height != height;

        var resolved = new List<(IPicture Picture, int DestX, int DestY, int DestW, int DestH, double Cos, double Sin, bool Rotated, bool Transformed, float Opacity, int MinX, int MinY, int MaxX, int MaxY, bool Opaque)>(layers.Count);
        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            var pic = layer.Picture;
            var pos = layer.Position;
            float opacity = float.IsNaN(pos.Opacity) ? 1f : Math.Clamp(pos.Opacity, 0f, 1f);
            if (opacity <= 0f) continue;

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

            float normAngle = float.IsFinite(pos.Rotation) ? pos.Rotation % 360f : 0f;
            if (normAngle < 0f) normAngle += 360f;
            bool rotated = Math.Abs(normAngle) >= 0.0001f;
            double rad = normAngle * Math.PI / 180d;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            if (Math.Abs(cos) < 1e-10) cos = 0;
            if (Math.Abs(sin) < 1e-10) sin = 0;
            bool scaled = destW != pic.Width || destH != pic.Height;
            bool transformed = rotated || scaled;

            int minX, minY, maxX, maxY;
            if (!rotated)
            {
                minX = Math.Clamp(pos.TargetX, 0, width);
                minY = Math.Clamp(pos.TargetY, 0, height);
                maxX = (int)Math.Clamp((long)pos.TargetX + destW, 0, width);
                maxY = (int)Math.Clamp((long)pos.TargetY + destH, 0, height);
            }
            else
            {
                double absC = Math.Abs(cos), absS = Math.Abs(sin);
                double rotW = destW * absC + destH * absS;
                double rotH = destW * absS + destH * absC;
                double cx = pos.TargetX + destW * 0.5d, cy = pos.TargetY + destH * 0.5d;
                minX = Math.Clamp((int)Math.Floor(cx - rotW * 0.5d) - 1, 0, width);
                minY = Math.Clamp((int)Math.Floor(cy - rotH * 0.5d) - 1, 0, height);
                maxX = Math.Clamp((int)Math.Ceiling(cx + rotW * 0.5d) + 1, 0, width);
                maxY = Math.Clamp((int)Math.Ceiling(cy + rotH * 0.5d) + 1, 0, height);
            }
            if (maxX <= minX || maxY <= minY) continue;

            if (pic is IHDRPicture<Half> lfh)
            {
                if ((int)pixelMode != 8)
                {
                    peak = anyHdr ? Half.Max(peak, lfh.MaximumBrightness) : lfh.MaximumBrightness;
                    anyHdr = true;
                }
            }
            else if (pic is IHDRPicture<ushort> lsh)
            {
                if ((int)pixelMode != 8)
                {
                    peak = anyHdr ? Half.Max(peak, lsh.MaximumBrightness) : lsh.MaximumBrightness;
                    anyHdr = true;
                }
            }

            bool opaque = !pic.HasAlphaChannel && opacity >= (useApproximatePath ? 0.999f : 1f);
            anyAlpha |= pic.HasAlphaChannel || opacity < 1f || rotated || minX > 0 || minY > 0 || maxX < width || maxY < height;
            resolved.Add((pic, pos.TargetX, pos.TargetY, destW, destH, cos, sin, rotated, transformed, opacity, minX, minY, maxX, maxY, opaque));
        }

        // Full-canvas opaque occlusion pruning (Normal mode).
        int startIndex = 0;
        bool useBase = basePicture is not null;
        if (mode == CompositionMode.Normal)
        {
            for (int i = resolved.Count - 1; i >= 0; i--)
            {
                var r = resolved[i];
                if (r.Opaque && !r.Rotated && r.MinX == 0 && r.MinY == 0 && r.MaxX == width && r.MaxY == height)
                {
                    startIndex = i;
                    useBase = false;
                    anyAlpha = false;
                    break;
                }
            }
        }

        if (startIndex >= resolved.Count)
        {
            if (useBase && basePicture is not null && basePicture.Width == width && basePicture.Height == height && (int)basePicture.BitPerPixel == (int)pixelMode)
                return EffectPictureProcessing.Copy(basePicture);
            return CreateBlankPicture(width, height, pixelMode, anyHdr);
        }

        // Single full-canvas untransformed opaque layer snapshot.
        if (!useBase && startIndex == resolved.Count - 1)
        {
            var only = resolved[startIndex];
            if (!only.Transformed && only.Opaque && !only.Picture.HasAlphaChannel && only.DestX == 0 && only.DestY == 0
                && only.DestW == width && only.DestH == height && only.Picture.Width == width && only.Picture.Height == height
                && (int)only.Picture.BitPerPixel == (int)pixelMode && only.Picture is ISharedPicture shared)
            {
                return shared.Snapshot();
            }
        }

        int pixels = checked(width * height);
        bool useFp16 = pixelMode == IPicture.PicturePixelMode.Float16Picture;
        if (useFp16)
        {
            var rBuf = new Half[pixels];
            var gBuf = new Half[pixels];
            var bBuf = new Half[pixels];
            var aBuf = anyAlpha ? new Half[pixels] : null;
            var brBuf = anyHdr ? new Half[pixels] : null;
            if (useBase && basePicture is not null)
                CopyBaseToHalf(basePicture, width, height, rBuf, gBuf, bBuf, aBuf, brBuf);
            for (int i = startIndex; i < resolved.Count; i++)
            {
                var layer = resolved[i];
                CompositeLayerHalf(layer.Picture, layer.DestX, layer.DestY, layer.DestW, layer.DestH,
                    layer.Cos, layer.Sin, layer.Rotated, layer.Transformed, layer.Opacity,
                    layer.MinX, layer.MinY, layer.MaxX, layer.MaxY,
                    width, height, rBuf, gBuf, bBuf, aBuf, brBuf, mode, useApproximatePath);
            }
            return anyHdr
                ? HDRPictureFP16.FromOwnedChannels(width, height, rBuf, gBuf, bBuf, aBuf, brBuf!, peak)
                : PictureFP16.FromOwnedChannels(width, height, rBuf, gBuf, bBuf, aBuf);
        }
        else if ((int)pixelMode == 8)
        {
            var rBuf = new byte[pixels];
            var gBuf = new byte[pixels];
            var bBuf = new byte[pixels];
            var aBuf = anyAlpha ? new Half[pixels] : null;
            if (useBase && basePicture is not null)
                FillBase(new Channels(basePicture), basePicture.Width, basePicture.Height, width, height, rBuf, gBuf, bBuf, aBuf, null);
            for (int i = startIndex; i < resolved.Count; i++)
            {
                var layer = resolved[i];
                CompositeLayerInt(layer.Picture, layer.DestX, layer.DestY, layer.DestW, layer.DestH,
                    layer.Cos, layer.Sin, layer.Rotated, layer.Transformed, layer.Opacity,
                    layer.MinX, layer.MinY, layer.MaxX, layer.MaxY,
                    width, height, rBuf, gBuf, bBuf, aBuf, null, mode, useApproximatePath);
            }
            return Picture8bpp.FromOwnedChannels(width, height, rBuf, gBuf, bBuf, aBuf);
        }
        else
        {
            var rBuf = new ushort[pixels];
            var gBuf = new ushort[pixels];
            var bBuf = new ushort[pixels];
            var aBuf = anyAlpha ? new Half[pixels] : null;
            var brBuf = anyHdr ? new Half[pixels] : null;
            if (useBase && basePicture is not null)
                FillBase(new Channels(basePicture), basePicture.Width, basePicture.Height, width, height, rBuf, gBuf, bBuf, aBuf, brBuf);
            for (int i = startIndex; i < resolved.Count; i++)
            {
                var layer = resolved[i];
                CompositeLayerInt(layer.Picture, layer.DestX, layer.DestY, layer.DestW, layer.DestH,
                    layer.Cos, layer.Sin, layer.Rotated, layer.Transformed, layer.Opacity,
                    layer.MinX, layer.MinY, layer.MaxX, layer.MaxY,
                    width, height, rBuf, gBuf, bBuf, aBuf, brBuf, mode, useApproximatePath);
            }
            return brBuf is null
                ? Picture16bpp.FromOwnedChannels(width, height, rBuf, gBuf, bBuf, aBuf)
                : HDRPicture16bpp.FromOwnedChannels(width, height, rBuf, gBuf, bBuf, aBuf, brBuf, peak);
        }
    }

    private static IPicture CreateBlankPicture(int width, int height, IPicture.PicturePixelMode mode, bool hdr)
    {
        if (mode == IPicture.PicturePixelMode.Float16Picture)
            return hdr
                ? HDRPictureFP16.GenerateSolidColor(width, height, Half.Zero, Half.Zero, Half.Zero, Half.Zero, Half.Zero)
                : PictureFP16.GenerateSolidColor(width, height, Half.Zero, Half.Zero, Half.Zero, Half.Zero);
        if ((int)mode == 8)
            return Picture8bpp.GenerateSolidColor(width, height, 0, 0, 0, Half.Zero);
        return hdr
            ? HDRPicture16bpp.GenerateSolidColor(width, height, 0, 0, 0, Half.Zero, Half.Zero, (Half)1000)
            : Picture16bpp.GenerateSolidColor(width, height, 0, 0, 0, Half.Zero);
    }

    private static void CopyBaseToHalf(IPicture source, int width, int height,
        Half[] r, Half[] g, Half[] b, Half[]? alpha, Half[]? brightness)
    {
        int cw = Math.Min(source.Width, width), ch = Math.Min(source.Height, height);
        if (source is IPicture<Half> fp)
        {
            var read = new PictureReadChannels<Half>(fp);
            ReadOnlySpan<Half> br = fp is IReadOnlyPictureChannels<Half> sh ? sh.ReadBrightness : fp is IHDRPicture<Half> hdr ? hdr.Brightness : [];
            for (int y = 0; y < ch; y++)
            {
                int sRow = y * fp.Width, dRow = y * width;
                for (int x = 0; x < cw; x++)
                {
                    int s = sRow + x, d = dRow + x;
                    r[d] = read.Red[s]; g[d] = read.Green[s]; b[d] = read.Blue[s];
                    if (alpha is not null) alpha[d] = fp.HasAlphaChannel && !read.Alpha.IsEmpty ? Clamp01(read.Alpha[s]) : Half.One;
                    if (brightness is not null) brightness[d] = !br.IsEmpty ? Clamp01(br[s]) : HalfChannelMath.Luminance((float)r[d], (float)g[d], (float)b[d], 1f);
                }
            }
            return;
        }
        var chs = new Channels(source);
        for (int y = 0; y < ch; y++)
        {
            int sRow = y * source.Width, dRow = y * width;
            for (int x = 0; x < cw; x++)
            {
                int s = sRow + x, d = dRow + x;
                r[d] = (Half)(chs.ReadRed(s) / 65535f);
                g[d] = (Half)(chs.ReadGreen(s) / 65535f);
                b[d] = (Half)(chs.ReadBlue(s) / 65535f);
                if (alpha is not null) alpha[d] = chs.Alpha.IsEmpty ? Half.One : Clamp01(chs.Alpha[s]);
                if (brightness is not null) brightness[d] = !chs.Brightness.IsEmpty ? Clamp01(chs.Brightness[s]) : HalfChannelMath.Luminance((float)r[d], (float)g[d], (float)b[d], 1f);
            }
        }
    }

    private static void CompositeLayerHalf(IPicture source, int destX, int destY, int destW, int destH,
        double cos, double sin, bool rotated, bool transformed, float opacity,
        int minX, int minY, int maxX, int maxY,
        int width, int height, Half[] rBuf, Half[] gBuf, Half[] bBuf, Half[]? aBuf, Half[]? brBuf,
        CompositionMode mode, bool approx)
    {
        if (source is not IPicture<Half> fp)
        {
            using var converted = source.ToBitPerPixel(IPicture.PicturePixelMode.Float16Picture);
            CompositeLayerHalf(converted, destX, destY, destW, destH, cos, sin, rotated, transformed, opacity, minX, minY, maxX, maxY, width, height, rBuf, gBuf, bBuf, aBuf, brBuf, mode, approx);
            return;
        }
        var read = new PictureReadChannels<Half>(fp);
        ReadOnlySpan<Half> srcBr = fp is IReadOnlyPictureChannels<Half> sh ? sh.ReadBrightness : fp is IHDRPicture<Half> hdr ? hdr.Brightness : [];
        int sw = fp.Width, shH = fp.Height;
        bool hasAlpha = fp.HasAlphaChannel && !read.Alpha.IsEmpty;
        double cx = destX + destW * 0.5d, cy = destY + destH * 0.5d;
        Half opH = (Half)opacity;

        for (int y = minY; y < maxY; y++)
        {
            int dRow = y * width;
            for (int x = minX; x < maxX; x++)
            {
                int d = dRow + x;
                float tr, tg, tb;
                Half ta, tbr = Half.Zero;

                if (!transformed)
                {
                    int sx = x - destX, sy = y - destY;
                    if (sx < 0 || sy < 0 || sx >= sw || sy >= shH) continue;
                    int s = sy * sw + sx;
                    ta = hasAlpha ? Clamp01(read.Alpha[s]) * opH : opH;
                    tr = (float)read.Red[s]; tg = (float)read.Green[s]; tb = (float)read.Blue[s];
                    if (brBuf is not null) tbr = !srcBr.IsEmpty ? Clamp01(srcBr[s]) : HalfChannelMath.Luminance(tr, tg, tb, 1f);
                }
                else
                {
                    double dx = x + 0.5d - cx, dy = y + 0.5d - cy;
                    double lx = dx * cos + dy * sin + destW * 0.5d;
                    double ly = -dx * sin + dy * cos + destH * 0.5d;
                    if (!rotated)
                    {
                        if (lx < 0d || ly < 0d || lx >= destW || ly >= destH) continue;
                        double sx = Math.Clamp(lx * sw / destW - 0.5d, 0d, sw - 1d);
                        double sy = Math.Clamp(ly * shH / destH - 0.5d, 0d, shH - 1d);
                        SampleBilinearHalf(read.Red, read.Green, read.Blue, read.Alpha, srcBr, hasAlpha, sw, shH, sx, sy, out tr, out tg, out tb, out ta, out tbr, brBuf is not null);
                        ta = Clamp01(ta * opH);
                    }
                    else
                    {
                        double sx = lx * sw / destW - 0.5d;
                        double sy = ly * shH / destH - 0.5d;
                        if (sx <= -1d || sy <= -1d || sx >= sw || sy >= shH) continue;
                        SamplePremultipliedHalf(read.Red, read.Green, read.Blue, read.Alpha, srcBr, hasAlpha, sw, shH, sx, sy, out tr, out tg, out tb, out ta, out tbr, brBuf is not null);
                        ta = Clamp01(ta * opH);
                    }
                }

                if ((mode == CompositionMode.Normal && approx && ta <= (Half)0.05f) || ta <= Half.Zero) continue;
                if (mode == CompositionMode.Normal && (approx ? ta >= (Half)0.999f : ta >= Half.One))
                {
                    rBuf[d] = (Half)Math.Clamp(tr, 0f, 1f);
                    gBuf[d] = (Half)Math.Clamp(tg, 0f, 1f);
                    bBuf[d] = (Half)Math.Clamp(tb, 0f, 1f);
                    if (aBuf is not null) aBuf[d] = Half.One;
                    if (brBuf is not null) brBuf[d] = tbr;
                    continue;
                }

                Half ba = aBuf is null ? Half.One : aBuf[d];
                Half bw = ba * (Half.One - ta), a = ta + bw;
                if (a < (Half)1e-6f)
                {
                    rBuf[d] = gBuf[d] = bBuf[d] = Half.Zero;
                    if (aBuf is not null) aBuf[d] = Half.Zero;
                    if (brBuf is not null) brBuf[d] = Half.Zero;
                    continue;
                }
                float br = (float)rBuf[d], bg = (float)gBuf[d], bb = (float)bBuf[d];
                float fta = (float)ta, fbw = (float)bw, fa = (float)a;
                rBuf[d] = (Half)Math.Clamp((BlendColorUnit(mode, tr, br) * fta + br * fbw) / fa, 0f, 1f);
                gBuf[d] = (Half)Math.Clamp((BlendColorUnit(mode, tg, bg) * fta + bg * fbw) / fa, 0f, 1f);
                bBuf[d] = (Half)Math.Clamp((BlendColorUnit(mode, tb, bb) * fta + bb * fbw) / fa, 0f, 1f);
                if (aBuf is not null) aBuf[d] = Clamp01(a);
                if (brBuf is not null) brBuf[d] = (tbr * ta + brBuf[d] * bw) / a;
            }
        }
    }

    private static void SampleBilinearHalf(ReadOnlySpan<Half> red, ReadOnlySpan<Half> green, ReadOnlySpan<Half> blue,
        ReadOnlySpan<Half> alpha, ReadOnlySpan<Half> brightness, bool hasAlpha, int w, int h, double sx, double sy,
        out float r, out float g, out float b, out Half a, out Half br, bool needBr)
    {
        int x0 = (int)sx, y0 = (int)sy, x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float fx = (float)(sx - x0), fy = (float)(sy - y0);
        float w00 = (1f - fx) * (1f - fy), w10 = fx * (1f - fy), w01 = (1f - fx) * fy, w11 = fx * fy;
        int i00 = y0 * w + x0, i10 = y0 * w + x1, i01 = y1 * w + x0, i11 = y1 * w + x1;
        r = (float)red[i00] * w00 + (float)red[i10] * w10 + (float)red[i01] * w01 + (float)red[i11] * w11;
        g = (float)green[i00] * w00 + (float)green[i10] * w10 + (float)green[i01] * w01 + (float)green[i11] * w11;
        b = (float)blue[i00] * w00 + (float)blue[i10] * w10 + (float)blue[i01] * w01 + (float)blue[i11] * w11;
        a = hasAlpha ? Clamp01((Half)((float)alpha[i00] * w00 + (float)alpha[i10] * w10 + (float)alpha[i01] * w01 + (float)alpha[i11] * w11)) : Half.One;
        br = needBr ? (!brightness.IsEmpty
            ? Clamp01((Half)((float)brightness[i00] * w00 + (float)brightness[i10] * w10 + (float)brightness[i01] * w01 + (float)brightness[i11] * w11))
            : HalfChannelMath.Luminance(r, g, b, 1f)) : Half.Zero;
    }

    private static void SamplePremultipliedHalf(ReadOnlySpan<Half> red, ReadOnlySpan<Half> green, ReadOnlySpan<Half> blue,
        ReadOnlySpan<Half> alpha, ReadOnlySpan<Half> brightness, bool hasAlpha, int w, int h, double sx, double sy,
        out float r, out float g, out float b, out Half a, out Half br, bool needBr)
    {
        int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
        Half fx = (Half)(sx - x0), fy = (Half)(sy - y0);
        double rr = 0, gg = 0, bb = 0;
        Half aa = Half.Zero, bbr = Half.Zero;
        for (int j = 0; j < 2; j++)
        {
            for (int i = 0; i < 2; i++)
            {
                int px = x0 + i, py = y0 + j;
                if (px < 0 || py < 0 || px >= w || py >= h) continue;
                int idx = py * w + px;
                Half wt = (i == 0 ? Half.One - fx : fx) * (j == 0 ? Half.One - fy : fy) * (hasAlpha ? Clamp01(alpha[idx]) : Half.One);
                aa += wt;
                double dwt = (double)wt;
                rr += (double)red[idx] * dwt;
                gg += (double)green[idx] * dwt;
                bb += (double)blue[idx] * dwt;
                if (needBr && !brightness.IsEmpty) bbr += brightness[idx] * wt;
            }
        }
        if (aa <= Half.Zero)
        {
            r = g = b = 0f; a = br = Half.Zero;
            return;
        }
        double da = (double)aa;
        r = (float)(rr / da); g = (float)(gg / da); b = (float)(bb / da);
        a = Clamp01(aa);
        br = needBr ? (!brightness.IsEmpty ? bbr / aa : HalfChannelMath.Luminance(r, g, b, 1f)) : Half.Zero;
    }

    private static void CompositeLayerInt<T>(IPicture source, int destX, int destY, int destW, int destH,
        double cos, double sin, bool rotated, bool transformed, float opacity,
        int minX, int minY, int maxX, int maxY,
        int width, int height, T[] rBuf, T[] gBuf, T[] bBuf, Half[]? aBuf, Half[]? brBuf,
        CompositionMode mode, bool approx) where T : unmanaged
    {
        var t = new Channels(source);
        int sw = source.Width, shH = source.Height;
        bool hasAlpha = !t.Alpha.IsEmpty;
        double cx = destX + destW * 0.5d, cy = destY + destH * 0.5d;
        Half opH = (Half)opacity;
        for (int y = minY; y < maxY; y++)
        {
            int dRow = y * width;
            for (int x = minX; x < maxX; x++)
            {
                int d = dRow + x;
                float tr, tg, tb;
                Half ta, tbr = Half.Zero;
                if (!transformed)
                {
                    int sx = x - destX, sy = y - destY;
                    if (sx < 0 || sy < 0 || sx >= sw || sy >= shH) continue;
                    int s = sy * sw + sx;
                    ta = hasAlpha ? Clamp01(t.Alpha[s]) * opH : opH;
                    tr = t.ReadRed(s); tg = t.ReadGreen(s); tb = t.ReadBlue(s);
                    if (brBuf is not null) tbr = t.Brightness.IsEmpty ? EstimateBrightness(tr, tg, tb) : Clamp01(t.Brightness[s]);
                }
                else
                {
                    double dx = x + 0.5d - cx, dy = y + 0.5d - cy;
                    double lx = dx * cos + dy * sin + destW * 0.5d;
                    double ly = -dx * sin + dy * cos + destH * 0.5d;
                    if (!rotated)
                    {
                        if (lx < 0d || ly < 0d || lx >= destW || ly >= destH) continue;
                        double sx = Math.Clamp(lx * sw / destW - 0.5d, 0d, sw - 1d);
                        double sy = Math.Clamp(ly * shH / destH - 0.5d, 0d, shH - 1d);
                        int x0 = (int)sx, y0 = (int)sy, x1 = Math.Min(x0 + 1, sw - 1), y1 = Math.Min(y0 + 1, shH - 1);
                        float fx = (float)(sx - x0), fy = (float)(sy - y0);
                        float w00 = (1f - fx) * (1f - fy), w10 = fx * (1f - fy), w01 = (1f - fx) * fy, w11 = fx * fy;
                        int i00 = y0 * sw + x0, i10 = y0 * sw + x1, i01 = y1 * sw + x0, i11 = y1 * sw + x1;
                        tr = t.ReadRed(i00) * w00 + t.ReadRed(i10) * w10 + t.ReadRed(i01) * w01 + t.ReadRed(i11) * w11;
                        tg = t.ReadGreen(i00) * w00 + t.ReadGreen(i10) * w10 + t.ReadGreen(i01) * w01 + t.ReadGreen(i11) * w11;
                        tb = t.ReadBlue(i00) * w00 + t.ReadBlue(i10) * w10 + t.ReadBlue(i01) * w01 + t.ReadBlue(i11) * w11;
                        ta = hasAlpha ? Clamp01((Half)((float)t.Alpha[i00] * w00 + (float)t.Alpha[i10] * w10 + (float)t.Alpha[i01] * w01 + (float)t.Alpha[i11] * w11) * opH) : opH;
                        if (brBuf is not null) tbr = t.Brightness.IsEmpty ? EstimateBrightness(tr, tg, tb) : Clamp01((Half)((float)t.Brightness[i00] * w00 + (float)t.Brightness[i10] * w10 + (float)t.Brightness[i01] * w01 + (float)t.Brightness[i11] * w11));
                    }
                    else
                    {
                        double sx = lx * sw / destW - 0.5d, sy = ly * shH / destH - 0.5d;
                        if (sx <= -1d || sy <= -1d || sx >= sw || sy >= shH) continue;
                        int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
                        Half fx = (Half)(sx - x0), fy = (Half)(sy - y0);
                        double sR = 0, sG = 0, sB = 0;
                        Half aa = Half.Zero, bbr = Half.Zero;
                        for (int j = 0; j < 2; j++)
                        {
                            for (int i = 0; i < 2; i++)
                            {
                                int px = x0 + i, py = y0 + j;
                                if (px < 0 || py < 0 || px >= sw || py >= shH) continue;
                                int idx = py * sw + px;
                                Half wt = (i == 0 ? Half.One - fx : fx) * (j == 0 ? Half.One - fy : fy) * (hasAlpha ? Clamp01(t.Alpha[idx]) : Half.One);
                                aa += wt;
                                double dwt = (double)wt;
                                sR += t.ReadRed(idx) * dwt;
                                sG += t.ReadGreen(idx) * dwt;
                                sB += t.ReadBlue(idx) * dwt;
                                if (brBuf is not null && !t.Brightness.IsEmpty) bbr += t.Brightness[idx] * wt;
                            }
                        }
                        if (aa <= Half.Zero) continue;
                        tr = (float)(sR / (double)aa); tg = (float)(sG / (double)aa); tb = (float)(sB / (double)aa);
                        ta = Clamp01(aa * opH);
                        if (brBuf is not null) tbr = t.Brightness.IsEmpty ? EstimateBrightness(tr, tg, tb) : bbr / aa;
                    }
                }
                if ((mode == CompositionMode.Normal && approx && ta <= (Half)0.05f) || ta <= Half.Zero) continue;
                if (mode == CompositionMode.Normal && (approx ? ta >= (Half)0.999f : ta >= Half.One))
                {
                    rBuf[d] = ToPixel<T>(tr); gBuf[d] = ToPixel<T>(tg); bBuf[d] = ToPixel<T>(tb);
                    if (aBuf is not null) aBuf[d] = Half.One;
                    if (brBuf is not null) brBuf[d] = tbr;
                    continue;
                }
                Half ba = aBuf is null ? Half.One : aBuf[d];
                Half bw = ba * (Half.One - ta), a = ta + bw;
                if (a < (Half)1e-6f)
                {
                    rBuf[d] = gBuf[d] = bBuf[d] = default;
                    if (aBuf is not null) aBuf[d] = Half.Zero;
                    if (brBuf is not null) brBuf[d] = Half.Zero;
                    continue;
                }
                float br = FromPixel(rBuf[d]), bg = FromPixel(gBuf[d]), bb = FromPixel(bBuf[d]);
                rBuf[d] = ToPixel<T>((BlendColor(mode, tr, br) * (float)ta + br * (float)bw) / (float)a);
                gBuf[d] = ToPixel<T>((BlendColor(mode, tg, bg) * (float)ta + bg * (float)bw) / (float)a);
                bBuf[d] = ToPixel<T>((BlendColor(mode, tb, bb) * (float)ta + bb * (float)bw) / (float)a);
                if (aBuf is not null) aBuf[d] = a;
                if (brBuf is not null) brBuf[d] = (tbr * ta + brBuf[d] * bw) / a;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float BlendColorUnit(CompositionMode mode, float top, float bottom) => mode switch
    {
        CompositionMode.Add => Math.Min(top + bottom, 1f),
        CompositionMode.Subtract => Math.Max(bottom - top, 0f),
        CompositionMode.Multiply => top * bottom,
        CompositionMode.Screen => 1f - (1f - top) * (1f - bottom),
        CompositionMode.Overlay => bottom < 0.5f ? 2f * top * bottom : 1f - 2f * (1f - top) * (1f - bottom),
        CompositionMode.Darken => Math.Min(top, bottom),
        CompositionMode.Lighten => Math.Max(top, bottom),
        CompositionMode.Difference => Math.Abs(top - bottom),
        _ => top
    };

    internal static IPicture Mix<TPicture>(TPicture bottom, TPicture top, IPicture.PicturePixelMode pixelMode,
        int x, int y, int width, int height, CompositionMode mode, ChannelBlend? blend = null, HalfChannelBlend? blendBrightness = null) where TPicture : IPicture
    {
        if (bottom is IPicture<Half> fpBottom && top is IPicture<Half> fpTop)
        {
            if (blend is not null) throw new NotSupportedException($"Integer channel blend {blend.Method.DeclaringType?.FullName} cannot process FP16 pictures.");
            return projectFrameCut.Drawing.Processing.Composing.FP16Composer.Compose(fpBottom, fpTop, mode switch
            {
                CompositionMode.Normal => projectFrameCut.Drawing.Processing.Composing.BlendMode.Overlay,
                CompositionMode.Overlay => projectFrameCut.Drawing.Processing.Composing.BlendMode.OverlayBlend,
                _ => Enum.Parse<projectFrameCut.Drawing.Processing.Composing.BlendMode>(mode.ToString()),
            }, x, y, width, height);
        }
        var b = Channels.From(bottom);
        var t = Channels.From(top);
        int pixels = checked(width * height);
        bool alpha = bottom.HasAlphaChannel || top.HasAlphaChannel || bottom.Width != width || bottom.Height != height;
        bool hdr = (int)pixelMode != 8 && (!b.Brightness.IsEmpty || !t.Brightness.IsEmpty);
        Half peak = b.Brightness.IsEmpty ? t.MaximumBrightness : t.Brightness.IsEmpty
            ? b.MaximumBrightness : Half.Max(b.MaximumBrightness, t.MaximumBrightness);

        int left = Math.Clamp(x, 0, width);
        int upper = Math.Clamp(y, 0, height);
        int right = (int)Math.Clamp((long)x + top.Width, 0, width);
        int lower = (int)Math.Clamp((long)y + top.Height, 0, height);
        bool covered = mode == CompositionMode.Normal && t.Alpha.IsEmpty
            && left == 0 && upper == 0 && right == width && lower == height;
        if (covered && !alpha && !hdr && top is not IHDRPicture<ushort> && top is ISharedPicture shared
            && x == 0 && y == 0 && top.Width == width && top.Height == height && (int)top.BitPerPixel == (int)pixelMode)
            return shared.Snapshot();
        bool readBase = blend is null && !covered && left == 0 && upper == 0 && right == width && lower == height
            && bottom.Width == width && bottom.Height == height && (int)bottom.BitPerPixel == (int)pixelMode;
        var background = readBase ? b : default;
        Half[]? a = alpha ? new Half[pixels] : null;
        Half[]? brightness = hdr ? new Half[pixels] : null;
        if ((int)pixelMode == 8)
        {
            var r = new byte[pixels];
            var g = new byte[pixels];
            var blue = new byte[pixels];
            if (!covered && !readBase) FillBase(b, bottom.Width, bottom.Height, width, height, r, g, blue, a, brightness);
            Compose(t, top.Width, x, y, width, left, upper, right, lower, r, g, blue, a, brightness, mode, blend, blendBrightness, background);
            return Picture8bpp.FromOwnedChannels(width, height, r, g, blue, a);
        }
        else
        {
            var r = new ushort[pixels];
            var g = new ushort[pixels];
            var blue = new ushort[pixels];
            if (!covered && !readBase) FillBase(b, bottom.Width, bottom.Height, width, height, r, g, blue, a, brightness);
            Compose(t, top.Width, x, y, width, left, upper, right, lower, r, g, blue, a, brightness, mode, blend, blendBrightness, background);
            return brightness is null
                ? Picture16bpp.FromOwnedChannels(width, height, r, g, blue, a)
                : HDRPicture16bpp.FromOwnedChannels(width, height, r, g, blue, a, brightness, peak);
        }
    }

    private static void FillBase<T>(Channels source, int sourceWidth, int sourceHeight, int width, int height,
        T[] r, T[] g, T[] b, Half[]? alpha, Half[]? brightness) where T : unmanaged
    {
        int copyWidth = Math.Min(sourceWidth, width);
        int copyHeight = Math.Min(sourceHeight, height);
        if (sourceWidth == width)
        {
            Copy(source, 0, 0, checked(copyWidth * copyHeight), r, g, b, alpha, brightness);
            return;
        }
        for (int y = 0; y < copyHeight; y++)
            Copy(source, y * sourceWidth, y * width, copyWidth, r, g, b, alpha, brightness);
    }

    private static void Copy<T>(Channels source, int src, int dst, int count,
        T[] r, T[] g, T[] b, Half[]? alpha, Half[]? brightness) where T : unmanaged
    {
        CopyColor(source.R8, source.R16, src, r.AsSpan(dst, count));
        CopyColor(source.G8, source.G16, src, g.AsSpan(dst, count));
        CopyColor(source.B8, source.B16, src, b.AsSpan(dst, count));
        if (alpha is not null)
        {
            if (source.Alpha.IsEmpty) alpha.AsSpan(dst, count).Fill(Half.One);
            else SIMDAlphaProcessor.ClampAlphaOffset(source.Alpha, alpha, src, dst, count);
        }
        if (brightness is not null)
        {
            if (!source.Brightness.IsEmpty)
                SIMDAlphaProcessor.ClampAlphaOffset(source.Brightness, brightness, src, dst, count);
            else
                for (int i = 0; i < count; i++)
                    brightness[dst + i] = EstimateBrightness(source.ReadRed(src + i), source.ReadGreen(src + i), source.ReadBlue(src + i));
        }
    }

    private static void CopyColor<T>(ReadOnlySpan<byte> bytes, ReadOnlySpan<ushort> words, int src, Span<T> dst) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
        {
            var output = MemoryMarshal.Cast<T, byte>(dst);
            if (!bytes.IsEmpty) bytes.Slice(src, dst.Length).CopyTo(output);
            else
                for (int i = 0; i < dst.Length; i++) output[i] = (byte)(words[src + i] / 257);
        }
        else
        {
            var output = MemoryMarshal.Cast<T, ushort>(dst);
            if (bytes.IsEmpty) words.Slice(src, dst.Length).CopyTo(output);
            else
            {
                int i = 0;
                var scale = new Vector<ushort>(257);
                for (; i <= dst.Length - Vector<byte>.Count; i += Vector<byte>.Count)
                {
                    Vector.Widen(new Vector<byte>(bytes.Slice(src + i)), out var lo, out var hi);
                    (lo * scale).CopyTo(output.Slice(i));
                    (hi * scale).CopyTo(output.Slice(i + Vector<ushort>.Count));
                }
                for (; i < dst.Length; i++) output[i] = (ushort)(bytes[src + i] * 257);
            }
        }
    }

    private static void Compose<T>(Channels top, int topWidth, int x, int y, int width,
        int left, int upper, int right, int lower, T[] r, T[] g, T[] b, Half[]? alpha,
        Half[]? brightness, CompositionMode mode, ChannelBlend? blend, HalfChannelBlend? blendBrightness, Channels bottom) where T : unmanaged
    {
        if (right <= left || lower <= upper) return;
        if (blend is not null && (mode != CompositionMode.Normal || !top.Alpha.IsEmpty))
        {
            BlendLegacy(top, topWidth, x, y, width, left, upper, right, lower, r, g, b, alpha, brightness, mode, blend, blendBrightness);
            return;
        }
        int count = right - left;
        if (count == width && count == topWidth)
        {
            BlendRow(top, (upper - y) * topWidth, upper * width, checked(count * (lower - upper)),
                r, g, b, alpha, brightness, mode, bottom);
            return;
        }
        for (int row = upper; row < lower; row++)
            BlendRow(top, (row - y) * topWidth + left - x, row * width + left, count,
                r, g, b, alpha, brightness, mode, bottom);
    }

    private static void BlendLegacy<T>(Channels top, int topWidth, int x, int y, int width,
        int left, int upper, int right, int lower, T[] r, T[] g, T[] b, Half[]? alpha,
        Half[]? brightness, CompositionMode mode, ChannelBlend blend, HalfChannelBlend? blendBrightness) where T : unmanaged
    {
        // Keep existing channel overrides, with bounded scratch space regardless of frame size.
        int capacity = Math.Min(65536, checked((right - left) * (lower - upper)));
        BlendBuffers? buffers = null;
        int count = 0;
        try
        {
            for (int row = upper; row < lower; row++)
            {
                int src = (row - y) * topWidth + left - x, dst = row * width + left;
                for (int col = left; col < right; col++, src++, dst++)
                {
                    Half ta = top.Alpha.IsEmpty ? Half.One : Clamp01(top.Alpha[src]);
                    if (ta <= (mode == CompositionMode.Normal ? (Half)0.05f : Half.Zero)) continue;
                    float tr = top.ReadRed(src), tg = top.ReadGreen(src), tb = top.ReadBlue(src);
                    if (mode == CompositionMode.Normal && ta >= (Half)0.999f)
                    {
                        r[dst] = ToPixel<T>(tr); g[dst] = ToPixel<T>(tg); b[dst] = ToPixel<T>(tb);
                        if (alpha is not null) alpha[dst] = Half.One;
                        if (brightness is not null) brightness[dst] = (Half)(top.Brightness.IsEmpty ? EstimateBrightness(tr, tg, tb) : Clamp01(top.Brightness[src]));
                        continue;
                    }
                    buffers ??= new BlendBuffers(capacity, brightness is not null);
                    buffers.Indices[count] = dst;
                    buffers.TopR[count] = tr; buffers.TopG[count] = tg; buffers.TopB[count] = tb;
                    buffers.BottomR[count] = FromPixel(r[dst]);
                    buffers.BottomG[count] = FromPixel(g[dst]);
                    buffers.BottomB[count] = FromPixel(b[dst]);
                    buffers.TopA[count] = ta;
                    buffers.BottomA[count] = alpha is null ? Half.One : alpha[dst];
                    if (brightness is not null)
                    {
                        buffers.TopBrightness![count] = top.Brightness.IsEmpty ? EstimateBrightness(tr, tg, tb) : Clamp01(top.Brightness[src]);
                        buffers.BottomBrightness![count] = brightness[dst];
                    }
                    if (++count == capacity)
                    {
                        Flush(buffers, count, r, g, b, alpha, brightness, blend, blendBrightness);
                        count = 0;
                    }
                }
            }
            if (count > 0) Flush(buffers!, count, r, g, b, alpha, brightness, blend, blendBrightness);
        }
        finally
        {
            buffers?.Dispose();
        }
    }

    private static void Flush<T>(BlendBuffers buffers, int count, T[] r, T[] g, T[] b, Half[]? alpha,
        Half[]? brightness, ChannelBlend blend, HalfChannelBlend? blendBrightness) where T : unmanaged
    {
        var red = blend(buffers.TopR, buffers.BottomR, buffers.TopA, buffers.BottomA, count);
        var green = blend(buffers.TopG, buffers.BottomG, buffers.TopA, buffers.BottomA, count);
        var blue = blend(buffers.TopB, buffers.BottomB, buffers.TopA, buffers.BottomA, count);
        for (int i = 0; i < count; i++)
        {
            int dst = buffers.Indices[i];
            r[dst] = ToPixel<T>(ReadResult(red.Color, i));
            g[dst] = ToPixel<T>(ReadResult(green.Color, i));
            b[dst] = ToPixel<T>(ReadResult(blue.Color, i));
            if (alpha is not null) alpha[dst] = Clamp01(red.Alpha[i]);
        }
        if (brightness is null) return;
        if (blendBrightness is not null)
        {
            var result = blendBrightness(buffers.TopBrightness!, buffers.BottomBrightness!, buffers.TopA, buffers.BottomA, count);
            var values = result.Color;
            for (int i = 0; i < count; i++) brightness[buffers.Indices[i]] = Clamp01(values[i]);
        }
        else
            for (int i = 0; i < count; i++)
            {
                Half bw = buffers.BottomA[i] * (Half.One - buffers.TopA[i]), a = buffers.TopA[i] + bw;
                brightness[buffers.Indices[i]] = (a < (Half)1e-6f ? Half.Zero
                    : (buffers.TopBrightness![i] * buffers.TopA[i] + buffers.BottomBrightness![i] * bw) / a);
            }
    }

    private static float ReadResult(Array values, int i) => values switch
    {
        byte[] bytes => bytes[i] * 257f,
        ushort[] words => words[i],
        float[] floats => floats[i],
        _ => throw new InvalidOperationException("Invalid composition output channel type.")
    };

    private sealed class BlendBuffers : IDisposable
    {
        internal readonly int[] Indices;
        internal readonly float[] TopR, TopG, TopB, BottomR, BottomG, BottomB;
        internal readonly Half[] TopA, BottomA;
        internal readonly Half[]? TopBrightness, BottomBrightness;

        internal BlendBuffers(int count, bool hdr)
        {
            Indices = ArrayPool<int>.Shared.Rent(count);
            TopR = ArrayPool<float>.Shared.Rent(count);
            TopG = ArrayPool<float>.Shared.Rent(count);
            TopB = ArrayPool<float>.Shared.Rent(count);
            BottomR = ArrayPool<float>.Shared.Rent(count);
            BottomG = ArrayPool<float>.Shared.Rent(count);
            BottomB = ArrayPool<float>.Shared.Rent(count);
            TopA = ArrayPool<Half>.Shared.Rent(count);
            BottomA = ArrayPool<Half>.Shared.Rent(count);
            if (hdr)
            {
                TopBrightness = ArrayPool<Half>.Shared.Rent(count);
                BottomBrightness = ArrayPool<Half>.Shared.Rent(count);
            }
        }

        public void Dispose()
        {
            ArrayPool<int>.Shared.Return(Indices);
            ArrayPool<float>.Shared.Return(TopR);
            ArrayPool<float>.Shared.Return(TopG);
            ArrayPool<float>.Shared.Return(TopB);
            ArrayPool<float>.Shared.Return(BottomR);
            ArrayPool<float>.Shared.Return(BottomG);
            ArrayPool<float>.Shared.Return(BottomB);
            ArrayPool<Half>.Shared.Return(TopA);
            ArrayPool<Half>.Shared.Return(BottomA);
            if (TopBrightness is not null) ArrayPool<Half>.Shared.Return(TopBrightness);
            if (BottomBrightness is not null) ArrayPool<Half>.Shared.Return(BottomBrightness);
        }
    }

    private static void BlendRow<T>(Channels top, int src, int dst, int count,
        T[] r, T[] g, T[] b, Half[]? alpha, Half[]? brightness, CompositionMode mode, Channels bottom) where T : unmanaged
    {
        if (mode == CompositionMode.Normal && top.Alpha.IsEmpty)
        {
            Copy(top, src, dst, count, r, g, b, alpha, brightness);
            return;
        }
        bool readBase = !bottom.R8.IsEmpty || !bottom.R16.IsEmpty;
        for (int i = 0; i < count; i++)
        {
            int s = src + i, d = dst + i;
            Half ta = top.Alpha.IsEmpty ? Half.One : Clamp01(top.Alpha[s]);
            if (ta <= (mode == CompositionMode.Normal ? (Half)0.05f : Half.Zero))
            {
                if (readBase) Copy(bottom, d, d, 1, r, g, b, alpha, brightness);
                continue;
            }
            float tr = top.ReadRed(s), tg = top.ReadGreen(s), tb = top.ReadBlue(s);
            if (mode == CompositionMode.Normal && ta >= (Half)0.999f)
            {
                r[d] = ToPixel<T>(tr);
                g[d] = ToPixel<T>(tg);
                b[d] = ToPixel<T>(tb);
                if (alpha is not null) alpha[d] = Half.One;
                if (brightness is not null) brightness[d] = top.Brightness.IsEmpty ? EstimateBrightness(tr, tg, tb) : Clamp01(top.Brightness[s]);
                continue;
            }
            Half ba = readBase ? (bottom.Alpha.IsEmpty ? Half.One : Clamp01(bottom.Alpha[d])) : alpha is null ? Half.One : alpha[d];
            Half bw = ba * (Half.One - ta), a = ta + bw;
            if (a < (Half)1e-6f)
            {
                r[d] = g[d] = b[d] = default;
                if (alpha is not null) alpha[d] = Half.Zero;
                if (brightness is not null) brightness[d] = Half.Zero;
                continue;
            }
            float br = readBase ? bottom.ReadRed(d) : FromPixel(r[d]);
            float bg = readBase ? bottom.ReadGreen(d) : FromPixel(g[d]);
            float bb = readBase ? bottom.ReadBlue(d) : FromPixel(b[d]);
            r[d] = ToPixel<T>((BlendColor(mode, tr, br) * (float)ta + br * (float)bw) / (float)a);
            g[d] = ToPixel<T>((BlendColor(mode, tg, bg) * (float)ta + bg * (float)bw) / (float)a);
            b[d] = ToPixel<T>((BlendColor(mode, tb, bb) * (float)ta + bb * (float)bw) / (float)a);
            if (alpha is not null) alpha[d] = a;
            if (brightness is not null)
            {
                Half previous = readBase ? bottom.Brightness.IsEmpty ? EstimateBrightness(br, bg, bb) : Clamp01(bottom.Brightness[d]) : brightness[d];
                brightness[d] = ((top.Brightness.IsEmpty ? EstimateBrightness(tr, tg, tb) : Clamp01(top.Brightness[s])) * ta + previous * bw) / a;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float BlendColor(CompositionMode mode, float top, float bottom) => mode switch
    {
        CompositionMode.Add => Math.Min(top + bottom, 65535f),
        CompositionMode.Subtract => Math.Max(bottom - top, 0f),
        CompositionMode.Multiply => top * bottom / 65535f,
        CompositionMode.Screen => 65535f - (65535f - top) * (65535f - bottom) / 65535f,
        CompositionMode.Overlay => bottom < 32768f ? 2f * top * bottom / 65535f : 65535f - 2f * (65535f - top) * (65535f - bottom) / 65535f,
        CompositionMode.Darken => Math.Min(top, bottom),
        CompositionMode.Lighten => Math.Max(top, bottom),
        CompositionMode.Difference => Math.Abs(top - bottom),
        _ => top
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float FromPixel<T>(T value) where T : unmanaged => typeof(T) == typeof(byte)
        ? Unsafe.As<T, byte>(ref value) * 257f : Unsafe.As<T, ushort>(ref value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T ToPixel<T>(float value) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
        {
            byte b = (byte)Math.Clamp(value / 257f, 0f, 255f);
            return Unsafe.As<byte, T>(ref b);
        }
        ushort u = (ushort)Math.Clamp(value, 0f, 65535f);
        return Unsafe.As<ushort, T>(ref u);
    }

    private static Half Clamp01(Half value) => HalfChannelMath.Clamp(value);
    private static Half EstimateBrightness(float r, float g, float b) => HalfChannelMath.Luminance(r, g, b, 65535f);

    private readonly ref struct Channels
    {
        internal readonly ReadOnlySpan<byte> R8, G8, B8;
        internal readonly ReadOnlySpan<ushort> R16, G16, B16;
        internal readonly ReadOnlySpan<Half> Alpha, Brightness;
        internal readonly Half MaximumBrightness;

        internal static Channels From<TPicture>(TPicture picture) where TPicture : IPicture
        {
            if (PictureCalculation<TPicture>.Is8) return new Channels((IPicture<byte>)(object)picture);
            if (PictureCalculation<TPicture>.Is16) return new Channels((IPicture<ushort>)(object)picture);
            return new Channels(picture);
        }

        private Channels(IPicture<byte> picture) : this((IPicture)picture, true) { }
        private Channels(IPicture<ushort> picture) : this((IPicture)picture, false) { }

        internal Channels(IPicture picture) : this(picture, picture is IPicture<byte>) { }

        private Channels(IPicture picture, bool is8)
        {
            ObjectDisposedException.ThrowIf(picture.Disposed, picture);
            int pixels = checked(picture.Width * picture.Height);
            bool valid;
            if (is8)
            {
                var p8 = (IPicture<byte>)picture;
                var read = new PictureReadChannels<byte>(p8);
                R8 = read.Red; G8 = read.Green; B8 = read.Blue;
                Alpha = picture.HasAlphaChannel ? read.Alpha : default;
                valid = R8.Length == pixels && G8.Length == pixels && B8.Length == pixels;
            }
            else
            {
                var p16 = picture as IPicture<ushort> ?? throw new NotSupportedException($"Unsupported composition picture type: {picture.GetType().Name}.");
                var read = new PictureReadChannels<ushort>(p16);
                R16 = read.Red; G16 = read.Green; B16 = read.Blue;
                Alpha = picture.HasAlphaChannel ? read.Alpha : default;
                valid = R16.Length == pixels && G16.Length == pixels && B16.Length == pixels;
                if (picture is IHDRPicture<ushort> hdr)
                {
                    ReadOnlySpan<Half> brightness = picture is IReadOnlyPictureChannels<ushort> shared ? shared.ReadBrightness : hdr.Brightness;
                    if (brightness.Length == pixels) Brightness = brightness;
                    MaximumBrightness = Half.IsFinite(hdr.MaximumBrightness) && hdr.MaximumBrightness > Half.Zero ? hdr.MaximumBrightness : (Half)1000;
                }
            }

            if (!valid || picture.Width <= 0 || picture.Height <= 0 || picture.Pixels != pixels
                || picture.HasAlphaChannel && Alpha.Length != pixels)
            {
                Log($"[PictureCompositor] Invalid channels: {picture.GetType().Name}, {picture.Width}x{picture.Height}.");
                throw new InvalidDataException("Pictures are invalid.");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float ReadRed(int index) => R8.IsEmpty ? R16[index] : R8[index] * 257f;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float ReadGreen(int index) => G8.IsEmpty ? G16[index] : G8[index] * 257f;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal float ReadBlue(int index) => B8.IsEmpty ? B16[index] : B8[index] * 257f;
    }
}
