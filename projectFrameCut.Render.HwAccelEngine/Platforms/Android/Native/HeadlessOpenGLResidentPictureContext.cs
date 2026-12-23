using System.Collections.Concurrent;
using projectFrameCut.Render.HwAccelEngine.Effect;

namespace projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;

/// <summary>
/// Headless OpenGL ES 3.1 compute backend using native libEGL.so and libGLESv3.so.
/// All EGL/GL calls are marshaled onto the context's dedicated owning thread.
/// </summary>
internal sealed unsafe class HeadlessOpenGLResidentPictureContext : ResidentPictureContext
{
    private readonly BlockingCollection<Action> queue = new();
    private readonly Thread worker;
    private nint display;
    private nint context;
    private nint surface;
    private uint program;

    private sealed class GlBuffer(HeadlessOpenGLResidentPictureContext owner, uint id, int length) : ResidentBuffer
    {
        internal readonly uint Id = id;
        internal override int Length => length;
        internal override void Destroy() => owner.Invoke(() =>
        {
            NativeEglGles31.DeleteBuffer(Id);
            return true;
        });
    }

    internal HeadlessOpenGLResidentPictureContext()
    {
        worker = new Thread(() =>
        {
            foreach (var action in queue.GetConsumingEnumerable())
                action();
        })
        {
            IsBackground = true,
            Name = "AndroidWorker GPU EGL"
        };
        worker.Start();

        try
        {
            Invoke(() =>
            {
                (display, context, surface) = NativeEglGles31.CreateHeadlessContext();
                program = NativeEglGles31.CompileComputeProgram(OpenGLCompatShaders.ResidentOpenGL);
                return true;
            });
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private T Invoke<T>(Func<T> action)
    {
        if (Thread.CurrentThread == worker)
            return action();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Add(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        return completion.Task.GetAwaiter().GetResult();
    }

    internal override bool SupportsBufferPack => true;

    protected override void CopyBuffer(ResidentBuffer source, ResidentBuffer destination, int destinationByteOffset)
    {
        BeginSubmission();
        Invoke(() =>
        {
            NativeEglGles31.GlBindBuffer(NativeEglGles31.GlCopyReadBuffer, ((GlBuffer)source).Id);
            NativeEglGles31.GlBindBuffer(NativeEglGles31.GlCopyWriteBuffer, ((GlBuffer)destination).Id);
            NativeEglGles31.GlCopyBufferSubData(NativeEglGles31.GlCopyReadBuffer, NativeEglGles31.GlCopyWriteBuffer, 0, checked((nint)destinationByteOffset), checked((nint)source.Length));
            NativeEglGles31.GlMemoryBarrier(NativeEglGles31.GlShaderStorageBarrierBit | NativeEglGles31.GlBufferUpdateBarrierBit);
            NativeEglGles31.CheckGlError("glCopyBufferSubData");
            return true;
        });
    }

    protected override ResidentBuffer CreateBuffer(int length) => Invoke(() =>
    {
        uint id = NativeEglGles31.CreateBuffer(checked((nint)length));
        return new GlBuffer(this, id, length);
    });

    protected override void WriteBuffer(ResidentBuffer buffer, byte[] values) => Invoke(() =>
    {
        NativeEglGles31.GlBindBuffer(NativeEglGles31.GlShaderStorageBuffer, ((GlBuffer)buffer).Id);
        fixed (byte* ptr = values)
            NativeEglGles31.GlBufferSubData(NativeEglGles31.GlShaderStorageBuffer, 0, checked((nint)values.Length), ptr);
        NativeEglGles31.CheckGlError("glBufferSubData");
        return true;
    });

    protected override byte[] Read(ResidentBuffer buffer) => Invoke(() =>
    {
        var b = (GlBuffer)buffer;
        NativeEglGles31.GlBindBuffer(NativeEglGles31.GlShaderStorageBuffer, b.Id);
        void* mapped = NativeEglGles31.GlMapBufferRange(NativeEglGles31.GlShaderStorageBuffer, 0, checked((nint)b.Length), NativeEglGles31.GlMapReadBit);
        if (mapped is null)
            throw new InvalidOperationException($"glMapBufferRange failed: 0x{NativeEglGles31.GlGetError():X}.");
        try
        {
            var data = new byte[b.Length];
            fixed (byte* dst = data)
                Buffer.MemoryCopy(mapped, dst, b.Length, b.Length);
            return data;
        }
        finally
        {
            NativeEglGles31.GlUnmapBuffer(NativeEglGles31.GlShaderStorageBuffer);
        }
    });

    protected override ResidentBuffer Dispatch(ResidentBuffer source, ResidentBuffer second, float[] parameters, int count)
    {
        BeginSubmission();
        var output = RentBuffer(checked((int)parameters[3] * (int)parameters[4] * ResidentPixel.Size));
        try
        {
            using var p = UploadBuffer(ResidentPixel.PackParameters(parameters));
            Invoke(() =>
            {
                NativeEglGles31.GlUseProgram(program);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 0, ((GlBuffer)source).Id);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 1, ((GlBuffer)second).Id);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 2, ((GlBuffer)p).Id);
                NativeEglGles31.GlBindBufferBase(NativeEglGles31.GlShaderStorageBuffer, 3, ((GlBuffer)output).Id);
                NativeEglGles31.GlDispatchCompute((uint)((count + 255) / 256), 1, 1);
                NativeEglGles31.GlMemoryBarrier(NativeEglGles31.GlShaderStorageBarrierBit | NativeEglGles31.GlBufferUpdateBarrierBit);
                NativeEglGles31.CheckGlError("glDispatchCompute");
                return true;
            });
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    protected override void Synchronize() => Invoke(() =>
    {
        NativeEglGles31.GlFinish();
        NativeEglGles31.CheckGlError("glFinish");
        return true;
    });

    protected override void Release()
    {
        try
        {
            if (display != 0 && worker.IsAlive)
            {
                Invoke(() =>
                {
                    if (program != 0)
                    {
                        NativeEglGles31.GlDeleteProgram(program);
                        program = 0;
                    }
                    NativeEglGles31.DestroyHeadlessContext(display, context, surface, terminateDisplay: false);
                    display = 0;
                    context = 0;
                    surface = 0;
                    return true;
                });
            }
        }
        finally
        {
            queue.CompleteAdding();
            if (Thread.CurrentThread != worker && worker.IsAlive)
                worker.Join(TimeSpan.FromSeconds(5));
            queue.Dispose();
        }
    }
}
