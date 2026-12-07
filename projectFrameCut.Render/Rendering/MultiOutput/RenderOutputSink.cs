using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Shared;
using System.Collections.Concurrent;

namespace projectFrameCut.Render.Rendering;

/// <summary>
/// Encodes one render-output target on its own writer thread. The coordinator applies the marker's
/// Composition effects before queueing frames here.
/// </summary>
internal sealed class RenderOutputSink : IRenderOutputSink, IDisposable
{
    private readonly RenderOutputTarget target;
    private readonly string tempDirectory;
    private readonly int frameRate;
    private readonly string encoder;
    private readonly string pixelFormat;
    private readonly bool useHdr;
    private readonly int sampleRate;
    private readonly int channels;
    private readonly Func<IDisposable>? enterRuntime;
    private readonly IRenderContext? renderContext;
    private readonly string tempVideoPath;
    private readonly string tempAudioPath;
    private readonly string temporaryOutputPath;
    private readonly BlockingCollection<SinkFrame> queue = new(2);
    private readonly object gate = new();
    private VideoBuilder? builder;
    private AudioWriter? audioWriter;
    private Thread? writerThread;
    private Exception? failure;
    private int writtenFrames;
    private bool completed;
    private bool aborted;

    private sealed record SinkFrame(IPicture Picture, IAudioSamples<float>? Audio);

    public RenderOutputSink(RenderOutputTarget target, string tempDirectory, int frameRate, string encoder,
        string pixelFormat, bool useHdr, int sampleRate, int channels, Func<IDisposable>? enterRuntime = null,
        IRenderContext? renderContext = null)
    {
        this.target = target;
        this.tempDirectory = tempDirectory;
        this.frameRate = Math.Max(1, frameRate);
        this.encoder = string.IsNullOrWhiteSpace(encoder) ? "libx264" : encoder;
        this.pixelFormat = string.IsNullOrWhiteSpace(pixelFormat) ? "AV_PIX_FMT_YUV420P" : pixelFormat;
        this.useHdr = useHdr;
        this.sampleRate = sampleRate > 0 ? sampleRate : 48000;
        this.channels = channels > 0 ? channels : 2;
        this.enterRuntime = enterRuntime;
        this.renderContext = renderContext;
        Directory.CreateDirectory(tempDirectory);
        string extension = Path.GetExtension(target.OutputPath);
        if (string.IsNullOrWhiteSpace(extension)) extension = ".mp4";
        tempVideoPath = Path.Combine(tempDirectory, $"{target.OutputId:N}.video{extension}");
        tempAudioPath = Path.Combine(tempDirectory, $"{target.OutputId:N}.wav");
        temporaryOutputPath = Path.Combine(tempDirectory, $"{target.OutputId:N}.mux{extension}");
    }

    public int WrittenFrames => Volatile.Read(ref writtenFrames);

    public void Append(IPicture picture, IAudioSamples<float>? audio, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(picture);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(completed || aborted, this);
            if (failure is not null)
                throw new InvalidOperationException($"Render output '{target.Name}' failed: {failure.Message}", failure);
            writerThread ??= StartWriterThread();
        }
        try
        {
            while (!queue.TryAdd(new SinkFrame(picture, audio), 100, token))
            {
                if (failure is not null)
                    throw new InvalidOperationException($"Render output '{target.Name}' failed: {failure.Message}", failure);
                if (writerThread is { IsAlive: false })
                    throw new InvalidOperationException($"Render output '{target.Name}' writer stopped unexpectedly.");
            }
        }
        catch
        {
            picture.Dispose();
            throw;
        }
    }

    private Thread StartWriterThread()
    {
        var thread = new Thread(WriterLoop)
        {
            Name = $"Render output {target.Name}",
            IsBackground = true,
        };
        thread.Start();
        return thread;
    }

    private void WriterLoop()
    {
        using var runtime = enterRuntime?.Invoke();
        var previousContext = IRenderContext.Current;
        if (renderContext is not null) IRenderContext.Current = renderContext;
        try
        {
            foreach (var frame in queue.GetConsumingEnumerable())
            {
                try
                {
                    builder ??= CreateVideoBuilder();
                    builder.Append(checked((uint)writtenFrames), frame.Picture);
                    Interlocked.Increment(ref writtenFrames);
                    if (target.IncludeAudio && frame.Audio is { SampleCount: > 0 } audio)
                    {
                        audioWriter ??= CreateAudioWriter();
                        audioWriter.Append(audio);
                    }
                }
                finally
                {
                    frame.Picture.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            Logger.Log(ex, $"Render output writer '{target.Name}'");
        }
        finally
        {
            IRenderContext.Current = previousContext;
        }
    }

    private VideoBuilder CreateVideoBuilder()
    {
        string actualEncoder = string.IsNullOrWhiteSpace(target.Encoder) ? encoder : target.Encoder;
        string actualPixelFormat = string.IsNullOrWhiteSpace(target.PixelFormat) ? pixelFormat : target.PixelFormat;
        int actualFrameRate = target.FrameRate > 0 ? target.FrameRate : frameRate;
        var builder = useHdr
            ? new VideoBuilder(tempVideoPath, target.Width, target.Height, actualFrameRate, actualEncoder, actualPixelFormat, "HDRVideoWriterFP16")
            : new VideoBuilder(tempVideoPath, target.Width, target.Height, actualFrameRate, actualEncoder, actualPixelFormat);
        builder.BlockWrite = true;
        builder.DisposeFrameAfterEachWrite = true;
        builder.EnablePreview = false;
        builder.Duration = uint.MaxValue;
        if (target.BitRate is long bitRate && bitRate > 0)
            builder.Writer.BitRate = bitRate;
        return builder;
    }

    private AudioWriter CreateAudioWriter()
    {
        var writer = new AudioWriter(tempAudioPath, sampleRate, channels, "pcm_s16le");
        writer.Initialize();
        return writer;
    }

    public Task CompleteAsync(CancellationToken token)
    {
        lock (gate)
        {
            if (aborted) throw new OperationCanceledException(token);
            if (completed) return Task.CompletedTask;
            completed = true;
        }

        queue.CompleteAdding();
        writerThread?.Join();
        try
        {
            if (failure is not null)
                throw new InvalidOperationException($"Render output '{target.Name}' failed: {failure.Message}", failure);

            if (writtenFrames == 0)
            {
                CleanupTemporaryFiles();
                return Task.CompletedTask;
            }

            token.ThrowIfCancellationRequested();
            if (builder is not null)
            {
                builder.Writer.Finish();
                builder.Dispose();
                builder = null;
            }
            if (audioWriter is not null)
            {
                audioWriter.Finish();
                audioWriter.Dispose();
                audioWriter = null;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target.OutputPath)!);
            bool hasAudio = target.IncludeAudio && File.Exists(tempAudioPath) && new FileInfo(tempAudioPath).Length >= 256;
            if (hasAudio)
            {
                if (File.Exists(temporaryOutputPath)) File.Delete(temporaryOutputPath);
                VideoAudioMuxer.MuxFromFiles(tempVideoPath, tempAudioPath, temporaryOutputPath, true, cancellationToken: token);
                token.ThrowIfCancellationRequested();
                File.Move(temporaryOutputPath, target.OutputPath, true);
            }
            else
            {
                File.Move(tempVideoPath, target.OutputPath, true);
            }
            return Task.CompletedTask;
        }
        finally
        {
            builder?.Dispose();
            builder = null;
            audioWriter?.Dispose();
            audioWriter = null;
            while (queue.TryTake(out var pending)) pending.Picture.Dispose();
            CleanupTemporaryFiles();
        }
    }

    public void Abort()
    {
        lock (gate)
        {
            if (aborted) return;
            aborted = true;
        }
        try { queue.CompleteAdding(); }
        catch (InvalidOperationException) { }
        writerThread?.Join();
        while (queue.TryTake(out var frame)) frame.Picture.Dispose();
        builder?.Dispose();
        builder = null;
        audioWriter?.Dispose();
        audioWriter = null;
        CleanupTemporaryFiles();
    }

    private void CleanupTemporaryFiles()
    {
        foreach (var path in new[] { tempVideoPath, tempAudioPath, temporaryOutputPath })
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"Delete render output temporary file {path}");
            }
        }
    }

    public void Dispose()
    {
        if (!completed) Abort();
        queue.Dispose();
    }
}
