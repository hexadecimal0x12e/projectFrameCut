using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using projectFrameCut.Render.HwAccelEngine.Effect;
using Silk.NET.Vulkan;

namespace projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;

public readonly record struct AndroidGpuBackendStatus(bool Supported, string? Reason, string? DeviceInfo = null);

/// <summary>
/// Shared Vulkan / OpenGL ES 3.1 capability detection and SPIR-V loading
/// for both AndroidWorker (linux-bionic-*) and the Android app settings UI.
/// </summary>
public static unsafe class AndroidGpuCapabilities
{
    internal const string ResidentSpirvFileName = "resident.comp.spv";
    internal const string VectorRasterizerSpirvFileName = "vector_rasterizer.comp.spv";
    private const uint SpirvMagic = 0x07230203;
    private static int vulkanResolverRegistered;

    private static string FormatVulkanVersion(uint version) =>
        $"{(version >> 22) & 0x7Fu}.{(version >> 12) & 0x3FFu}.{version & 0xFFFu}";

    private static string FormatVulkanMajorMinor(uint version) =>
        $"{(version >> 22) & 0x7Fu}.{(version >> 12) & 0x3FFu}";

    internal static void EnsureVulkanLibraryResolver()
    {
        if (Interlocked.CompareExchange(ref vulkanResolverRegistered, 1, 0) != 0)
            return;

        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Vk).Assembly, (libraryName, assembly, searchPath) =>
            {
                if (libraryName is "libvulkan.so.1" or "libvulkan.so" or "vulkan")
                {
                    if (NativeLibrary.TryLoad("libvulkan.so", out var handle))
                        return handle;
                    if (NativeLibrary.TryLoad("/system/lib64/libvulkan.so", out handle))
                        return handle;
                    if (NativeLibrary.TryLoad("/system/lib/libvulkan.so", out handle))
                        return handle;
                }
                return 0;
            });
        }
        catch (InvalidOperationException)
        {
            // Resolver already registered by another component.
        }
    }

    internal static byte[]? TryLoadSpirv(string fileName)
    {
        var assemblies = new[]
        {
            typeof(AndroidGpuCapabilities).Assembly,
            Assembly.GetEntryAssembly(),
        };

        foreach (var assembly in assemblies)
        {
            if (assembly is null) continue;
            var resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n, fileName, StringComparison.OrdinalIgnoreCase));
            if (resourceName is null) continue;
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null) continue;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            if (IsValidSpirv(bytes))
                return bytes;
        }

        var diskPath = Path.Combine(AppContext.BaseDirectory, "shaders", fileName);
        if (File.Exists(diskPath))
        {
            var bytes = File.ReadAllBytes(diskPath);
            if (IsValidSpirv(bytes))
                return bytes;
        }

        return null;
    }

    internal static byte[] LoadRequiredSpirv(string fileName) =>
        TryLoadSpirv(fileName) ?? throw new NotSupportedException(
            $"Precompiled Vulkan shader '{fileName}' is missing or invalid. " +
            "Run 'python tools/compile_android_vulkan_shaders.py' with an Android NDK / Vulkan SDK installed, then rebuild.");

    internal static bool IsValidSpirv(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20 || (data.Length & 3) != 0)
            return false;
        return MemoryMarshal.Read<uint>(data) == SpirvMagic;
    }

    public static AndroidGpuBackendStatus ProbeVulkan(bool requireSpirv = true)
    {
        if (requireSpirv)
        {
            if (TryLoadSpirv(ResidentSpirvFileName) is null)
                return new(false, $"Missing precompiled Vulkan shader '{ResidentSpirvFileName}'. Compile shaders with tools/compile_android_vulkan_shaders.py.");
            if (TryLoadSpirv(VectorRasterizerSpirvFileName) is null)
                return new(false, $"Missing precompiled Vulkan shader '{VectorRasterizerSpirvFileName}'. Compile shaders with tools/compile_android_vulkan_shaders.py.");
        }

        EnsureVulkanLibraryResolver();
        Vk? vk = null;
        Instance instance = default;
        try
        {
            vk = Vk.GetApi();
            uint supportedVersion = 0;
            var versionResult = vk.EnumerateInstanceVersion(&supportedVersion);
            if (versionResult != Result.Success)
                return new(false, $"vkEnumerateInstanceVersion failed: {versionResult}.");
            if (supportedVersion < Vk.MakeVersion(1, 1, 0))
                return new(false, $"Vulkan 1.1+ is required for FP16 compute (found {FormatVulkanMajorMinor(supportedVersion)}).");

            var appInfo = new ApplicationInfo
            {
                SType = StructureType.ApplicationInfo,
                ApiVersion = Math.Min(supportedVersion, (uint)Vk.MakeVersion(1, 2, 0)),
            };
            var instanceInfo = new InstanceCreateInfo
            {
                SType = StructureType.InstanceCreateInfo,
                PApplicationInfo = &appInfo,
            };
            var createResult = vk.CreateInstance(in instanceInfo, null, out instance);
            if (createResult != Result.Success)
                return new(false, $"vkCreateInstance failed: {createResult}.");

            uint deviceCount = 0;
            var enumResult = vk.EnumeratePhysicalDevices(instance, &deviceCount, null);
            if (enumResult != Result.Success || deviceCount == 0)
                return new(false, "No Vulkan physical device is available on this device.");

            var devices = new PhysicalDevice[deviceCount];
            fixed (PhysicalDevice* pDevices = devices)
            {
                enumResult = vk.EnumeratePhysicalDevices(instance, &deviceCount, pDevices);
                if (enumResult != Result.Success)
                    return new(false, $"vkEnumeratePhysicalDevices failed: {enumResult}.");
            }

            string? lastReason = null;
            for (int i = 0; i < devices.Length; i++)
            {
                var physicalDevice = devices[i];
                PhysicalDeviceProperties props;
                vk.GetPhysicalDeviceProperties(physicalDevice, &props);
                var name = Marshal.PtrToStringUTF8((nint)props.DeviceName) ?? "Vulkan Device";

                if (props.ApiVersion < Vk.MakeVersion(1, 1, 0))
                {
                    lastReason = $"{name}: Vulkan API {FormatVulkanMajorMinor(props.ApiVersion)} < 1.1.";
                    continue;
                }

                if (!HasComputeQueue(vk, physicalDevice))
                {
                    lastReason = $"{name}: no compute queue family.";
                    continue;
                }

                var storage16 = new PhysicalDevice16BitStorageFeatures { SType = StructureType.PhysicalDevice16BitStorageFeatures };
                var float16 = new PhysicalDeviceShaderFloat16Int8Features { SType = StructureType.PhysicalDeviceShaderFloat16Int8Features };
                storage16.PNext = &float16;
                var features2 = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &storage16 };
                vk.GetPhysicalDeviceFeatures2(physicalDevice, &features2);

                if (!storage16.StorageBuffer16BitAccess || !float16.ShaderFloat16)
                {
                    lastReason = $"{name}: missing required shaderFloat16 ({float16.ShaderFloat16}) or storageBuffer16BitAccess ({storage16.StorageBuffer16BitAccess}).";
                    continue;
                }

                if (props.ApiVersion < Vk.MakeVersion(1, 2, 0) && !HasDeviceExtension(vk, physicalDevice, "VK_KHR_shader_float16_int8"))
                {
                    lastReason = $"{name}: Vulkan 1.1 device lacks VK_KHR_shader_float16_int8.";
                    continue;
                }

                return new(true, null, $"{name} (Vulkan {FormatVulkanVersion(props.ApiVersion)})");
            }

            return new(false, lastReason ?? "No compatible Vulkan FP16 compute device was found.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException or FileNotFoundException)
        {
            return new(false, $"Vulkan native library is unavailable: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new(false, $"Vulkan probe failed: {ex.Message}");
        }
        finally
        {
            if (vk is not null)
            {
                if (instance.Handle != 0)
                    vk.DestroyInstance(instance, null);
                vk.Dispose();
            }
        }
    }

    public static AndroidGpuBackendStatus ProbeOpenGL(bool compileShader = true)
    {
        nint display = 0, context = 0, surface = 0;
        try
        {
            (display, context, surface) = NativeEglGles31.CreateHeadlessContext();
            var version = NativeEglGles31.GetGlString(NativeEglGles31.GlVersion) ?? string.Empty;
            var renderer = NativeEglGles31.GetGlString(NativeEglGles31.GlRenderer) ?? "OpenGL ES Device";
            var vendor = NativeEglGles31.GetGlString(NativeEglGles31.GlVendor) ?? string.Empty;

            var match = Regex.Match(version, @"OpenGL ES\s+(\d+)\.(\d+)");
            if (match.Success)
            {
                int major = int.Parse(match.Groups[1].Value);
                int minor = int.Parse(match.Groups[2].Value);
                if (major < 3 || (major == 3 && minor < 1))
                    return new(false, $"OpenGL ES 3.1+ is required for compute shaders (found '{version}').", $"{renderer} ({vendor})");
            }

            if (compileShader)
            {
                uint program = NativeEglGles31.CompileComputeProgram(OpenGLCompatShaders.ResidentOpenGL);
                NativeEglGles31.GlDeleteProgram(program);
            }

            return new(true, null, $"{renderer} ({version})");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new(false, $"OpenGL ES/EGL native libraries are unavailable: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new(false, ex.Message);
        }
        finally
        {
            if (display != 0)
                NativeEglGles31.DestroyHeadlessContext(display, context, surface, terminateDisplay: false);
        }
    }

    internal static bool HasComputeQueue(Vk vk, PhysicalDevice physicalDevice)
    {
        uint count = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &count, null);
        if (count == 0) return false;
        var families = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* pFamilies = families)
            vk.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &count, pFamilies);
        for (int i = 0; i < families.Length; i++)
            if ((families[i].QueueFlags & QueueFlags.ComputeBit) != 0 && families[i].QueueCount > 0)
                return true;
        return false;
    }

    internal static uint FindComputeQueueFamily(Vk vk, PhysicalDevice physicalDevice)
    {
        uint count = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &count, null);
        if (count == 0)
            throw new NotSupportedException("Vulkan device has no queue families.");
        var families = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* pFamilies = families)
            vk.GetPhysicalDeviceQueueFamilyProperties(physicalDevice, &count, pFamilies);
        for (uint i = 0; i < families.Length; i++)
            if ((families[i].QueueFlags & QueueFlags.ComputeBit) != 0 && families[i].QueueCount > 0)
                return i;
        throw new NotSupportedException("Vulkan device has no compute queue family.");
    }

    internal static bool HasDeviceExtension(Vk vk, PhysicalDevice physicalDevice, string extensionName)
    {
        uint count = 0;
        vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, &count, null);
        if (count == 0) return false;
        var extensions = new ExtensionProperties[count];
        fixed (ExtensionProperties* pExt = extensions)
            vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, &count, pExt);
        for (int i = 0; i < extensions.Length; i++)
        {
            fixed (byte* pName = extensions[i].ExtensionName)
            {
                var name = Marshal.PtrToStringUTF8((nint)pName);
                if (string.Equals(name, extensionName, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    internal static PhysicalDevice SelectCompatiblePhysicalDevice(Vk vk, Instance instance, out uint queueFamilyIndex, out uint effectiveApiVersion, out bool needsFloat16Ext)
    {
        uint count = 0;
        var result = vk.EnumeratePhysicalDevices(instance, &count, null);
        if (result != Result.Success || count == 0)
            throw new NotSupportedException("No Vulkan physical device was found.");
        var devices = new PhysicalDevice[count];
        fixed (PhysicalDevice* pDevices = devices)
        {
            result = vk.EnumeratePhysicalDevices(instance, &count, pDevices);
            if (result != Result.Success)
                throw new InvalidOperationException($"vkEnumeratePhysicalDevices failed: {result}.");
        }

        for (int i = 0; i < devices.Length; i++)
        {
            var device = devices[i];
            PhysicalDeviceProperties props;
            vk.GetPhysicalDeviceProperties(device, &props);
            if (props.ApiVersion < Vk.MakeVersion(1, 1, 0))
                continue;
            if (!HasComputeQueue(vk, device))
                continue;

            var storage16 = new PhysicalDevice16BitStorageFeatures { SType = StructureType.PhysicalDevice16BitStorageFeatures };
            var float16 = new PhysicalDeviceShaderFloat16Int8Features { SType = StructureType.PhysicalDeviceShaderFloat16Int8Features };
            storage16.PNext = &float16;
            var features2 = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &storage16 };
            vk.GetPhysicalDeviceFeatures2(device, &features2);
            if (!storage16.StorageBuffer16BitAccess || !float16.ShaderFloat16)
                continue;

            bool needsExt = props.ApiVersion < Vk.MakeVersion(1, 2, 0);
            if (needsExt && !HasDeviceExtension(vk, device, "VK_KHR_shader_float16_int8"))
                continue;

            queueFamilyIndex = FindComputeQueueFamily(vk, device);
            effectiveApiVersion = Math.Min(props.ApiVersion, (uint)Vk.MakeVersion(1, 2, 0));
            needsFloat16Ext = needsExt;
            return device;
        }

        throw new NotSupportedException("No Vulkan physical device supports compute with shaderFloat16 and storageBuffer16BitAccess.");
    }
}
