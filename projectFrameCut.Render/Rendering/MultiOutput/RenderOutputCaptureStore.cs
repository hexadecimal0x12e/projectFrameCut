using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.ReadWriteConvert;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Collections.Concurrent;

namespace projectFrameCut.Render.Rendering;

/// <summary>
/// Stores lower-composition captures for render-output markers. Ordered composition can keep them
/// in memory; out-of-order and deferred composition use a VFD directory to keep the working set bounded.
/// </summary>
internal sealed class RenderOutputCaptureStore : IDisposable
{
    private readonly ConcurrentDictionary<(Guid Output, uint Frame, Guid Marker), IPicture> memory = new();
    private readonly HashSet<(Guid Output, uint Frame)> prepared = [];
    private readonly object gate = new();
    private IPictureEncoder? encoder;
    private string? directory;
    private bool disposed;

    public bool IsDiskBacked
    {
        get { lock (gate) return directory is not null; }
    }

    public string? DirectoryPath
    {
        get { lock (gate) return directory; }
    }

    public void UseDiskDirectory(string path, IPictureEncoder pictureEncoder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(pictureEncoder);
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(RenderOutputCaptureStore));
            if (memory.Count > 0)
                throw new InvalidOperationException("The capture store cannot switch to disk after captures were written.");
            directory = path;
            encoder = pictureEncoder;
            System.IO.Directory.CreateDirectory(path);
        }
    }

    public void PrepareFrame(Guid output, uint frame)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!prepared.Add((output, frame))) return;
            if (directory is not null)
            {
                var path = FrameDirectory(output, frame);
                try
                {
                    if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path, true);
                    System.IO.Directory.CreateDirectory(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Log(ex, $"Prepare render output capture directory {path}", nameof(RenderOutputCaptureStore));
                }
            }
            else
            {
                foreach (var key in memory.Keys.Where(k => k.Output == output && k.Frame == frame).ToArray())
                    if (memory.TryRemove(key, out var picture)) picture.Dispose();
            }
        }
    }

    public bool Write(Guid output, uint frame, Guid marker, IPicture picture, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(picture);
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var key = (output, frame, marker);
            if (directory is null)
            {
                if (memory.TryRemove(key, out var previous)) previous.Dispose();
                memory[key] = picture;
                return true;
            }
        }

        string path;
        string temporary;
        lock (gate) path = MarkerPath(output, frame, marker);
        temporary = path + $".{Guid.NewGuid():N}.tmp";
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
                encoder!.Save(picture as IPicture<Half> ?? throw new NotSupportedException("Render output captures must be FP16 pictures."), stream);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, $"Delete temporary render output capture {temporary}"); }
        }
        return false;
    }

    public bool TryRead(Guid output, uint frame, Guid marker, CancellationToken token, out IPicture? picture)
    {
        picture = null;
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (directory is null)
            {
                if (!memory.TryGetValue((output, frame, marker), out var stored)) return false;
                picture = EffectPictureProcessing.Copy(stored);
                return true;
            }
        }

        string path;
        lock (gate) path = MarkerPath(output, frame, marker);
        picture = null;
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan);
            token.ThrowIfCancellationRequested();
            if (!PictureExtensions.SharedVfdPictureDecoder.TryLoadFP16(stream, out var loaded) || loaded is null) return false;
            picture = loaded;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
            Logger.Log(ex, $"Read render output capture {path}", nameof(RenderOutputCaptureStore));
            return false;
        }
    }

    public bool TryTake(Guid output, uint frame, Guid marker, CancellationToken token, out IPicture? picture)
    {
        picture = null;
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (directory is null)
            {
                if (!memory.TryRemove((output, frame, marker), out picture)) return false;
                return true;
            }
        }

        string path;
        lock (gate) path = MarkerPath(output, frame, marker);
        picture = null;
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan);
            token.ThrowIfCancellationRequested();
            if (!PictureExtensions.SharedVfdPictureDecoder.TryLoadFP16(stream, out var loaded) || loaded is null) return false;
            picture = loaded;
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Log(ex, $"Delete consumed render output capture {path}"); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
            Logger.Log(ex, $"Take render output capture {path}", nameof(RenderOutputCaptureStore));
            return false;
        }
    }

    public bool Exists(Guid output, uint frame, Guid marker)
    {
        lock (gate)
        {
            if (disposed) return false;
            if (directory is null) return memory.ContainsKey((output, frame, marker));
            return File.Exists(MarkerPath(output, frame, marker));
        }
    }

    public void DeleteFrame(Guid output, uint frame)
    {
        lock (gate)
        {
            foreach (var key in memory.Keys.Where(k => k.Output == output && k.Frame == frame).ToArray())
                if (memory.TryRemove(key, out var picture)) picture.Dispose();
            if (directory is not null)
            {
                try
                {
                    var path = FrameDirectory(output, frame);
                    if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Log(ex, $"Delete render output capture frame {output}/{frame}", nameof(RenderOutputCaptureStore));
                }
            }
            prepared.Remove((output, frame));
        }
    }

    public void DeleteAll()
    {
        lock (gate)
        {
            foreach (var picture in memory.Values)
            {
                try { picture.Dispose(); }
                catch (Exception ex) { Logger.Log(ex, "Release render output capture"); }
            }
            memory.Clear();
            prepared.Clear();
            if (directory is not null)
            {
                try
                {
                    if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Log(ex, $"Delete render output capture directory {directory}", nameof(RenderOutputCaptureStore));
                }
            }
        }
    }

    private string FrameDirectory(Guid output, uint frame) =>
        System.IO.Path.Combine(directory!, output.ToString("N"), frame.ToString("D"));

    private string MarkerPath(Guid output, uint frame, Guid marker) =>
        System.IO.Path.Combine(FrameDirectory(output, frame), marker.ToString("N") + ".vfd");

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        DeleteAll();
    }
}
