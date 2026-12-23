using System.Diagnostics;
using System.Runtime.InteropServices;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Render.HwAccelEngine.Effect;
using projectFrameCut.Render.HwAccelEngine.VectorRasterizer;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;

/// <summary>
/// Headless OpenGL ES 3.1 vector rasterizer using native libEGL.so and libGLESv3.so
/// with a static GLSL compute shader (compiled once and reused across frames).
/// </summary>
internal static unsafe class HeadlessOpenGLVectorRasterizer
{
    private const int FloatsPerPrimitive = 14;
    private const int WorkGroupSize = 256;
    private static readonly object Sync = new();
    private static nint cachedDisplay;
    private static nint cachedContext;
    private static nint cachedSurface;
    private static uint cachedProgram;

    private const string StaticComputeShader = """
        #version 310 es
        precision highp float;
        precision highp int;

        layout(local_size_x = 256) in;

        struct ResidentKernelPixel
        {
            uint rg;
            uint ba;
            uint hp;
        };

        layout(std430, binding = 0) readonly buffer PrimInfoBuf { float primInfo[]; };
        layout(std430, binding = 1) readonly buffer PrimDataBuf { float primData[]; };
        layout(std430, binding = 2) readonly buffer TileOffsetsBuf { float tileOffsets[]; };
        layout(std430, binding = 3) readonly buffer TileIndicesBuf { float tileIndices[]; };
        layout(std430, binding = 4) readonly buffer EdgesBuf { float edges[]; };
        layout(std430, binding = 5) writeonly buffer OutBuf { ResidentKernelPixel outPacked[]; };
        layout(std430, binding = 6) readonly buffer ParamsBuf { uint params[]; };

        void main()
        {
            uint pixelCount = params[0];
            uint width = params[1];
            uint transparentBg = params[3];
            int tilesX = int(params[4]);
            int tileSize = int(params[5]);
            int floatsPerPrim = int(params[6]);

            uint i = gl_GlobalInvocationID.x;
            if (i >= pixelCount)
                return;

            int x = int(i % width);
            int y = int(i / width);
            float cx = float(x) + 0.5;
            float cy = float(y) + 0.5;

            float accR = 0.0, accG = 0.0, accB = 0.0;
            float accA = 0.0;

            int tileX = x / tileSize;
            int tileY = y / tileSize;
            int tileIdx = tileY * tilesX + tileX;
            int tileStart = int(tileOffsets[tileIdx]);
            int tileEnd = int(tileOffsets[tileIdx + 1]);

            for (int ti = tileEnd - 1; ti >= tileStart; ti--)
            {
                int p = int(tileIndices[ti]);
                int type = int(primInfo[p * 2]);
                int dataBase = p * floatsPerPrim;

                float sr = primData[dataBase + 0];
                float sg = primData[dataBase + 1];
                float sb = primData[dataBase + 2];
                float sa = unpackHalf2x16(floatBitsToUint(primData[dataBase + 3])).x;
                if (sa <= 0.0)
                    continue;

                float bbMinX = primData[dataBase + 10];
                float bbMinY = primData[dataBase + 11];
                float bbMaxX = primData[dataBase + 12];
                float bbMaxY = primData[dataBase + 13];
                if (cx < bbMinX || cx > bbMaxX || cy < bbMinY || cy > bbMaxY)
                    continue;

                bool covered = false;
                if (type == 2)
                {
                    int edgeStart = int(primData[dataBase + 4]);
                    int edgeCount = int(primData[dataBase + 5]);
                    int winding = 0;
                    for (int e = 0; e < edgeCount; e++)
                    {
                        int eb = (edgeStart + e) * 4;
                        float ex0 = edges[eb + 0];
                        float ey0 = edges[eb + 1];
                        float ex1 = edges[eb + 2];
                        float ey1 = edges[eb + 3];
                        if (ey0 < ey1)
                        {
                            if (cy >= ey0 && cy < ey1)
                            {
                                float xInt = ex0 + (cy - ey0) * (ex1 - ex0) / (ey1 - ey0);
                                if (cx >= xInt) winding += 1;
                            }
                        }
                        else if (ey0 > ey1)
                        {
                            if (cy >= ey1 && cy < ey0)
                            {
                                float xInt = ex1 + (cy - ey1) * (ex0 - ex1) / (ey0 - ey1);
                                if (cx >= xInt) winding -= 1;
                            }
                        }
                    }
                    covered = winding != 0;
                }
                else if (type == 0)
                {
                    float v0x = primData[dataBase + 4];
                    float v0y = primData[dataBase + 5];
                    float v1x = primData[dataBase + 6];
                    float v1y = primData[dataBase + 7];
                    float v2x = primData[dataBase + 8];
                    float v2y = primData[dataBase + 9];

                    float dX = cx - v0x, dY = cy - v0y;
                    float dX1 = v1x - v0x, dY1 = v1y - v0y;
                    float dX2 = v2x - v0x, dY2 = v2y - v0y;
                    float dot00 = dX1 * dX1 + dY1 * dY1;
                    float dot01 = dX1 * dX2 + dY1 * dY2;
                    float dot02 = dX1 * dX + dY1 * dY;
                    float dot11 = dX2 * dX2 + dY2 * dY2;
                    float dot12 = dX2 * dX + dY2 * dY;
                    float invDen = dot00 * dot11 - dot01 * dot01;
                    if (invDen != 0.0)
                    {
                        float invDet = 1.0 / invDen;
                        float u = (dot11 * dot02 - dot01 * dot12) * invDet;
                        float v = (dot00 * dot12 - dot01 * dot02) * invDet;
                        covered = u >= 0.0 && v >= 0.0 && u + v <= 1.0;
                    }
                }
                else if (type == 1)
                {
                    float x0 = primData[dataBase + 4];
                    float y0 = primData[dataBase + 5];
                    float x1 = primData[dataBase + 6];
                    float y1 = primData[dataBase + 7];
                    float thickness = primData[dataBase + 8];

                    float dx = x1 - x0;
                    float dy = y1 - y0;
                    float lenSq = dx * dx + dy * dy;
                    if (lenSq >= 1e-6)
                    {
                        float t = clamp(((cx - x0) * dx + (cy - y0) * dy) / lenSq, 0.0, 1.0);
                        float nx = x0 + t * dx;
                        float ny = y0 + t * dy;
                        float dist = sqrt((cx - nx) * (cx - nx) + (cy - ny) * (cy - ny));
                        covered = dist <= thickness * 0.5;
                    }
                }

                if (!covered)
                    continue;

                float contrib = sa * (1.0 - accA);
                accR += sr * contrib;
                accG += sg * contrib;
                accB += sb * contrib;
                accA += contrib;
                if (accA >= 1.0)
                    break;
            }

            float pr, pg, pb;
            float pa;
            if (transparentBg != 0u)
            {
                if (accA > 0.0)
                {
                    pr = accR / accA;
                    pg = accG / accA;
                    pb = accB / accA;
                }
                else
                {
                    pr = 0.0;
                    pg = 0.0;
                    pb = 0.0;
                }
                pa = accA;
            }
            else
            {
                float rem = 1.0 - accA;
                pr = accR + 65535.0 * rem;
                pg = accG + 65535.0 * rem;
                pb = accB + 65535.0 * rem;
                pa = 1.0;
            }

            outPacked[i].rg = packHalf2x16(vec2(pr / 65535.0, pg / 65535.0));
            outPacked[i].ba = packHalf2x16(vec2(pb / 65535.0, pa));
            outPacked[i].hp = packHalf2x16(vec2(1.0, 0.0));
        }
        """;

    internal static void ReleaseSharedResources()
    {
        lock (Sync)
        {
            if (cachedDisplay == 0) return;
            if (NativeEglGles31.EglMakeCurrent(cachedDisplay, cachedSurface, cachedSurface, cachedContext))
            {
                if (cachedProgram != 0)
                    NativeEglGles31.GlDeleteProgram(cachedProgram);
            }
            NativeEglGles31.DestroyHeadlessContext(cachedDisplay, cachedContext, cachedSurface, terminateDisplay: false);
            cachedDisplay = 0;
            cachedContext = 0;
            cachedSurface = 0;
            cachedProgram = 0;
        }
    }

    internal static IPicture Render(List<GpuPrimitive> primitives, List<float> polygonEdges, int width, int height, bool transparentBg)
    {
        int pc = primitives.Count;
        int pixelCount = checked(width * height);
        if (pixelCount <= 0 || pc == 0)
            throw new ArgumentException("Invalid render parameters: zero pixels or zero primitives.");

        var sw = Stopwatch.StartNew();

        var primInfo = new float[pc * 2];
        var primData = new float[pc * FloatsPerPrimitive];
        for (int i = 0; i < pc; i++)
        {
            var p = primitives[i];
            primInfo[i * 2 + 0] = p.Type;
            primInfo[i * 2 + 1] = p.Layer;
            int db = i * FloatsPerPrimitive;
            primData[db + 0] = p.R;
            primData[db + 1] = p.G;
            primData[db + 2] = p.B;
            primData[db + 3] = BitConverter.Int32BitsToSingle(BitConverter.HalfToUInt16Bits(p.A));
            primData[db + 4] = p.D0;
            primData[db + 5] = p.D1;
            primData[db + 6] = p.D2;
            primData[db + 7] = p.D3;
            primData[db + 8] = p.D4;
            primData[db + 9] = p.D5;
            primData[db + 10] = p.BBoxMinX;
            primData[db + 11] = p.BBoxMinY;
            primData[db + 12] = p.BBoxMaxX;
            primData[db + 13] = p.BBoxMaxY;
        }

        var bins = TileBinner.Build(primitives, width, height);
        var tileOffsets = ToFloatArray(bins.TileOffsets);
        var tileIndices = bins.TileIndices.Length > 0 ? ToFloatArray(bins.TileIndices) : [0f];
        var edges = polygonEdges.Count > 0 ? polygonEdges.ToArray() : new float[4];
        uint[] parameters =
        [
            (uint)pixelCount,
            (uint)width,
            (uint)height,
            transparentBg ? 1u : 0u,
            (uint)bins.TilesX,
            (uint)bins.TileSize,
            FloatsPerPrimitive,
        ];

        var pixels = new ResidentPixel[pixelCount];
        lock (Sync)
        {
            if (cachedDisplay == 0)
            {
                (cachedDisplay, cachedContext, cachedSurface) = NativeEglGles31.CreateHeadlessContext();
                try
                {
                    cachedProgram = NativeEglGles31.CompileComputeProgram(StaticComputeShader);
                }
                catch
                {
                    NativeEglGles31.DestroyHeadlessContext(cachedDisplay, cachedContext, cachedSurface, terminateDisplay: false);
                    cachedDisplay = 0;
                    cachedContext = 0;
                    cachedSurface = 0;
                    throw;
                }
            }
            else if (!NativeEglGles31.EglMakeCurrent(cachedDisplay, cachedSurface, cachedSurface, cachedContext))
            {
                throw new InvalidOperationException($"eglMakeCurrent failed: 0x{NativeEglGles31.EglGetError():X}.");
            }

            uint b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, bOut = 0, bParams = 0;
            try
            {
                b0 = CreateFloatBuffer(primInfo);
                b1 = CreateFloatBuffer(primData);
                b2 = CreateFloatBuffer(tileOffsets);
                b3 = CreateFloatBuffer(tileIndices);
                b4 = CreateFloatBuffer(edges);
                int outBytes = checked(pixelCount * ResidentPixel.Size);
                bOut = NativeEglGles31.CreateBuffer(outBytes);
                fixed (uint* pParams = parameters)
                    bParams = NativeEglGles31.CreateBuffer(parameters.Length * sizeof(uint), pParams, NativeEglGles31.GlStaticDraw);

                NativeEglGles31.GlUseProgram(cachedProgram);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 0, b0);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 1, b1);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 2, b2);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 3, b3);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 4, b4);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 5, bOut);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 6, bParams);
                NativeEglGles31.GlDispatchCompute((uint)((pixelCount + WorkGroupSize - 1) / WorkGroupSize), 1, 1);
                NativeEglGles31.GlMemoryBarrier(NativeEglGles31.GlShaderStorageBarrierBit | NativeEglGles31.GlBufferUpdateBarrierBit);
                NativeEglGles31.GlFinish();
                NativeEglGles31.CheckGlError("vector rasterize dispatch");

                NativeEglGles31.GlBindBuffer(NativeEglGles31.GlShaderStorageBuffer, bOut);
                void* mapped = NativeEglGles31.GlMapBufferRange(NativeEglGles31.GlShaderStorageBuffer, 0, outBytes, NativeEglGles31.GlMapReadBit);
                if (mapped is null)
                    throw new InvalidOperationException($"glMapBufferRange failed: 0x{NativeEglGles31.GlGetError():X}.");
                try
                {
                    fixed (ResidentPixel* dst = pixels)
                        System.Buffer.MemoryCopy(mapped, dst, outBytes, outBytes);
                }
                finally
                {
                    NativeEglGles31.GlUnmapBuffer(NativeEglGles31.GlShaderStorageBuffer);
                }
            }
            finally
            {
                NativeEglGles31.DeleteBuffer(b0);
                NativeEglGles31.DeleteBuffer(b1);
                NativeEglGles31.DeleteBuffer(b2);
                NativeEglGles31.DeleteBuffer(b3);
                NativeEglGles31.DeleteBuffer(b4);
                NativeEglGles31.DeleteBuffer(bOut);
                NativeEglGles31.DeleteBuffer(bParams);
                NativeEglGles31.EglMakeCurrent(cachedDisplay, 0, 0, 0);
            }
        }

        var rOut = new Half[pixelCount];
        var gOut = new Half[pixelCount];
        var bOutArr = new Half[pixelCount];
        var aOut = new Half[pixelCount];
        int alphaFlag = 0;
        Parallel.For(0, pixelCount, i =>
        {
            rOut[i] = pixels[i].Red;
            gOut[i] = pixels[i].Green;
            bOutArr[i] = pixels[i].Blue;
            aOut[i] = pixels[i].Alpha;
            if (aOut[i] < Half.One) Volatile.Write(ref alphaFlag, 1);
        });
        bool hasAlpha = alphaFlag != 0;

        Logger.LogDiagnostic($"HeadlessOpenGLVectorRasterizer done in {sw.Elapsed}.");
        return new PictureFP16(width, height)
        {
            r = rOut,
            g = gOut,
            b = bOutArr,
            a = hasAlpha ? aOut : null,
            HasAlphaChannel = hasAlpha,
        };
    }

    private static uint CreateFloatBuffer(float[] data)
    {
        fixed (float* ptr = data)
            return NativeEglGles31.CreateBuffer(checked((nint)Math.Max(1, data.Length) * sizeof(float)), ptr, NativeEglGles31.GlStaticDraw);
    }

    private static float[] ToFloatArray(int[] src)
    {
        var dst = new float[src.Length];
        for (int i = 0; i < src.Length; i++)
            dst[i] = src[i];
        return dst;
    }
}
