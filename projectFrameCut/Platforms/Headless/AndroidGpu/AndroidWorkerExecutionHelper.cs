#if ANDROID_WORKER
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.HwAccelEngine.Effect;
using projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;
using projectFrameCut.Shared;

namespace projectFrameCut.Platforms.Headless.AndroidGpu;

internal enum AndroidWorkerComputeBackend
{
    OpenGL,
    Vulkan
}

internal static class AndroidWorkerExecutionHelper
{
    internal static AndroidWorkerComputeBackend PreferredBackend { get; private set; } = AndroidWorkerComputeBackend.Vulkan;
    internal static bool UseVulkanBackend => PreferredBackend == AndroidWorkerComputeBackend.Vulkan;
    internal static AndroidGpuBackendStatus? LastValidationStatus { get; private set; }

    internal static AndroidWorkerComputeBackend ParseBackend(string? backend)
    {
        if (string.IsNullOrWhiteSpace(backend) || string.Equals(backend, "vulkan", StringComparison.OrdinalIgnoreCase))
            return AndroidWorkerComputeBackend.Vulkan;
        if (string.Equals(backend, "opengl", StringComparison.OrdinalIgnoreCase))
            return AndroidWorkerComputeBackend.OpenGL;
        throw new NotSupportedException($"Unsupported Android GPU compute backend '{backend}'. Expected 'vulkan' or 'opengl'.");
    }

    internal static void SetPreferredBackend(string? backend)
    {
        PreferredBackend = ParseBackend(backend);
        LastValidationStatus = null;
        EffectHelper.InvalidateImplementations();
    }

    internal static AndroidGpuBackendStatus ValidateBackend(AndroidWorkerComputeBackend backend) =>
        backend switch
        {
            AndroidWorkerComputeBackend.Vulkan => AndroidGpuCapabilities.ProbeVulkan(requireSpirv: true),
            AndroidWorkerComputeBackend.OpenGL => AndroidGpuCapabilities.ProbeOpenGL(compileShader: true),
            _ => new(false, $"Unsupported Android GPU compute backend '{backend}'."),
        };

    internal static AndroidGpuBackendStatus EnsureBackendSupported()
    {
        var status = ValidateBackend(PreferredBackend);
        LastValidationStatus = status;
        if (!status.Supported)
        {
            var message = $"Android GPU backend '{PreferredBackend}' is not supported on this device: {status.Reason}";
            Logger.Log(message, "error");
            throw new NotSupportedException(message);
        }
        return status;
    }

    internal static ResidentPictureContext CreateResidentPictureContext() =>
        PreferredBackend switch
        {
            AndroidWorkerComputeBackend.Vulkan => new HeadlessVulkanResidentPictureContext(),
            AndroidWorkerComputeBackend.OpenGL => new HeadlessOpenGLResidentPictureContext(),
            _ => throw new NotSupportedException($"Unsupported Android GPU compute backend '{PreferredBackend}'."),
        };

    internal static void ReleaseSharedResources()
    {
        HeadlessVulkanVectorRasterizer.ReleaseSharedResources();
        HeadlessOpenGLVectorRasterizer.ReleaseSharedResources();
    }
}
#endif
