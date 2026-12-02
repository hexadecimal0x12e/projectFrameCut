using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Editing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class EditingEffectRuntime
{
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
