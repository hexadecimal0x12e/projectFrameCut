using projectFrameCut.Render.HwAccelEngine.Effect;

namespace projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;

/// <summary>
/// Produces a pure OpenGL ES 3.1 (#version 310 es) compute shader with zero vendor
/// extensions by packing the 6 FP16 ResidentPixel fields into 3 uints (exact same
/// 12-byte std430 layout) and using core ES 3.1 unpackHalf2x16 / packHalf2x16.
/// </summary>
internal static class OpenGLCompatShaders
{
    private static readonly Lazy<string> ResidentShader = new(() => ConvertResidentToCoreEs31(ResidentShaders.OpenGL));

    internal static string ResidentOpenGL => ResidentShader.Value;

    private static string ConvertResidentToCoreEs31(string source)
    {
        // Strip unsupported float16/16bit-storage extension requirements.
        source = source
            .Replace("#extension GL_EXT_shader_explicit_arithmetic_types_float16 : require\n", string.Empty, StringComparison.Ordinal)
            .Replace("#extension GL_EXT_shader_16bit_storage : require\n", string.Empty, StringComparison.Ordinal);

        // Replace 6 x float16_t struct with 3 x uint (identical 12-byte std430 layout).
        const string oldStruct = "struct ResidentKernelPixel { float16_t Red; float16_t Green; float16_t Blue; float16_t Alpha; float16_t Brightness; float16_t Padding; };";
        const string newStruct = "struct ResidentKernelPixel { uint rg; uint ba; uint hp; };";
        if (!source.Contains(oldStruct, StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected ResidentShaders.OpenGL struct layout.");
        source = source.Replace(oldStruct, newStruct, StringComparison.Ordinal);

        // ResultBuffer must allow read-modify-write atomicCompSwap (remove writeonly, add coherent).
        const string oldResultBuffer = "layout(std430, binding = 3) writeonly buffer ResultBuffer { ResidentKernelPixel dst[]; };";
        const string newResultBuffer = "layout(std430, binding = 3) coherent buffer ResultBuffer { ResidentKernelPixel dst[]; };";
        if (!source.Contains(oldResultBuffer, StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected ResidentShaders.OpenGL result buffer declaration.");
        source = source.Replace(oldResultBuffer, newResultBuffer, StringComparison.Ordinal);

        // Inject core ES 3.1 half-pack/unpack helpers right after ResultBuffer.
        const string helpers = """

            float ReadHalfU(int data, int i, int field, int high)
            {
                uint word = field == 0
                    ? (data == 0 ? src[i].rg : second[i].rg)
                    : field == 1
                        ? (data == 0 ? src[i].ba : second[i].ba)
                        : (data == 0 ? src[i].hp : second[i].hp);
                vec2 pair = unpackHalf2x16(word);
                return high != 0 ? pair.y : pair.x;
            }

            void StoreHalfU(int i, int field, int high, float value)
            {
                uint bits = packHalf2x16(vec2(value, 0.0)) & 0x0000FFFFu;
                uint mask = high != 0 ? 0x0000FFFFu : 0xFFFF0000u;
                uint shifted = high != 0 ? (bits << 16) : bits;
                if (field == 0)
                {
                    uint expected = dst[i].rg;
                    while (true)
                    {
                        uint prev = atomicCompSwap(dst[i].rg, expected, (expected & mask) | shifted);
                        if (prev == expected) break;
                        expected = prev;
                    }
                }
                else if (field == 1)
                {
                    uint expected = dst[i].ba;
                    while (true)
                    {
                        uint prev = atomicCompSwap(dst[i].ba, expected, (expected & mask) | shifted);
                        if (prev == expected) break;
                        expected = prev;
                    }
                }
                else
                {
                    uint expected = dst[i].hp;
                    while (true)
                    {
                        uint prev = atomicCompSwap(dst[i].hp, expected, (expected & mask) | shifted);
                        if (prev == expected) break;
                        expected = prev;
                    }
                }
            }
            """;
        source = source.Replace(newResultBuffer, newResultBuffer + helpers, StringComparison.Ordinal);

        // Replace HalfParameter intrinsic (core ES 3.1 uses unpackHalf2x16, not unpackFloat2x16).
        source = source.Replace("unpackFloat2x16(", "unpackHalf2x16(", StringComparison.Ordinal);

        // Replace direct buffer field accesses.
        source = source.Replace(
            "return c == 0 ? V((data == 0 ? src[i].Red : second[i].Red)) : c == 1 ? V((data == 0 ? src[i].Green : second[i].Green)) : V((data == 0 ? src[i].Blue : second[i].Blue));",
            "return c == 0 ? ReadHalfU(data, i, 0, 0) : c == 1 ? ReadHalfU(data, i, 0, 1) : ReadHalfU(data, i, 1, 0);",
            StringComparison.Ordinal);
        source = source.Replace(
            "return c == 3 ? (data == 0 ? src[i].Alpha : second[i].Alpha) : (data == 0 ? src[i].Brightness : second[i].Brightness);",
            "return c == 3 ? ReadHalfU(data, i, 1, 1) : ReadHalfU(data, i, 2, 0);",
            StringComparison.Ordinal);
        source = source.Replace("dst[i].Red = float16_t(value);", "StoreHalfU(i, 0, 0, value);", StringComparison.Ordinal);
        source = source.Replace("dst[i].Green = float16_t(value);", "StoreHalfU(i, 0, 1, value);", StringComparison.Ordinal);
        source = source.Replace("dst[i].Blue = float16_t(value);", "StoreHalfU(i, 1, 0, value);", StringComparison.Ordinal);
        source = source.Replace("dst[i].Alpha = value;", "StoreHalfU(i, 1, 1, value);", StringComparison.Ordinal);
        source = source.Replace("dst[i].Brightness = value;", "StoreHalfU(i, 2, 0, value);", StringComparison.Ordinal);

        source = source.Replace("src[i].Red", "ReadHalfU(0, i, 0, 0)", StringComparison.Ordinal);
        source = source.Replace("src[i].Green", "ReadHalfU(0, i, 0, 1)", StringComparison.Ordinal);
        source = source.Replace("src[i].Blue", "ReadHalfU(0, i, 1, 0)", StringComparison.Ordinal);
        source = source.Replace("src[i].Alpha", "ReadHalfU(0, i, 1, 1)", StringComparison.Ordinal);
        source = source.Replace("src[i].Brightness", "ReadHalfU(0, i, 2, 0)", StringComparison.Ordinal);

        // Replace remaining float16_t type/constructor tokens with float.
        source = source.Replace("float16_t", "float", StringComparison.Ordinal);
        return source;
    }
}
