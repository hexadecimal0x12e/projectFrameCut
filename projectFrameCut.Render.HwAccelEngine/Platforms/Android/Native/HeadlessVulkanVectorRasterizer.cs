using System.Diagnostics;
using System.Runtime.InteropServices;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Render.HwAccelEngine.Effect;
using projectFrameCut.Render.HwAccelEngine.VectorRasterizer;
using projectFrameCut.Shared;
using Silk.NET.Vulkan;
using VulkanBuffer = Silk.NET.Vulkan.Buffer;
using VulkanDevice = Silk.NET.Vulkan.Device;
using VulkanQueue = Silk.NET.Vulkan.Queue;

namespace projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;

/// <summary>
/// Headless Vulkan vector rasterizer using precompiled static SPIR-V (vector_rasterizer.comp.spv)
/// and push constants. Zero runtime shaderc or Android.Views dependencies.
/// </summary>
internal static unsafe class HeadlessVulkanVectorRasterizer
{
    private const int FloatsPerPrimitive = 14;
    private const int WorkGroupSize = 256;
    private static readonly object Sync = new();
    private static RasterizerState? cachedState;

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public uint PixelCount;
        public uint Width;
        public uint Height;
        public uint TransparentBg;
        public uint TilesX;
        public uint TileSize;
        public uint FloatsPerPrimitive;
    }

    private readonly record struct BufferResource(VulkanBuffer Buffer, DeviceMemory Memory, ulong Size);

    private sealed class RasterizerState : IDisposable
    {
        internal Vk Vk = null!;
        internal Instance Instance;
        internal PhysicalDevice PhysicalDevice;
        internal VulkanDevice Device;
        internal VulkanQueue Queue;
        internal uint QueueFamilyIndex;
        internal CommandPool CommandPool;
        internal ShaderModule ShaderModule;
        internal DescriptorSetLayout DescriptorSetLayout;
        internal PipelineLayout PipelineLayout;
        internal Pipeline Pipeline;

        public void Dispose()
        {
            if (Vk is null) return;
            try
            {
                if (Device.Handle != 0)
                {
                    Vk.DeviceWaitIdle(Device);
                    if (Pipeline.Handle != 0) Vk.DestroyPipeline(Device, Pipeline, null);
                    if (PipelineLayout.Handle != 0) Vk.DestroyPipelineLayout(Device, PipelineLayout, null);
                    if (DescriptorSetLayout.Handle != 0) Vk.DestroyDescriptorSetLayout(Device, DescriptorSetLayout, null);
                    if (ShaderModule.Handle != 0) Vk.DestroyShaderModule(Device, ShaderModule, null);
                    if (CommandPool.Handle != 0) Vk.DestroyCommandPool(Device, CommandPool, null);
                    Vk.DestroyDevice(Device, null);
                }
                if (Instance.Handle != 0)
                    Vk.DestroyInstance(Instance, null);
            }
            finally
            {
                Vk.Dispose();
                Vk = null!;
            }
        }
    }

    internal static void ReleaseSharedResources()
    {
        lock (Sync)
        {
            cachedState?.Dispose();
            cachedState = null;
        }
    }

    internal static IPicture Render(List<GpuPrimitive> primitives, List<float> polygonEdges, int width, int height, bool transparentBg)
    {
        int pc = primitives.Count;
        int pixelCount = checked(width * height);
        if (pixelCount <= 0 || pc == 0)
            throw new ArgumentException("Invalid render parameters: zero pixels or zero primitives.");

        var sw = Stopwatch.StartNew();

        var primInfo = new float[pc * 2];
        var primData = new float[pc * FloatsPerPrimitive];
        for (int i = 0; i < pc; i++)
        {
            var p = primitives[i];
            primInfo[i * 2 + 0] = p.Type;
            primInfo[i * 2 + 1] = p.Layer;
            int db = i * FloatsPerPrimitive;
            primData[db + 0] = p.R;
            primData[db + 1] = p.G;
            primData[db + 2] = p.B;
            primData[db + 3] = BitConverter.Int32BitsToSingle(BitConverter.HalfToUInt16Bits(p.A));
            primData[db + 4] = p.D0;
            primData[db + 5] = p.D1;
            primData[db + 6] = p.D2;
            primData[db + 7] = p.D3;
            primData[db + 8] = p.D4;
            primData[db + 9] = p.D5;
            primData[db + 10] = p.BBoxMinX;
            primData[db + 11] = p.BBoxMinY;
            primData[db + 12] = p.BBoxMaxX;
            primData[db + 13] = p.BBoxMaxY;
        }

        var bins = TileBinner.Build(primitives, width, height);
        var tileOffsets = ToFloatArray(bins.TileOffsets);
        var tileIndices = bins.TileIndices.Length > 0 ? ToFloatArray(bins.TileIndices) : [0f];
        var edges = polygonEdges.Count > 0 ? polygonEdges.ToArray() : new float[4];

        var constants = new PushConstants
        {
            PixelCount = (uint)pixelCount,
            Width = (uint)width,
            Height = (uint)height,
            TransparentBg = transparentBg ? 1u : 0u,
            TilesX = (uint)bins.TilesX,
            TileSize = (uint)bins.TileSize,
            FloatsPerPrimitive = FloatsPerPrimitive,
        };

        ResidentPixel[] pixels;
        lock (Sync)
        {
            var state = cachedState ??= CreateState();
            pixels = Dispatch(state, primInfo, primData, tileOffsets, tileIndices, edges, pixelCount, constants);
        }

        var rOut = new Half[pixelCount];
        var gOut = new Half[pixelCount];
        var bOut = new Half[pixelCount];
        var aOut = new Half[pixelCount];
        int alphaFlag = 0;
        Parallel.For(0, pixelCount, i =>
        {
            rOut[i] = pixels[i].Red;
            gOut[i] = pixels[i].Green;
            bOut[i] = pixels[i].Blue;
            aOut[i] = pixels[i].Alpha;
            if (aOut[i] < Half.One) Volatile.Write(ref alphaFlag, 1);
        });
        bool hasAlpha = alphaFlag != 0;

        Logger.LogDiagnostic($"HeadlessVulkanVectorRasterizer done in {sw.Elapsed}.");
        return new PictureFP16(width, height)
        {
            r = rOut,
            g = gOut,
            b = bOut,
            a = hasAlpha ? aOut : null,
            HasAlphaChannel = hasAlpha,
        };
    }

    private static RasterizerState CreateState()
    {
        var spirv = AndroidGpuCapabilities.LoadRequiredSpirv(AndroidGpuCapabilities.VectorRasterizerSpirvFileName);
        AndroidGpuCapabilities.EnsureVulkanLibraryResolver();

        var state = new RasterizerState { Vk = Vk.GetApi() };
        try
        {
            var v = state.Vk;
            uint supportedVersion = 0;
            Check(v.EnumerateInstanceVersion(&supportedVersion), "query Vulkan version");
            if (supportedVersion < Vk.MakeVersion(1, 1, 0))
                throw new NotSupportedException("Vulkan 1.1 or later is required for FP16 vector rasterization.");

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
            Check(v.CreateInstance(in instanceInfo, null, out state.Instance), "create Vulkan instance");

            state.PhysicalDevice = AndroidGpuCapabilities.SelectCompatiblePhysicalDevice(
                v, state.Instance, out state.QueueFamilyIndex, out _, out bool needsFloat16Ext);

            float priority = 1f;
            var queueInfo = new DeviceQueueCreateInfo
            {
                SType = StructureType.DeviceQueueCreateInfo,
                QueueFamilyIndex = state.QueueFamilyIndex,
                QueueCount = 1,
                PQueuePriorities = &priority,
            };
            var float16 = new PhysicalDeviceShaderFloat16Int8Features
            {
                SType = StructureType.PhysicalDeviceShaderFloat16Int8Features,
                ShaderFloat16 = true,
            };
            var storage16 = new PhysicalDevice16BitStorageFeatures
            {
                SType = StructureType.PhysicalDevice16BitStorageFeatures,
                PNext = &float16,
                StorageBuffer16BitAccess = true,
            };

            nint extName = needsFloat16Ext ? Marshal.StringToCoTaskMemUTF8("VK_KHR_shader_float16_int8") : 0;
            try
            {
                byte* pExtName = (byte*)extName;
                var deviceInfo = new DeviceCreateInfo
                {
                    SType = StructureType.DeviceCreateInfo,
                    PNext = &storage16,
                    EnabledExtensionCount = extName != 0 ? 1u : 0u,
                    PpEnabledExtensionNames = extName != 0 ? &pExtName : null,
                    QueueCreateInfoCount = 1,
                    PQueueCreateInfos = &queueInfo,
                };
                Check(v.CreateDevice(state.PhysicalDevice, in deviceInfo, null, out state.Device), "create Vulkan device");
            }
            finally
            {
                if (extName != 0)
                    Marshal.FreeCoTaskMem(extName);
            }

            v.GetDeviceQueue(state.Device, state.QueueFamilyIndex, 0, out state.Queue);

            var poolInfo = new CommandPoolCreateInfo
            {
                SType = StructureType.CommandPoolCreateInfo,
                QueueFamilyIndex = state.QueueFamilyIndex,
            };
            Check(v.CreateCommandPool(state.Device, in poolInfo, null, out state.CommandPool), "create command pool");

            fixed (byte* pCode = spirv)
            {
                var moduleInfo = new ShaderModuleCreateInfo
                {
                    SType = StructureType.ShaderModuleCreateInfo,
                    CodeSize = (nuint)spirv.Length,
                    PCode = (uint*)pCode,
                };
                Check(v.CreateShaderModule(state.Device, in moduleInfo, null, out state.ShaderModule), "create vector shader module");
            }

            var bindings = stackalloc DescriptorSetLayoutBinding[6];
            for (uint i = 0; i < 6; i++)
            {
                bindings[i] = new DescriptorSetLayoutBinding
                {
                    Binding = i,
                    DescriptorType = DescriptorType.StorageBuffer,
                    DescriptorCount = 1,
                    StageFlags = ShaderStageFlags.ComputeBit,
                };
            }
            var setLayoutInfo = new DescriptorSetLayoutCreateInfo
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = 6,
                PBindings = bindings,
            };
            Check(v.CreateDescriptorSetLayout(state.Device, in setLayoutInfo, null, out state.DescriptorSetLayout), "create vector descriptor set layout");

            var pushRange = new PushConstantRange
            {
                StageFlags = ShaderStageFlags.ComputeBit,
                Offset = 0,
                Size = (uint)sizeof(PushConstants),
            };
            var localSetLayout = state.DescriptorSetLayout;
            var pipelineLayoutInfo = new PipelineLayoutCreateInfo
            {
                SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1,
                PSetLayouts = &localSetLayout,
                PushConstantRangeCount = 1,
                PPushConstantRanges = &pushRange,
            };
            Check(v.CreatePipelineLayout(state.Device, in pipelineLayoutInfo, null, out state.PipelineLayout), "create vector pipeline layout");

            var entry = Marshal.StringToCoTaskMemUTF8("main");
            try
            {
                var stageInfo = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit,
                    Module = state.ShaderModule,
                    PName = (byte*)entry,
                };
                var pipelineInfo = new ComputePipelineCreateInfo
                {
                    SType = StructureType.ComputePipelineCreateInfo,
                    Stage = stageInfo,
                    Layout = state.PipelineLayout,
                };
                Check(v.CreateComputePipelines(state.Device, default, 1, in pipelineInfo, null, out state.Pipeline), "create vector compute pipeline");
            }
            finally
            {
                Marshal.FreeCoTaskMem(entry);
            }

            return state;
        }
        catch
        {
            state.Dispose();
            throw;
        }
    }

    private static ResidentPixel[] Dispatch(
        RasterizerState state,
        float[] primInfo,
        float[] primData,
        float[] tileOffsets,
        float[] tileIndices,
        float[] edges,
        int pixelCount,
        PushConstants constants)
    {
        var v = state.Vk;
        var allocated = new List<BufferResource>(6);
        DescriptorPool pool = default;
        CommandBuffer command = default;
        Fence fence = default;
        try
        {
            var b0 = CreateAndUpload(state, primInfo); allocated.Add(b0);
            var b1 = CreateAndUpload(state, primData); allocated.Add(b1);
            var b2 = CreateAndUpload(state, tileOffsets); allocated.Add(b2);
            var b3 = CreateAndUpload(state, tileIndices); allocated.Add(b3);
            var b4 = CreateAndUpload(state, edges); allocated.Add(b4);
            var outBytes = checked((ulong)pixelCount * (ulong)ResidentPixel.Size);
            var bOut = CreateBuffer(state, outBytes); allocated.Add(bOut);

            var poolSize = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 6 };
            var poolInfo = new DescriptorPoolCreateInfo
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                MaxSets = 1,
                PoolSizeCount = 1,
                PPoolSizes = &poolSize,
            };
            Check(v.CreateDescriptorPool(state.Device, in poolInfo, null, out pool), "create vector descriptor pool");

            var layout = state.DescriptorSetLayout;
            var setInfo = new DescriptorSetAllocateInfo
            {
                SType = StructureType.DescriptorSetAllocateInfo,
                DescriptorPool = pool,
                DescriptorSetCount = 1,
                PSetLayouts = &layout,
            };
            Check(v.AllocateDescriptorSets(state.Device, in setInfo, out DescriptorSet set), "allocate vector descriptor set");

            for (int i = 0; i < allocated.Count; i++)
            {
                var buf = allocated[i];
                var info = new DescriptorBufferInfo { Buffer = buf.Buffer, Offset = 0, Range = buf.Size };
                var write = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = set,
                    DstBinding = (uint)i,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = &info,
                };
                v.UpdateDescriptorSets(state.Device, 1, in write, 0, null);
            }

            var cmdAlloc = new CommandBufferAllocateInfo
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = state.CommandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1,
            };
            Check(v.AllocateCommandBuffers(state.Device, in cmdAlloc, out command), "allocate vector command buffer");

            var begin = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
            };
            Check(v.BeginCommandBuffer(command, in begin), "begin vector command buffer");

            v.CmdBindPipeline(command, PipelineBindPoint.Compute, state.Pipeline);
            v.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, state.PipelineLayout, 0, 1, in set, 0, null);
            v.CmdPushConstants(command, state.PipelineLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(PushConstants), &constants);
            v.CmdDispatch(command, (uint)((pixelCount + WorkGroupSize - 1) / WorkGroupSize), 1, 1);

            var barrier = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier,
                SrcAccessMask = AccessFlags.ShaderWriteBit,
                DstAccessMask = AccessFlags.HostReadBit,
            };
            v.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.HostBit, 0, 1, in barrier, 0, null, 0, null);
            Check(v.EndCommandBuffer(command), "end vector command buffer");

            var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
            Check(v.CreateFence(state.Device, in fenceInfo, null, out fence), "create vector fence");
            var submit = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = 1,
                PCommandBuffers = &command,
            };
            Check(v.QueueSubmit(state.Queue, 1, in submit, fence), "submit vector command buffer");
            Check(v.WaitForFences(state.Device, 1, in fence, true, ulong.MaxValue), "wait for vector fence");

            var result = new ResidentPixel[pixelCount];
            void* mapped = null;
            Check(v.MapMemory(state.Device, bOut.Memory, 0, bOut.Size, MemoryMapFlags.None, &mapped), "map vector output buffer");
            try
            {
                fixed (ResidentPixel* dst = result)
                    System.Buffer.MemoryCopy(mapped, dst, outBytes, outBytes);
            }
            finally
            {
                v.UnmapMemory(state.Device, bOut.Memory);
            }
            return result;
        }
        finally
        {
            if (command.Handle != 0) v.FreeCommandBuffers(state.Device, state.CommandPool, 1, in command);
            if (fence.Handle != 0) v.DestroyFence(state.Device, fence, null);
            if (pool.Handle != 0) v.DestroyDescriptorPool(state.Device, pool, null);
            foreach (var buf in allocated)
            {
                if (buf.Buffer.Handle != 0) v.DestroyBuffer(state.Device, buf.Buffer, null);
                if (buf.Memory.Handle != 0) v.FreeMemory(state.Device, buf.Memory, null);
            }
        }
    }

    private static BufferResource CreateBuffer(RasterizerState state, ulong size)
    {
        var v = state.Vk;
        size = Math.Max(size, 4UL);
        var info = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = BufferUsageFlags.StorageBufferBit,
            SharingMode = SharingMode.Exclusive,
        };
        Check(v.CreateBuffer(state.Device, in info, null, out VulkanBuffer buffer), "create vector buffer");
        DeviceMemory memory = default;
        try
        {
            v.GetBufferMemoryRequirements(state.Device, buffer, out var req);
            v.GetPhysicalDeviceMemoryProperties(state.PhysicalDevice, out var memProps);
            uint typeIndex = uint.MaxValue;
            var required = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
            for (uint i = 0; i < memProps.MemoryTypeCount; i++)
            {
                if ((req.MemoryTypeBits & (1u << (int)i)) != 0 &&
                    (memProps.MemoryTypes[(int)i].PropertyFlags & required) == required)
                {
                    typeIndex = i;
                    break;
                }
            }
            if (typeIndex == uint.MaxValue)
                throw new NotSupportedException("Could not find host-visible coherent Vulkan memory.");

            var alloc = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = req.Size,
                MemoryTypeIndex = typeIndex,
            };
            Check(v.AllocateMemory(state.Device, in alloc, null, out memory), "allocate vector buffer memory");
            Check(v.BindBufferMemory(state.Device, buffer, memory, 0), "bind vector buffer memory");
            return new(buffer, memory, size);
        }
        catch
        {
            v.DestroyBuffer(state.Device, buffer, null);
            if (memory.Handle != 0) v.FreeMemory(state.Device, memory, null);
            throw;
        }
    }

    private static BufferResource CreateAndUpload(RasterizerState state, float[] data)
    {
        ulong byteLen = checked((ulong)Math.Max(1, data.Length) * sizeof(float));
        var buf = CreateBuffer(state, byteLen);
        var v = state.Vk;
        void* mapped = null;
        Check(v.MapMemory(state.Device, buf.Memory, 0, buf.Size, MemoryMapFlags.None, &mapped), "map vector input buffer");
        try
        {
            fixed (float* src = data)
                System.Buffer.MemoryCopy(src, mapped, buf.Size, byteLen);
        }
        finally
        {
            v.UnmapMemory(state.Device, buf.Memory);
        }
        return buf;
    }

    private static float[] ToFloatArray(int[] src)
    {
        var dst = new float[src.Length];
        for (int i = 0; i < src.Length; i++)
            dst[i] = src[i];
        return dst;
    }

    private static void Check(Result result, string operation)
    {
        if (result != Result.Success)
            throw new InvalidOperationException($"Vulkan {operation} failed: {result}.");
    }
}
