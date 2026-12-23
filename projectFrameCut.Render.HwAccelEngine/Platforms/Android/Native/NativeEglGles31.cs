using System.Runtime.InteropServices;
using System.Text;

namespace projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;

/// <summary>
/// Direct P/Invoke bindings to Android system libEGL.so and libGLESv3.so for headless compute.
/// Works identically in MAUI Android (net11.0-android) and headless Bionic workers (linux-bionic-*).
/// </summary>
internal static unsafe class NativeEglGles31
{
    private const string EglLib = "libEGL.so";
    private const string GlesLib = "libGLESv3.so";

    internal const int EglNone = 0x3038;
    internal const int EglRedSize = 0x3024;
    internal const int EglGreenSize = 0x3023;
    internal const int EglBlueSize = 0x3022;
    internal const int EglSurfaceType = 0x3033;
    internal const int EglPbufferBit = 0x0001;
    internal const int EglRenderableType = 0x3040;
    internal const int EglOpenglEs3Bit = 0x0040;
    internal const int EglContextClientVersion = 0x3098;
    internal const int EglWidth = 0x3057;
    internal const int EglHeight = 0x3056;
    internal const int EglDefaultDisplay = 0;
    internal const int EglSuccess = 0x3000;

    internal const uint GlNoError = 0;
    internal const uint GlVendor = 0x1F00;
    internal const uint GlRenderer = 0x1F01;
    internal const uint GlVersion = 0x1F02;
    internal const uint GlComputeShader = 0x91B9;
    internal const uint GlCompileStatus = 0x8B81;
    internal const uint GlLinkStatus = 0x8B82;
    internal const uint GlInfoLogLength = 0x8B84;
    internal const uint GlShaderStorageBuffer = 0x90D2;
    internal const uint GlDynamicCopy = 0x88EA;
    internal const uint GlStaticDraw = 0x88E4;
    internal const uint GlMapReadBit = 0x0001;
    internal const uint GlCopyReadBuffer = 0x8F36;
    internal const uint GlCopyWriteBuffer = 0x8F37;
    internal const uint GlShaderStorageBarrierBit = 0x00002000;
    internal const uint GlBufferUpdateBarrierBit = 0x00000200;

    [DllImport(EglLib, EntryPoint = "eglGetDisplay")]
    internal static extern nint EglGetDisplay(nint displayId);

    [DllImport(EglLib, EntryPoint = "eglInitialize")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EglInitialize(nint display, out int major, out int minor);

    [DllImport(EglLib, EntryPoint = "eglChooseConfig")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EglChooseConfig(nint display, int[] attribList, out nint config, int configSize, out int numConfig);

    [DllImport(EglLib, EntryPoint = "eglCreateContext")]
    internal static extern nint EglCreateContext(nint display, nint config, nint shareContext, int[] attribList);

    [DllImport(EglLib, EntryPoint = "eglCreatePbufferSurface")]
    internal static extern nint EglCreatePbufferSurface(nint display, nint config, int[] attribList);

    [DllImport(EglLib, EntryPoint = "eglMakeCurrent")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EglMakeCurrent(nint display, nint draw, nint read, nint context);

    [DllImport(EglLib, EntryPoint = "eglDestroySurface")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EglDestroySurface(nint display, nint surface);

    [DllImport(EglLib, EntryPoint = "eglDestroyContext")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EglDestroyContext(nint display, nint context);

    [DllImport(EglLib, EntryPoint = "eglTerminate")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EglTerminate(nint display);

    [DllImport(EglLib, EntryPoint = "eglGetError")]
    internal static extern int EglGetError();

    [DllImport(GlesLib, EntryPoint = "glGetError")]
    internal static extern uint GlGetError();

    [DllImport(GlesLib, EntryPoint = "glGetString")]
    internal static extern byte* GlGetString(uint name);

    [DllImport(GlesLib, EntryPoint = "glCreateShader")]
    internal static extern uint GlCreateShader(uint type);

    [DllImport(GlesLib, EntryPoint = "glShaderSource")]
    internal static extern void GlShaderSource(uint shader, int count, byte** @string, int* length);

    [DllImport(GlesLib, EntryPoint = "glCompileShader")]
    internal static extern void GlCompileShader(uint shader);

    [DllImport(GlesLib, EntryPoint = "glGetShaderiv")]
    internal static extern void GlGetShaderiv(uint shader, uint pname, out int param);

    [DllImport(GlesLib, EntryPoint = "glGetShaderInfoLog")]
    internal static extern void GlGetShaderInfoLog(uint shader, int bufSize, out int length, byte* infoLog);

    [DllImport(GlesLib, EntryPoint = "glDeleteShader")]
    internal static extern void GlDeleteShader(uint shader);

    [DllImport(GlesLib, EntryPoint = "glCreateProgram")]
    internal static extern uint GlCreateProgram();

    [DllImport(GlesLib, EntryPoint = "glAttachShader")]
    internal static extern void GlAttachShader(uint program, uint shader);

    [DllImport(GlesLib, EntryPoint = "glLinkProgram")]
    internal static extern void GlLinkProgram(uint program);

    [DllImport(GlesLib, EntryPoint = "glGetProgramiv")]
    internal static extern void GlGetProgramiv(uint program, uint pname, out int param);

    [DllImport(GlesLib, EntryPoint = "glGetProgramInfoLog")]
    internal static extern void GlGetProgramInfoLog(uint program, int bufSize, out int length, byte* infoLog);

    [DllImport(GlesLib, EntryPoint = "glUseProgram")]
    internal static extern void GlUseProgram(uint program);

    [DllImport(GlesLib, EntryPoint = "glDeleteProgram")]
    internal static extern void GlDeleteProgram(uint program);

    [DllImport(GlesLib, EntryPoint = "glGenBuffers")]
    internal static extern void GlGenBuffers(int n, uint* buffers);

    [DllImport(GlesLib, EntryPoint = "glBindBuffer")]
    internal static extern void GlBindBuffer(uint target, uint buffer);

    [DllImport(GlesLib, EntryPoint = "glBufferData")]
    internal static extern void GlBufferData(uint target, nint size, void* data, uint usage);

    [DllImport(GlesLib, EntryPoint = "glBufferSubData")]
    internal static extern void GlBufferSubData(uint target, nint offset, nint size, void* data);

    [DllImport(GlesLib, EntryPoint = "glCopyBufferSubData")]
    internal static extern void GlCopyBufferSubData(uint readTarget, uint writeTarget, nint readOffset, nint writeOffset, nint size);

    [DllImport(GlesLib, EntryPoint = "glBindBufferBase")]
    internal static extern void GlBindBufferBase(uint target, uint index, uint buffer);

    [DllImport(GlesLib, EntryPoint = "glDeleteBuffers")]
    internal static extern void GlDeleteBuffers(int n, uint* buffers);

    [DllImport(GlesLib, EntryPoint = "glMapBufferRange")]
    internal static extern void* GlMapBufferRange(uint target, nint offset, nint length, uint access);

    [DllImport(GlesLib, EntryPoint = "glUnmapBuffer")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GlUnmapBuffer(uint target);

    [DllImport(GlesLib, EntryPoint = "glDispatchCompute")]
    internal static extern void GlDispatchCompute(uint numGroupsX, uint numGroupsY, uint numGroupsZ);

    [DllImport(GlesLib, EntryPoint = "glMemoryBarrier")]
    internal static extern void GlMemoryBarrier(uint barriers);

    [DllImport(GlesLib, EntryPoint = "glFinish")]
    internal static extern void GlFinish();

    internal static string? GetGlString(uint name)
    {
        var ptr = GlGetString(name);
        return ptr is null ? null : Marshal.PtrToStringUTF8((nint)ptr);
    }

    internal static void CheckGlError(string operation)
    {
        uint error = GlGetError();
        if (error != GlNoError)
            throw new InvalidOperationException($"OpenGL ES {operation} failed: 0x{error:X}.");
    }

    internal static uint CompileComputeProgram(string shaderSource)
    {
        uint shader = GlCreateShader(GlComputeShader);
        if (shader == 0)
            throw new InvalidOperationException($"glCreateShader failed: 0x{GlGetError():X}.");

        try
        {
            var utf8 = Encoding.UTF8.GetBytes(shaderSource);
            fixed (byte* srcPtr = utf8)
            {
                byte* pSrc = srcPtr;
                int len = utf8.Length;
                GlShaderSource(shader, 1, &pSrc, &len);
            }

            GlCompileShader(shader);
            GlGetShaderiv(shader, GlCompileStatus, out int compiled);
            if (compiled == 0)
                throw new NotSupportedException($"OpenGL ES compute shader compilation failed: {GetShaderInfoLog(shader)}");

            uint program = GlCreateProgram();
            if (program == 0)
                throw new InvalidOperationException($"glCreateProgram failed: 0x{GlGetError():X}.");

            try
            {
                GlAttachShader(program, shader);
                GlLinkProgram(program);
                GlGetProgramiv(program, GlLinkStatus, out int linked);
                if (linked == 0)
                    throw new NotSupportedException($"OpenGL ES compute program link failed: {GetProgramInfoLog(program)}");
                return program;
            }
            catch
            {
                GlDeleteProgram(program);
                throw;
            }
        }
        finally
        {
            GlDeleteShader(shader);
        }
    }

    internal static string GetShaderInfoLog(uint shader)
    {
        GlGetShaderiv(shader, GlInfoLogLength, out int len);
        if (len <= 1) return string.Empty;
        var buf = new byte[len];
        fixed (byte* ptr = buf)
        {
            GlGetShaderInfoLog(shader, len, out int actual, ptr);
            return actual > 0 ? Encoding.UTF8.GetString(buf, 0, actual) : string.Empty;
        }
    }

    internal static string GetProgramInfoLog(uint program)
    {
        GlGetProgramiv(program, GlInfoLogLength, out int len);
        if (len <= 1) return string.Empty;
        var buf = new byte[len];
        fixed (byte* ptr = buf)
        {
            GlGetProgramInfoLog(program, len, out int actual, ptr);
            return actual > 0 ? Encoding.UTF8.GetString(buf, 0, actual) : string.Empty;
        }
    }

    internal static (nint display, nint context, nint surface) CreateHeadlessContext(nint sharedDisplay = 0)
    {
        nint display = sharedDisplay != 0 ? sharedDisplay : EglGetDisplay(EglDefaultDisplay);
        if (display == 0)
            throw new NotSupportedException("EGL default display is unavailable.");

        if (sharedDisplay == 0 && !EglInitialize(display, out _, out _))
            throw new NotSupportedException($"eglInitialize failed: 0x{EglGetError():X}.");

        int[] configAttribs =
        [
            EglRenderableType, EglOpenglEs3Bit,
            EglSurfaceType, EglPbufferBit,
            EglNone
        ];
        if (!EglChooseConfig(display, configAttribs, out nint config, 1, out int numConfig) || numConfig == 0)
            throw new NotSupportedException("OpenGL ES 3.x EGL pbuffer config is unavailable.");

        int[] contextAttribs = [EglContextClientVersion, 3, EglNone];
        nint context = EglCreateContext(display, config, 0, contextAttribs);
        if (context == 0)
            throw new NotSupportedException($"eglCreateContext (ES 3) failed: 0x{EglGetError():X}.");

        int[] surfaceAttribs = [EglWidth, 1, EglHeight, 1, EglNone];
        nint surface = EglCreatePbufferSurface(display, config, surfaceAttribs);
        if (surface == 0)
        {
            EglDestroyContext(display, context);
            throw new NotSupportedException($"eglCreatePbufferSurface failed: 0x{EglGetError():X}.");
        }

        if (!EglMakeCurrent(display, surface, surface, context))
        {
            EglDestroySurface(display, surface);
            EglDestroyContext(display, context);
            throw new NotSupportedException($"eglMakeCurrent failed: 0x{EglGetError():X}.");
        }

        return (display, context, surface);
    }

    internal static void DestroyHeadlessContext(nint display, nint context, nint surface, bool terminateDisplay = false)
    {
        if (display == 0) return;
        EglMakeCurrent(display, 0, 0, 0);
        if (surface != 0) EglDestroySurface(display, surface);
        if (context != 0) EglDestroyContext(display, context);
        if (terminateDisplay) EglTerminate(display);
    }

    internal static uint CreateBuffer(nint size, void* data = null, uint usage = GlDynamicCopy)
    {
        uint id = 0;
        GlGenBuffers(1, &id);
        if (id == 0)
            throw new InvalidOperationException($"glGenBuffers failed: 0x{GlGetError():X}.");
        GlBindBuffer(GlShaderStorageBuffer, id);
        GlBufferData(GlShaderStorageBuffer, size, data, usage);
        CheckGlError("glBufferData");
        return id;
    }

    internal static void DeleteBuffer(uint id)
    {
        if (id == 0) return;
        uint local = id;
        GlDeleteBuffers(1, &local);
    }
}
