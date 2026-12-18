using ILGPU;
using Half = System.Half;
using GpuHalf = ILGPU.Half;
using ILGPU.Algorithms;
using ILGPU.Runtime;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Drawing.Vector;

using projectFrameCut.Render.WindowsRender;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Runtime.InteropServices;


namespace projectFrameCut.Render.HwAccelEngine.VectorRasterizer.Windows
{
    /// <summary>
    /// ILGPU-based vector rasterizer. Converts flattened GPU primitives to a raster
    /// <see cref="PictureFP16"/> via a per-pixel compute kernel.
    /// </summary>
    internal static class ILGpuVectorRasterizer
    {
        private static readonly RasterizedPictureCache s_pictureCache = new();

        /// <summary>
        /// Floats per primitive in the flat GPU buffer:
        /// r,g,b,a, d0..d5, bboxMinX, bboxMinY, bboxMaxX, bboxMaxY.
        /// </summary>
        private const int FloatsPerPrimitive = 14;

        /// <summary>Render primitives using the first available ILGPU accelerator.</summary>
        public static IPicture Render(VectorPicture canvas, List<GpuPrimitive> primitives,
            List<float> polygonEdges, int width, int height, bool transparentBg, int scaleFactor)
        {
            ulong uniqueId = canvas.GetUniqueID();
            if (s_pictureCache.TryGet(uniqueId, width, height, transparentBg,
                    false, scaleFactor, out var cached) && cached is not null)
                return cached;

            Logger.LogDiagnostic($"Ready to start GPU rasterization with {primitives.Count} primitives at {width}x{height} resolution.");
            var sw = Stopwatch.StartNew();
            using var deviceLease = AcceleratorsManager.AcquireExecution();
            var accel = PickAccelerator(deviceLease.Accelerators);
            if (accel == null)
                throw new InvalidOperationException("No ILGPU accelerator available for vector rasterization.");

            if (accel is ILGPU.Runtime.OpenCL.CLAccelerator cl && !cl.Capabilities.Float16)
                throw new NotSupportedException($"OpenCL device '{accel.Name}' requires cl_khr_fp16 for Half channels.");

            int pc = primitives.Count;
            int pixels = width * height;

            // --- Flatten primitives to GPU buffer ---
            // Layout per primitive: 2 ints (type, layer) + 14 floats
            // (r,g,b,a, d0..d5, bboxMinX, bboxMinY, bboxMaxX, bboxMaxY)
            var primInfo = new int[pc * 2];
            var primData = new float[pc * FloatsPerPrimitive];

            for (int i = 0; i < pc; i++)
            {
                var p = primitives[i];
                primInfo[i * 2 + 0] = p.Type;
                primInfo[i * 2 + 1] = p.Layer;
                primData[i * FloatsPerPrimitive + 0] = p.R;
                primData[i * FloatsPerPrimitive + 1] = p.G;
                primData[i * FloatsPerPrimitive + 2] = p.B;
                primData[i * FloatsPerPrimitive + 3] = BitConverter.Int32BitsToSingle(BitConverter.HalfToUInt16Bits(p.A));
                primData[i * FloatsPerPrimitive + 4] = p.D0;
                primData[i * FloatsPerPrimitive + 5] = p.D1;
                primData[i * FloatsPerPrimitive + 6] = p.D2;
                primData[i * FloatsPerPrimitive + 7] = p.D3;
                primData[i * FloatsPerPrimitive + 8] = p.D4;
                primData[i * FloatsPerPrimitive + 9] = p.D5;
                primData[i * FloatsPerPrimitive + 10] = p.BBoxMinX;
                primData[i * FloatsPerPrimitive + 11] = p.BBoxMinY;
                primData[i * FloatsPerPrimitive + 12] = p.BBoxMaxX;
                primData[i * FloatsPerPrimitive + 13] = p.BBoxMaxY;
            }

            // --- Bin primitives into tiles so each pixel only tests the
            // primitives that actually overlap its tile, instead of every
            // primitive in the scene. This turns an O(pixels * primitives)
            // kernel into roughly O(pixels * primitivesPerTile). ---
            var bins = TileBinner.Build(primitives, width, height);

            // Edge buffer for PolygonFill primitives (4 floats per edge).
            // Never allocate a zero-length GPU buffer.
            var edgeArray = polygonEdges.Count > 0 ? polygonEdges.ToArray() : new float[4];

            // --- Allocate GPU buffers ---
            using var dPrimInfo = accel.Allocate1D(primInfo);
            using var dPrimData = accel.Allocate1D(primData);
            using var dEdges = accel.Allocate1D(edgeArray);
            using var dTileOffsets = accel.Allocate1D(bins.TileOffsets);
            using var dTileIndices = accel.Allocate1D(bins.TileIndices);

            using var dOutR = accel.Allocate1D<GpuHalf>(pixels);
            using var dOutG = accel.Allocate1D<GpuHalf>(pixels);
            using var dOutB = accel.Allocate1D<GpuHalf>(pixels);
            using var dOutA = accel.Allocate1D<GpuHalf>(pixels);

            // --- Load & launch kernel ---
            var kernel = GetOrCreateKernel(accel);
            int transparent = transparentBg ? 1 : 0;

            bool syncNeeded = accel.AcceleratorType == AcceleratorType.OpenCL;
            if (syncNeeded)
            {
                using (ILGPUExecutionHelper.locker.EnterScope())
                {
                    kernel(pixels, dPrimInfo.View, dPrimData.View, dEdges.View,
                           width, height, transparent,
                           dTileOffsets.View, dTileIndices.View, bins.TilesX, bins.TileSize,
                           dOutR.View, dOutG.View, dOutB.View, dOutA.View);
                    accel.Synchronize();
                }
            }
            else
            {
                kernel(pixels, dPrimInfo.View, dPrimData.View, dEdges.View,
                       width, height, transparent,
                       dTileOffsets.View, dTileIndices.View, bins.TilesX, bins.TileSize,
                       dOutR.View, dOutG.View, dOutB.View, dOutA.View);
            }

            // --- Read back ---
            var rFloat = dOutR.GetAsArray1D();
            var gFloat = dOutG.GetAsArray1D();
            var bFloat = dOutB.GetAsArray1D();
            var aOut = MemoryMarshal.Cast<GpuHalf, Half>(dOutA.GetAsArray1D().AsSpan()).ToArray();

            // Read normalized Half channels.
            var rOut = new Half[pixels];
            var gOut = new Half[pixels];
            var bOut = new Half[pixels];

            // Convert & scan for alpha in parallel — this was previously a
            // single-threaded loop that could take a noticeable chunk of the
            // total render time on large canvases.
            int alphaFlag = 0;
            Parallel.For(0, pixels, i =>
            {
                rOut[i] = (Half)(float)rFloat[i];
                gOut[i] = (Half)(float)gFloat[i];
                bOut[i] = (Half)(float)bFloat[i];
                if (aOut[i] < Half.One) Volatile.Write(ref alphaFlag, 1);
            });
            var hasAlpha = alphaFlag != 0;
            Logger.LogDiagnostic($"Rasterization operation done within {sw.Elapsed}.");

            var result = new PictureFP16(width, height)
            {
                r = rOut,
                g = gOut,
                b = bOut,
                a = hasAlpha ? aOut : null,
                HasAlphaChannel = hasAlpha,
            };
            s_pictureCache.Add(uniqueId, width, height, transparentBg, false, scaleFactor, result);
            return result;
        }

        // ---------------------------------------------------------------
        // Kernel
        // ---------------------------------------------------------------

        /// <summary>
        /// Once a pixel's accumulated coverage reaches full opacity we stop
        /// processing further primitives for it. The traversal is
        /// front-to-back (top layer first) with "under" compositing, so this
        /// early-out is exact: primitives below a fully opaque pixel cannot
        /// contribute anything.
        /// </summary>

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Accelerator,
            Action<Index1D,
                ArrayView<int>, ArrayView<float>, ArrayView<float>,
                int, int, int,
                ArrayView<int>, ArrayView<int>, int, int,
                ArrayView<GpuHalf>, ArrayView<GpuHalf>, ArrayView<GpuHalf>, ArrayView<GpuHalf>>>
            KernelCache = new();

        private static Action<Index1D,
            ArrayView<int>, ArrayView<float>, ArrayView<float>,
            int, int, int,
            ArrayView<int>, ArrayView<int>, int, int,
            ArrayView<GpuHalf>, ArrayView<GpuHalf>, ArrayView<GpuHalf>, ArrayView<GpuHalf>>
        GetOrCreateKernel(Accelerator accel)
        {
            return KernelCache.GetValue(accel, static acc =>
                acc.LoadAutoGroupedStreamKernel((
                    Index1D i,
                    ArrayView<int> primInfo,   // 2 ints per primitive: type, layer
                    ArrayView<float> primData, // 14 floats per primitive: r,g,b,a, d0..d5, bbox
                    ArrayView<float> edges,    // 4 floats per polygon edge: x0,y0,x1,y1
                    int w, int h,
                    int transparentBg,
                    ArrayView<int> tileOffsets, // CSR offsets, length tilesX*tilesY + 1
                    ArrayView<int> tileIndices, // flat primitive indices per tile
                    int tilesX,
                    int tileSize,
                    ArrayView<GpuHalf> outR,
                    ArrayView<GpuHalf> outG,
                    ArrayView<GpuHalf> outB,
                    ArrayView<GpuHalf> outA) =>
                {
                    int x = i % w;
                    int y = i / w;
                    float cx = x + 0.5f;
                    float cy = y + 0.5f;

                    // Accumulated premultiplied colour + coverage.
                    float accR = 0f, accG = 0f, accB = 0f;
                    GpuHalf accA = (GpuHalf)0f;

                    // Only test primitives that overlap this pixel's tile
                    // instead of every primitive in the scene.
                    int tileX = x / tileSize;
                    int tileY = y / tileSize;
                    int tileIdx = tileY * tilesX + tileX;
                    int tileStart = tileOffsets[tileIdx];
                    int tileEnd = tileOffsets[tileIdx + 1];

                    // Traverse FRONT-TO-BACK (tile lists are stored in
                    // painter's-algorithm order, so walk them in reverse) and
                    // composite with the "under" operator. Most pixels only
                    // need to test the topmost covering primitive before the
                    // coverage saturates and the loop exits.
                    for (int ti = tileEnd - 1; ti >= tileStart; ti--)
                    {
                        int p = tileIndices[ti];
                        int type = primInfo[p * 2 + 0];
                        // layer = primInfo[p * 2 + 1]; // not needed — pre-sorted

                        int dataBase = p * 14;

                        float sr = primData[dataBase + 0];
                        float sg = primData[dataBase + 1];
                        float sb = primData[dataBase + 2];
                        GpuHalf sa = primData.Cast<GpuHalf>()[(dataBase + 3) * 2];

                        if (sa <= (GpuHalf)0f) continue;

                        // Cheap per-primitive bounding-box cull. Primitives
                        // that don't cover the current pixel are skipped
                        // before we run the (much more expensive) full
                        // coverage test.
                        float bbMinX = primData[dataBase + 10];
                        float bbMinY = primData[dataBase + 11];
                        float bbMaxX = primData[dataBase + 12];
                        float bbMaxY = primData[dataBase + 13];
                        if (cx < bbMinX || cx > bbMaxX || cy < bbMinY || cy > bbMaxY)
                            continue;

                        bool covered = false;

                        if (type == 2)
                        {
                            // ---- Polygon fill (non-zero winding) ----
                            int edgeStart = (int)primData[dataBase + 4];
                            int edgeCount = (int)primData[dataBase + 5];
                            int winding = 0;
                            for (int e = 0; e < edgeCount; e++)
                            {
                                int eb = (edgeStart + e) * 4;
                                float ex0 = edges[eb + 0];
                                float ey0 = edges[eb + 1];
                                float ex1 = edges[eb + 2];
                                float ey1 = edges[eb + 3];

                                // Half-open span [yMin, yMax) matches the CPU
                                // scanline filler and avoids double-counting
                                // at shared vertices.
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
                            // ---- Triangle fill ----
                            float v0x = primData[dataBase + 4];
                            float v0y = primData[dataBase + 5];
                            float v1x = primData[dataBase + 6];
                            float v1y = primData[dataBase + 7];
                            float v2x = primData[dataBase + 8];
                            float v2y = primData[dataBase + 9];

                            // Barycentric test (works for both CW and CCW)
                            float dX = cx - v0x, dY = cy - v0y;
                            float dX1 = v1x - v0x, dY1 = v1y - v0y;
                            float dX2 = v2x - v0x, dY2 = v2y - v0y;
                            float dot00 = dX1 * dX1 + dY1 * dY1;
                            float dot01 = dX1 * dX2 + dY1 * dY2;
                            float dot02 = dX1 * dX + dY1 * dY;
                            float dot11 = dX2 * dX2 + dY2 * dY2;
                            float dot12 = dX2 * dX + dY2 * dY;
                            float invDen = dot00 * dot11 - dot01 * dot01;
                            if (invDen != 0f)
                            {
                                float invDet = 1.0f / invDen;
                                float u = (dot11 * dot02 - dot01 * dot12) * invDet;
                                float v = (dot00 * dot12 - dot01 * dot02) * invDet;
                                covered = (u >= 0f && v >= 0f && u + v <= 1f);
                            }
                        }
                        else if (type == 1)
                        {
                            // ---- Stroke line ----
                            float x0 = primData[dataBase + 4];
                            float y0 = primData[dataBase + 5];
                            float x1 = primData[dataBase + 6];
                            float y1 = primData[dataBase + 7];
                            float thickness = primData[dataBase + 8];

                            float dx = x1 - x0;
                            float dy = y1 - y0;
                            float lenSq = dx * dx + dy * dy;
                            if (lenSq >= 1e-6f)
                            {
                                float t = ((cx - x0) * dx + (cy - y0) * dy) / lenSq;
                                if (t < 0f) t = 0f;
                                else if (t > 1f) t = 1f;

                                float nx = x0 + t * dx;
                                float ny = y0 + t * dy;
                                // Use ILGPU's intrinsic sqrt to avoid falling
                                // back to a host-side MathF.Sqrt call.
                                float dist = MathF.Sqrt((cx - nx) * (cx - nx) + (cy - ny) * (cy - ny));
                                covered = dist <= thickness * 0.5f;
                            }
                        }

                        if (!covered) continue;

                        // "Under" compositing: this primitive is behind
                        // everything accumulated so far, so it only fills the
                        // remaining transparent coverage.
                        GpuHalf contrib = sa * ((GpuHalf)1f - accA);
                        accR += sr * (float)contrib;
                        accG += sg * (float)contrib;
                        accB += sb * (float)contrib;
                        accA += contrib;

                        // Early-out: coverage saturated — primitives below
                        // this one cannot contribute anything.
                        if (accA >= (GpuHalf)1f) break;
                    }

                    float pr, pg, pb;
                    GpuHalf pa;
                    if (transparentBg != 0)
                    {
                        // Un-premultiply to straight alpha.
                        if (accA > (GpuHalf)0f)
                        {
                            pr = accR / (float)accA; pg = accG / (float)accA; pb = accB / (float)accA;
                        }
                        else
                        {
                            pr = 0f; pg = 0f; pb = 0f;
                        }
                        pa = accA;
                    }
                    else
                    {
                        // Composite over the opaque white background.
                        GpuHalf rem = (GpuHalf)1f - accA;
                        pr = accR + 65535f * (float)rem;
                        pg = accG + 65535f * (float)rem;
                        pb = accB + 65535f * (float)rem;
                        pa = (GpuHalf)1f;
                    }

                    outR[i] = (GpuHalf)(pr / 65535f);
                    outG[i] = (GpuHalf)(pg / 65535f);
                    outB[i] = (GpuHalf)(pb / 65535f);
                    outA[i] = pa;
                }));
        }

        // ---------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------

        /// <summary>Pick a non-CPU accelerator, preferring CUDA over others.</summary>
        private static Accelerator? PickAccelerator(Accelerator[] all)
        {
            if (all == null || all.Length == 0) return null;

            // Prefer CUDA, fall back to any non-CPU accelerator
            Accelerator? fallback = null;
            foreach (var a in all)
            {
                if (a.AcceleratorType == AcceleratorType.Cuda)
                    return a;
                if (a.AcceleratorType != AcceleratorType.CPU)
                    fallback = a;
            }
            return fallback;
        }

        private static ushort ClampUshort(float v)
        {
            if (v < 0f) return 0;
            if (v > 65535f) return 65535;
            return (ushort)v;
        }
    }
}
