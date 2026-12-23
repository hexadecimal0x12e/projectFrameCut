using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Drawing.Processing.Converting;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.Drawing.Text.FontHelper;
using projectFrameCut.Drawing.Text.Typology;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Editing;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class EditingEffectRuntime : IAssetMediaRuntime
{
    private const int MaxImageThumbnailSize = 320;

    public void ProbeAsset(AssetItem asset)
    {
        var path = asset.Path!;
        if (asset.AssetType is AssetType.Video or AssetType.Audio && !Ensured())
            throw new InvalidOperationException("The media probe runtime is unavailable.");
        switch (asset.AssetType)
        {
            case AssetType.Video:
                using (var video = PluginManager.CreateVideoSource(path))
                {
                    video.Initialize();
                    asset.Duration = video.TotalFrames;
                    asset.SecondPerFrame = video.Fps > 0 ? (float)(1 / video.Fps) : -1;
                    asset.Width = video.Width;
                    asset.Height = video.Height;
                    try { asset.BitPerPixel = FFmpegHelper.DetectVideoBitDepth(path); }
                    catch (Exception ex) { Logger.Log(ex, $"Read video bit depth for '{asset.Name}'"); }
                }
                break;
            case AssetType.Audio:
                using (var audio = PluginManager.CreateAudioSource(path))
                {
                    audio.Initialize();
                    asset.Duration = audio.Duration;
                    asset.SecondPerFrame = 1;
                }
                break;
            case AssetType.Image:
                try
                {
                    using var image = PictureFP16.Load(path);
                    asset.Width = image.Width;
                    asset.Height = image.Height;
                }
                catch (Exception ex) { Logger.Log(ex, $"Read image metadata for '{asset.Name}'"); }
                break;
            case AssetType.VectorComposition:
                if (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
                    _ = SVGToVectorElement.ImportFromFile(path);
                else
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(path));
                    if (json.RootElement.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                        throw new InvalidDataException("Invalid vector asset.");
                }
                break;
        }
    }

    public void ProbePayload(AssetItem asset, Func<Stream> openStream, long length)
    {
        if (asset.AssetType == AssetType.Video && Ensured())
        {
            using var video = PluginManager.CreateVideoSourceFromStream(openStream(), length, Path.GetExtension(asset.Name));
            video.Initialize();
            asset.Duration = video.TotalFrames;
            asset.SecondPerFrame = video.Fps > 0 ? (float)(1 / video.Fps) : -1;
            asset.Width = video.Width;
            asset.Height = video.Height;
            return;
        }
        using var temporary = CreateTemporaryPayload(openStream, Path.GetExtension(asset.Name));
        string original = asset.Path ?? string.Empty;
        asset.Path = temporary.Path;
        try { ProbeAsset(asset); }
        finally { asset.Path = original; }
        if (asset.AssetType == AssetType.Image && (asset.Width <= 0 || asset.Height <= 0))
            TryProbeImageWithFrame(asset, openStream, length);
    }

    private static bool TryProbeImageWithFrame(AssetItem asset, Func<Stream> openStream, long length)
    {
        try
        {
            using var video = PluginManager.CreateVideoSourceFromStream(openStream(), length, Path.GetExtension(asset.Name));
            video.Initialize();
            if (video.Width > 0 && video.Height > 0)
            {
                asset.Width = video.Width;
                asset.Height = video.Height;
                return true;
            }
            using var frame = video.GetFrame(0U);
            if (frame.Width > 0 && frame.Height > 0)
            {
                asset.Width = frame.Width;
                asset.Height = frame.Height;
                return true;
            }
        }
        catch (Exception ex) { Logger.Log(ex, $"Probe image payload '{asset.Name}'"); }
        return false;
    }

    public void WritePayloadThumbnail(AssetItem asset, string destination, Func<Stream> openStream, long length)
    {
        if (asset.AssetType == AssetType.Video && Ensured())
        {
            using var video = PluginManager.CreateVideoSourceFromStream(openStream(), length, Path.GetExtension(asset.Name));
            video.Initialize();
            using var frame = video.GetFrame(0U);
            frame.SaveToPng(destination);
            return;
        }
        using var temporary = CreateTemporaryPayload(openStream, Path.GetExtension(asset.Name));
        string original = asset.Path ?? string.Empty;
        asset.Path = temporary.Path;
        try
        {
            if (asset.AssetType == AssetType.Image)
            {
                try
                {
                    using var image = PictureFP16.Load(temporary.Path);
                    SaveImageThumbnail(image, destination);
                    return;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                    // The drawing library only decodes PNG/VFD directly. Decode JPEG and
                    // other image formats through the bundled FFmpeg build instead.
                    if (TryWriteImageWithFrame(asset, destination, openStream, length)) return;
                    throw;
                }
            }
            WriteAssetThumbnail(asset, destination);
        }
        finally { asset.Path = original; }
    }

    public void WritePayloadTimelineThumbnails(AssetItem asset, string directory, Func<Stream> openStream, long length,
        CancellationToken ct)
    {
        if (!Ensured()) throw new InvalidOperationException("The media probe runtime is unavailable.");
        using var video = PluginManager.CreateVideoSourceFromStream(openStream(), length, Path.GetExtension(asset.Name));
        video.Initialize();
        for (uint frame = 0; frame < video.TotalFrames && frame < 1800; frame += 30)
        {
            ct.ThrowIfCancellationRequested();
            var path = System.IO.Path.Combine(directory, $"{frame}.png");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".png";
            try
            {
                using var source = video.GetFrame(frame);
                using var resized = source.Resize(320, Math.Max(1, (int)(320d * source.Height / source.Width)), false);
                resized.SaveToPng(temp);
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    private static bool TryWriteImageWithFrame(AssetItem asset, string destination, Func<Stream> openStream, long length)
    {
        try
        {
            using var video = PluginManager.CreateVideoSourceFromStream(openStream(), length, Path.GetExtension(asset.Name));
            video.Initialize();
            using var frame = video.Width > 0 && video.Height > 0
                && ComputeThumbnailSize(video.Width, video.Height) is var size
                ? video.GetFrame(0U, size.Width, size.Height)
                : video.GetFrame(0U);
            SaveImageThumbnail(frame, destination);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Generate payload image thumbnail '{asset.Name}'");
            return false;
        }
    }

    private static (int Width, int Height) ComputeThumbnailSize(int width, int height)
    {
        int maxDimension = Math.Max(width, height);
        if (maxDimension <= MaxImageThumbnailSize) return (width, height);
        double scale = (double)MaxImageThumbnailSize / maxDimension;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static void SaveImageThumbnail(IPicture image, string destination)
    {
        IPicture? resized = null;
        IPicture? sdr = null;
        try
        {
            var output = image;
            var (width, height) = ComputeThumbnailSize(image.Width, image.Height);
            if (width != image.Width || height != image.Height)
            {
                var candidate = image.Resize(width, height, false);
                if (!ReferenceEquals(candidate, image)) resized = candidate;
                output = candidate;
            }
            if (output is IHDRPicture<Half> hdr)
            {
                sdr = hdr.DegradeToSDR(HDRImageDegradeToSDRMode.NormalizeBrightnessToRGB);
                output = sdr;
            }
            output.SaveToPng(destination);
        }
        finally
        {
            sdr?.Dispose();
            resized?.Dispose();
        }
    }

    private void WriteImageThumbnail(AssetItem asset, string destination)
    {
        try
        {
            using var image = PictureFP16.Load(asset.Path!);
            SaveImageThumbnail(image, destination);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            // The drawing library only decodes PNG/VFD directly. Decode JPEG and
            // other image formats through the bundled FFmpeg build instead.
            if (!Ensured()) throw;
            using var video = PluginManager.CreateVideoSource(asset.Path!);
            video.Initialize();
            using var frame = video.Width > 0 && video.Height > 0
                && ComputeThumbnailSize(video.Width, video.Height) is var size
                ? video.GetFrame(0U, size.Width, size.Height)
                : video.GetFrame(0U);
            SaveImageThumbnail(frame, destination);
        }
    }

    private static TemporaryPayloadFile CreateTemporaryPayload(Func<Stream> openStream, string extension)
    {
        if (extension.Length is < 2 or > 21 || extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)))
            extension = ".bin";
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "projectFrameCut",
            "payload-" + Guid.NewGuid().ToString("N") + extension);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        using (var input = openStream())
        using (var output = File.Create(path))
            input.CopyTo(output);
        return new TemporaryPayloadFile(path);
    }

    private sealed class TemporaryPayloadFile(string path) : IDisposable
    {
        public string Path { get; } = path;
        public void Dispose()
        {
            try { File.Delete(Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, "Delete temporary payload file"); }
        }
    }

    public void WriteAssetThumbnail(AssetItem asset, string destination)
    {
        switch (asset.AssetType)
        {
            case AssetType.Image:
                WriteImageThumbnail(asset, destination);
                break;
            case AssetType.Video:
                using (var video = PluginManager.CreateVideoSource(asset.Path!))
                {
                    video.Initialize();
                    using var frame = video.GetFrame(0U);
                    frame.SaveToPng(destination);
                }
                break;
            case AssetType.Audio:
                try
                {
                    using var cover = MediaCoverReader.Read(asset.Path!);
                    if (cover is not null)
                    {
                        cover.SaveToPng(destination);
                        return;
                    }
                }
                catch (Exception ex) { Logger.Log(ex, $"Read cover for '{asset.Name}'"); }
                using (var image = typeof(EditingEffectRuntime).Assembly.GetManifestResourceStream("projectFrameCut.Render.Resource.UnknownMusic.png")!)
                using (var output = File.Create(destination))
                    image.CopyTo(output);
                break;
            case AssetType.Font:
                try
                {
                    using var fontFace = FontFace.Load(asset.Path!);
                    var text = new TextEntry
                    {
                        Text = "Hello, world!", FontName = fontFace.FamilyName,
                        FontSize = 72f / 640f, X = 10f / 640f, Y = 240f / 480f, FillA = Half.One
                    };
                    var canvas = new NormalTypesettingEngine().Layout(text, fontFace);
                    using var picture = IVectorContentClip.GlobalDefaultRasterizer.Convert(canvas, 640, 480,
                        transparentBackground: false, aaMode: AntiAliasMode.SSAA8x);
                    picture.SaveToPng(destination);
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, $"Generate font preview for '{asset.Name}'");
                    using var picture = PictureFP16.GenerateSolidColor(640, 480, Half.One, Half.One, Half.One, null);
                    picture.SaveToPng(destination);
                }
                break;
        }
    }

    public void EncodeAssetProxy(string source, string destination)
    {
        if (!Ensured()) throw new InvalidOperationException("The proxy encoder is unavailable.");
        VideoResizer.ReencodeToResolution(source, destination, 1280, 720, "libx264");
    }

    public void WriteAssetTimelineThumbnails(AssetItem asset, string directory, CancellationToken ct)
    {
        if (!Ensured()) throw new InvalidOperationException("The media probe runtime is unavailable.");
        using var video = PluginManager.CreateVideoSource(asset.Path!);
        video.Initialize();
        for (uint frame = 0; frame < video.TotalFrames && frame < 1800; frame += 30)
        {
            ct.ThrowIfCancellationRequested();
            var path = System.IO.Path.Combine(directory, $"{frame}.png");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".png";
            try
            {
                using var source = video.GetFrame(frame);
                using var resized = source.Resize(320, Math.Max(1, (int)(320d * source.Height / source.Width)), false);
                resized.SaveToPng(temp);
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    public AssetItem ProbeReplacement(ProjectAssetFile file, string path)
    {
        if ((file.ClipTypes.Contains(ClipMode.VideoClip) || file.ClipTypes.Contains(ClipMode.AudioClip)) && !Ensured())
            throw new InvalidOperationException("The media probe runtime is unavailable.");
        path = System.IO.Path.GetFullPath(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
        var asset = new AssetItem { Name = file.Name, Path = path, IsReference = true, AssetType = AssetItem.GetAssetType(path) };
        if (file.ClipTypes.Contains(ClipMode.PhotoClip))
        {
            using var picture = PictureFP16.Load(path);
            asset.Width = picture.Width;
            asset.Height = picture.Height;
            asset.ThumbnailPath = path;
        }
        if (file.ClipTypes.Contains(ClipMode.VideoClip))
        {
            using var source = PluginManager.CreateVideoSource(path);
            source.Initialize();
            asset.Width = source.Width;
            asset.Height = source.Height;
            asset.Duration = source.TotalFrames;
            asset.SecondPerFrame = source.Fps > 0 ? (float)(1 / source.Fps) : -1;
        }
        if (file.ClipTypes.Contains(ClipMode.AudioClip))
        {
            using var source = PluginManager.CreateAudioSource(path);
            if (source.SamplePerSecond <= 0) throw new InvalidDataException("The selected file has no readable audio stream.");
            if (!file.ClipTypes.Contains(ClipMode.VideoClip))
            {
                asset.Duration = source.Duration;
                asset.SecondPerFrame = 1;
            }
        }
        return asset;
    }
}
