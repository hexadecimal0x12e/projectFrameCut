using System.Text;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.Drawing.Text.FontHelper;
using projectFrameCut.Drawing.Text.Typology;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.RenderAPIBase.VectorContent;

namespace SomePublisher;

/// <summary>
/// A resource-bound virtual video source that renders the text content of an
/// <see cref="ExampleResourceKind"/> (<c>.exppreset</c>) resource onto the frame.
/// </summary>
public sealed class ExamplePresetVirtualVideoSource : IResourceBoundVirtualVideoSource
{
    public const string SourceTypeName = "ExamplePresetTextSource";

    private static readonly Lazy<FontFace?> SystemFont = new(LoadSystemFont, isThreadSafe: true);

    private int _width = 1280;
    private int _height = 720;
    private PictureFP16? _cachedFrame;
    private bool _disposed;

    public string TypeName => SourceTypeName;
    public string FromPlugin => ExamplePluginConstants.PluginId;
    public string ResourceKind => ExampleResourceKind.Kind;
    public ProjectResourceBinding? BoundResource { get; set; }
    public ProjectResourcePackageContent? ResourcePackage { get; set; }
    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;

    public void Init(int width, int height, int fps, uint targetDuration, IPicture.PicturePixelMode targetPPB)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);

        _cachedFrame?.Dispose();
        _cachedFrame = RenderFrame(_width, _height, ExtractText());
    }

    public IPicture Generate(uint index, bool hasAlpha)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_cachedFrame is null)
            Init(_width, _height, 30, 1, IPicture.PicturePixelMode.Float16Picture);

        var source = _cachedFrame!;
        var red = (Half[])source.r.Clone();
        var green = (Half[])source.g.Clone();
        var blue = (Half[])source.b.Clone();
        if (hasAlpha)
        {
            var alpha = source.a is not null
                ? (Half[])source.a.Clone()
                : CreateOpaqueAlpha(source.Pixels);
            return new PictureFP16(source.Width, source.Height)
            {
                r = red,
                g = green,
                b = blue,
                a = alpha,
                HasAlphaChannel = true
            };
        }

        return PictureFP16.FromOwnedChannels(source.Width, source.Height, red, green, blue);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cachedFrame?.Dispose();
        _cachedFrame = null;
    }

    private string ExtractText()
    {
        if (ResourcePackage?.Files is { Count: > 0 } files)
        {
            byte[]? bytes = null;
            if (files.TryGetValue(ExampleResourceKind.CanonicalPayloadPath, out var canonical))
            {
                bytes = canonical;
            }
            else
            {
                var presetEntry = files.FirstOrDefault(pair =>
                    pair.Key.EndsWith(".exppreset", StringComparison.OrdinalIgnoreCase));
                bytes = presetEntry.Value ?? files.Values.FirstOrDefault();
            }

            if (bytes is { Length: > 0 })
            {
                var text = Encoding.UTF8.GetString(bytes)
                    .TrimStart('\uFEFF')
                    .Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Replace('\r', '\n');
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
        }

        if (!string.IsNullOrWhiteSpace(BoundResource?.Name))
            return BoundResource.Name;

        return "(empty .exppreset)";
    }

    private static PictureFP16 RenderFrame(int width, int height, string text)
    {
        const float bgR = 0.09f;
        const float bgG = 0.11f;
        const float bgB = 0.17f;

        var pixels = checked(width * height);
        var red = new Half[pixels];
        var green = new Half[pixels];
        var blue = new Half[pixels];
        Array.Fill(red, (Half)bgR);
        Array.Fill(green, (Half)bgG);
        Array.Fill(blue, (Half)bgB);

        var font = SystemFont.Value;
        if (font is not null)
        {
            var lines = text.Split('\n');
            var maxLineLength = lines.Max(line => line.Length);
            var fontSize = Math.Clamp(0.75f / Math.Max(1, lines.Length * 1.4f), 0.035f, 0.1f);
            if (maxLineLength > 24)
                fontSize = Math.Max(0.025f, fontSize * (24f / maxLineLength));

            var entry = new TextEntry
            {
                Text = text,
                FontName = font.FamilyName,
                FontSize = fontSize,
                X = 0.06f,
                Y = 0.12f,
                FillR = ushort.MaxValue,
                FillG = ushort.MaxValue,
                FillB = ushort.MaxValue,
                FillA = (Half)1f
            };

            var vectorPicture = new NormalTypesettingEngine().Layout(entry, font);
            using var rasterized = new CpuVectorPictureRasterizer().Convert(
                vectorPicture, width, height, transparentBackground: true, aaMode: AntiAliasMode.None);

            if (rasterized is IPicture<Half> fpText)
            {
                for (int i = 0; i < pixels; i++)
                {
                    float alpha = fpText.HasAlphaChannel && fpText.a is not null
                        ? Math.Clamp((float)fpText.a[i], 0f, 1f)
                        : 1f;
                    if (alpha <= 0f) continue;
                    float inv = 1f - alpha;
                    red[i] = (Half)((float)red[i] * inv + (float)fpText.r[i] * alpha);
                    green[i] = (Half)((float)green[i] * inv + (float)fpText.g[i] * alpha);
                    blue[i] = (Half)((float)blue[i] * inv + (float)fpText.b[i] * alpha);
                }
            }
            else if (rasterized is IPicture<byte> byteText)
            {
                for (int i = 0; i < pixels; i++)
                {
                    float alpha = byteText.HasAlphaChannel && byteText.a is not null
                        ? Math.Clamp((float)byteText.a[i], 0f, 1f)
                        : 1f;
                    if (alpha <= 0f) continue;
                    float inv = 1f - alpha;
                    red[i] = (Half)((float)red[i] * inv + byteText.r[i] / 255f * alpha);
                    green[i] = (Half)((float)green[i] * inv + byteText.g[i] / 255f * alpha);
                    blue[i] = (Half)((float)blue[i] * inv + byteText.b[i] / 255f * alpha);
                }
            }
        }
        else
        {
            // Fallback subtle border when no system font is available.
            var borderR = (Half)0.35f;
            var borderG = (Half)0.55f;
            var borderB = (Half)0.9f;
            int thickness = Math.Clamp(Math.Min(width, height) / 40, 1, 8);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (x < thickness || x >= width - thickness || y < thickness || y >= height - thickness)
                    {
                        int i = y * width + x;
                        red[i] = borderR;
                        green[i] = borderG;
                        blue[i] = borderB;
                    }
                }
            }
        }

        return PictureFP16.FromOwnedChannels(width, height, red, green, blue);
    }

    private static Half[] CreateOpaqueAlpha(int pixels)
    {
        var alpha = new Half[pixels];
        Array.Fill(alpha, Half.One);
        return alpha;
    }

    private static FontFace? LoadSystemFont()
    {
        foreach (var path in CandidateFontPaths())
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try
            {
                var loaded = FontFace.AutoLoad(path);
                if (loaded.Length > 0)
                    return loaded[0];
            }
            catch
            {
                // Try next system font candidate.
            }
        }
        return null;
    }

    private static IEnumerable<string> CandidateFontPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            var fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrWhiteSpace(fontsDir))
            {
                yield return Path.Combine(fontsDir, "msyh.ttc");
                yield return Path.Combine(fontsDir, "simhei.ttf");
                yield return Path.Combine(fontsDir, "segoeui.ttf");
                yield return Path.Combine(fontsDir, "arial.ttf");
                yield return Path.Combine(fontsDir, "consola.ttf");
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Fonts/PingFang.ttc";
            yield return "/System/Library/Fonts/STHeiti Medium.ttc";
            yield return "/System/Library/Fonts/Helvetica.ttc";
            yield return "/System/Library/Fonts/Supplemental/Arial.ttf";
        }
        else
        {
            yield return "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc";
            yield return "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf";
            yield return "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf";
        }
    }
}
