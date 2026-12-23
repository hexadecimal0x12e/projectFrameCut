using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using projectFrameCut.Render.HwAccelEngine.Effect;
using Silk.NET.Vulkan;
using VulkanBuffer = Silk.NET.Vulkan.Buffer;
using VulkanDevice = Silk.NET.Vulkan.Device;
using VulkanQueue = Silk.NET.Vulkan.Queue;

namespace projectFrameCut.Render.HwAccelEngine.Platforms.Android.Native;

/// <summary>
/// Headless Vulkan compute backend backed by native libvulkan.so and precompiled SPIR-V.
/// Has zero Android.Views / MAUI / runtime shaderc dependencies.
/// </summary>
internal sealed unsafe class HeadlessVulkanResidentPictureContext : ResidentPictureContext
{
    private readonly object deviceSync = new();
    private readonly List<PendingCommand> pendingCommands = [];
    private Vk? vk;
    private Instance instance;
    private PhysicalDevice physicalDevice;
    private VulkanDevice device;
    private VulkanQueue queue;
    private uint queueFamilyIndex;
    private CommandPool commandPool;
    private ShaderModule shaderModule;
    private DescriptorSetLayout descriptorSetLayout;
    private PipelineLayout pipelineLayout;
    private Pipeline pipeline;

    private readonly record struct BufferResource(VulkanBuffer Buffer, DeviceMemory Memory, ulong Size);
    private sealed record PendingCommand(DescriptorPool Pool, CommandBuffer Command, Fence Fence);

    private sealed class VulkanResidentBuffer(HeadlessVulkanResidentPictureContext owner, BufferResource resource) : ResidentBuffer
    {
        internal readonly BufferResource Resource = resource;
        internal override int Length => checked((int)Resource.Size);
        internal override void Destroy() => owner.DestroyBuffer(Resource);
    }

    internal HeadlessVulkanResidentPictureContext()
    {
        var spirv = AndroidGpuCapabilities.LoadRequiredSpirv(AndroidGpuCapabilities.ResidentSpirvFileName);
        AndroidGpuCapabilities.EnsureVulkanLibraryResolver();
        try
        {
            vk = Vk.GetApi();
            InitializeDevice();
            CreateComputePipeline(spirv);
        }
        catch
        {
            Release();
            throw;
        }
    }

    private void InitializeDevice()
    {
        var v = vk!;
        uint supportedVersion = 0;
        Check(v.EnumerateInstanceVersion(&supportedVersion), "query Vulkan version");
        if (supportedVersion < Vk.MakeVersion(1, 1, 0))
            throw new NotSupportedException("Vulkan 1.1 or later is required for FP16 compute.");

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
        Check(v.CreateInstance(in instanceInfo, null, out instance), "create Vulkan instance");

        physicalDevice = AndroidGpuCapabilities.SelectCompatiblePhysicalDevice(
            v, instance, out queueFamilyIndex, out _, out bool needsFloat16Ext);

        float priority = 1f;
        var queueInfo = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = queueFamilyIndex,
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
            Check(v.CreateDevice(physicalDevice, in deviceInfo, null, out device), "create Vulkan device");
        }
        finally
        {
            if (extName != 0)
                Marshal.FreeCoTaskMem(extName);
        }

        v.GetDeviceQueue(device, queueFamilyIndex, 0, out queue);

        var poolInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            QueueFamilyIndex = queueFamilyIndex,
        };
        Check(v.CreateCommandPool(device, in poolInfo, null, out commandPool), "create Vulkan command pool");
    }

    private void CreateComputePipeline(byte[] spirv)
    {
        var v = vk!;
        fixed (byte* pCode = spirv)
        {
            var moduleInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (uint*)pCode,
            };
            Check(v.CreateShaderModule(device, in moduleInfo, null, out shaderModule), "create resident shader module");
        }

        var bindings = stackalloc DescriptorSetLayoutBinding[4];
        for (uint i = 0; i < 4; i++)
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
            BindingCount = 4,
            PBindings = bindings,
        };
        Check(v.CreateDescriptorSetLayout(device, in setLayoutInfo, null, out descriptorSetLayout), "create resident descriptor set layout");

        var localSetLayout = descriptorSetLayout;
        var pipelineLayoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &localSetLayout,
        };
        Check(v.CreatePipelineLayout(device, in pipelineLayoutInfo, null, out pipelineLayout), "create resident pipeline layout");

        var entry = Marshal.StringToCoTaskMemUTF8("main");
        try
        {
            var stageInfo = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.ComputeBit,
                Module = shaderModule,
                PName = (byte*)entry,
            };
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = stageInfo,
                Layout = pipelineLayout,
            };
            Check(v.CreateComputePipelines(device, default, 1, in pipelineInfo, null, out pipeline), "create resident compute pipeline");
        }
        finally
        {
            Marshal.FreeCoTaskMem(entry);
        }
    }

    private uint FindMemoryType(uint typeFilter, MemoryPropertyFlags properties)
    {
        vk!.GetPhysicalDeviceMemoryProperties(physicalDevice, out var memProps);
        for (uint i = 0; i < memProps.MemoryTypeCount; i++)
        {
            if ((typeFilter & (1u << (int)i)) != 0 &&
                (memProps.MemoryTypes[(int)i].PropertyFlags & properties) == properties)
                return i;
        }
        throw new NotSupportedException($"Could not find suitable Vulkan memory type ({properties}).");
    }

    private void DestroyBuffer(BufferResource resource)
    {
        lock (deviceSync)
        {
            if (vk is null || device.Handle == 0) return;
            if (resource.Buffer.Handle != 0) vk.DestroyBuffer(device, resource.Buffer, null);
            if (resource.Memory.Handle != 0) vk.FreeMemory(device, resource.Memory, null);
        }
    }

    protected override ResidentBuffer CreateBuffer(int length)
    {
        lock (deviceSync)
        {
            var v = vk!;
            ulong size = checked((ulong)length);
            var createInfo = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo,
                Size = size,
                Usage = BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit,
                SharingMode = SharingMode.Exclusive,
            };
            Check(v.CreateBuffer(device, in createInfo, null, out VulkanBuffer buffer), "create resident buffer");
            DeviceMemory memory = default;
            try
            {
                v.GetBufferMemoryRequirements(device, buffer, out var req);
                var allocInfo = new MemoryAllocateInfo
                {
                    SType = StructureType.MemoryAllocateInfo,
                    AllocationSize = req.Size,
                    MemoryTypeIndex = FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit),
                };
                Check(v.AllocateMemory(device, in allocInfo, null, out memory), "allocate resident buffer memory");
                Check(v.BindBufferMemory(device, buffer, memory, 0), "bind resident buffer memory");
                return new VulkanResidentBuffer(this, new(buffer, memory, size));
            }
            catch
            {
                v.DestroyBuffer(device, buffer, null);
                if (memory.Handle != 0) v.FreeMemory(device, memory, null);
                throw;
            }
        }
    }

    protected override void WriteBuffer(ResidentBuffer buffer, byte[] values)
    {
        lock (deviceSync)
        {
            var v = vk!;
            var res = ((VulkanResidentBuffer)buffer).Resource;
            void* mapped = null;
            Check(v.MapMemory(device, res.Memory, 0, res.Size, MemoryMapFlags.None, &mapped), "map resident buffer for write");
            try
            {
                fixed (byte* src = values)
                    System.Buffer.MemoryCopy(src, mapped, res.Size, checked((ulong)values.Length));
            }
            finally
            {
                v.UnmapMemory(device, res.Memory);
            }
        }
    }

    protected override byte[] Read(ResidentBuffer buffer)
    {
        lock (deviceSync)
        {
            var v = vk!;
            var res = ((VulkanResidentBuffer)buffer).Resource;
            var result = new byte[checked((int)res.Size)];
            void* mapped = null;
            Check(v.MapMemory(device, res.Memory, 0, res.Size, MemoryMapFlags.None, &mapped), "map resident buffer for read");
            try
            {
                fixed (byte* dst = result)
                    System.Buffer.MemoryCopy(mapped, dst, res.Size, res.Size);
            }
            finally
            {
                v.UnmapMemory(device, res.Memory);
            }
            return result;
        }
    }

    internal override bool SupportsBufferPack => true;

    protected override void CopyBuffer(ResidentBuffer source, ResidentBuffer destination, int destinationByteOffset)
    {
        BeginSubmission();
        lock (deviceSync)
        {
            var v = vk!;
            var srcRes = ((VulkanResidentBuffer)source).Resource;
            var dstRes = ((VulkanResidentBuffer)destination).Resource;
            CommandBuffer command = default;
            Fence fence = default;
            try
            {
                var cmdAlloc = new CommandBufferAllocateInfo
                {
                    SType = StructureType.CommandBufferAllocateInfo,
                    CommandPool = commandPool,
                    Level = CommandBufferLevel.Primary,
                    CommandBufferCount = 1,
                };
                Check(v.AllocateCommandBuffers(device, in cmdAlloc, out command), "allocate resident copy command");
                var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
                Check(v.CreateFence(device, in fenceInfo, null, out fence), "create resident copy fence");
                var begin = new CommandBufferBeginInfo
                {
                    SType = StructureType.CommandBufferBeginInfo,
                    Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
                };
                Check(v.BeginCommandBuffer(command, in begin), "begin resident copy command");
                var barrier = new MemoryBarrier
                {
                    SType = StructureType.MemoryBarrier,
                    SrcAccessMask = AccessFlags.ShaderWriteBit | AccessFlags.HostWriteBit | AccessFlags.TransferWriteBit,
                    DstAccessMask = AccessFlags.TransferReadBit | AccessFlags.TransferWriteBit,
                };
                v.CmdPipelineBarrier(command,
                    PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.HostBit | PipelineStageFlags.TransferBit,
                    PipelineStageFlags.TransferBit, 0, 1, in barrier, 0, null, 0, null);
                var region = new BufferCopy
                {
                    SrcOffset = 0,
                    DstOffset = checked((ulong)destinationByteOffset),
                    Size = checked((ulong)source.Length),
                };
                v.CmdCopyBuffer(command, srcRes.Buffer, dstRes.Buffer, 1, in region);
                barrier.SrcAccessMask = AccessFlags.TransferWriteBit;
                barrier.DstAccessMask = AccessFlags.ShaderReadBit;
                v.CmdPipelineBarrier(command,
                    PipelineStageFlags.TransferBit,
                    PipelineStageFlags.ComputeShaderBit, 0, 1, in barrier, 0, null, 0, null);
                Check(v.EndCommandBuffer(command), "end resident copy command");
                var submit = new SubmitInfo
                {
                    SType = StructureType.SubmitInfo,
                    CommandBufferCount = 1,
                    PCommandBuffers = &command,
                };
                var pending = new PendingCommand(default, command, fence);
                pendingCommands.EnsureCapacity(pendingCommands.Count + 1);
                Check(v.QueueSubmit(queue, 1, in submit, fence), "submit resident copy command");
                pendingCommands.Add(pending);
            }
            catch
            {
                if (command.Handle != 0) v.FreeCommandBuffers(device, commandPool, 1, in command);
                if (fence.Handle != 0) v.DestroyFence(device, fence, null);
                throw;
            }
        }
    }

    protected override ResidentBuffer Dispatch(ResidentBuffer source, ResidentBuffer second, float[] parameters, int count)
    {
        BeginSubmission();
        var output = RentBuffer(checked((int)parameters[3] * (int)parameters[4] * ResidentPixel.Size));
        try
        {
            using var p = UploadBuffer(ResidentPixel.PackParameters(parameters));
            lock (deviceSync)
            {
                var v = vk!;
                var poolSize = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 4 };
                var poolInfo = new DescriptorPoolCreateInfo
                {
                    SType = StructureType.DescriptorPoolCreateInfo,
                    MaxSets = 1,
                    PoolSizeCount = 1,
                    PPoolSizes = &poolSize,
                };
                Check(v.CreateDescriptorPool(device, in poolInfo, null, out DescriptorPool pool), "create resident descriptor pool");
                CommandBuffer command = default;
                Fence fence = default;
                try
                {
                    var layout = descriptorSetLayout;
                    var setInfo = new DescriptorSetAllocateInfo
                    {
                        SType = StructureType.DescriptorSetAllocateInfo,
                        DescriptorPool = pool,
                        DescriptorSetCount = 1,
                        PSetLayouts = &layout,
                    };
                    Check(v.AllocateDescriptorSets(device, in setInfo, out DescriptorSet set), "allocate resident descriptor set");

                    var buffers = new[]
                    {
                        ((VulkanResidentBuffer)source).Resource,
                        ((VulkanResidentBuffer)second).Resource,
                        ((VulkanResidentBuffer)p).Resource,
                        ((VulkanResidentBuffer)output).Resource,
                    };
                    for (int i = 0; i < buffers.Length; i++)
                    {
                        var info = new DescriptorBufferInfo { Buffer = buffers[i].Buffer, Offset = 0, Range = buffers[i].Size };
                        var write = new WriteDescriptorSet
                        {
                            SType = StructureType.WriteDescriptorSet,
                            DstSet = set,
                            DstBinding = (uint)i,
                            DescriptorCount = 1,
                            DescriptorType = DescriptorType.StorageBuffer,
                            PBufferInfo = &info,
                        };
                        v.UpdateDescriptorSets(device, 1, in write, 0, null);
                    }

                    var cmdAlloc = new CommandBufferAllocateInfo
                    {
                        SType = StructureType.CommandBufferAllocateInfo,
                        CommandPool = commandPool,
                        Level = CommandBufferLevel.Primary,
                        CommandBufferCount = 1,
                    };
                    Check(v.AllocateCommandBuffers(device, in cmdAlloc, out command), "allocate resident command buffer");
                    var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
                    Check(v.CreateFence(device, in fenceInfo, null, out fence), "create resident fence");

                    var begin = new CommandBufferBeginInfo
                    {
                        SType = StructureType.CommandBufferBeginInfo,
                        Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
                    };
                    Check(v.BeginCommandBuffer(command, in begin), "begin resident command buffer");

                    var barrier = new MemoryBarrier
                    {
                        SType = StructureType.MemoryBarrier,
                        SrcAccessMask = AccessFlags.ShaderWriteBit | AccessFlags.HostWriteBit,
                        DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
                    };
                    v.CmdPipelineBarrier(command,
                        PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.HostBit,
                        PipelineStageFlags.ComputeShaderBit, 0, 1, in barrier, 0, null, 0, null);

                    v.CmdBindPipeline(command, PipelineBindPoint.Compute, pipeline);
                    v.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, pipelineLayout, 0, 1, in set, 0, null);
                    v.CmdDispatch(command, (uint)((count + 255) / 256), 1, 1);

                    barrier.SrcAccessMask = AccessFlags.ShaderWriteBit;
                    barrier.DstAccessMask = AccessFlags.HostReadBit;
                    v.CmdPipelineBarrier(command,
                        PipelineStageFlags.ComputeShaderBit,
                        PipelineStageFlags.HostBit, 0, 1, in barrier, 0, null, 0, null);

                    Check(v.EndCommandBuffer(command), "end resident command buffer");

                    var submit = new SubmitInfo
                    {
                        SType = StructureType.SubmitInfo,
                        CommandBufferCount = 1,
                        PCommandBuffers = &command,
                    };
                    var pending = new PendingCommand(pool, command, fence);
                    pendingCommands.EnsureCapacity(pendingCommands.Count + 1);
                    Check(v.QueueSubmit(queue, 1, in submit, fence), "submit resident command buffer");
                    pendingCommands.Add(pending);
                }
                catch
                {
                    if (command.Handle != 0) v.FreeCommandBuffers(device, commandPool, 1, in command);
                    if (fence.Handle != 0) v.DestroyFence(device, fence, null);
                    v.DestroyDescriptorPool(device, pool, null);
                    throw;
                }
            }
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    protected override void Synchronize()
    {
        lock (deviceSync)
        {
            if (vk is null || device.Handle == 0 || pendingCommands.Count == 0) return;
            var v = vk;
            Exception? error = null;
            foreach (var pending in pendingCommands)
            {
                var fence = pending.Fence;
                try { Check(v.WaitForFences(device, 1, in fence, true, ulong.MaxValue), "wait for resident fence"); }
                catch (Exception ex) { error ??= ex; }
            }
            foreach (var pending in pendingCommands)
            {
                var cmd = pending.Command;
                if (cmd.Handle != 0) v.FreeCommandBuffers(device, commandPool, 1, in cmd);
                if (pending.Fence.Handle != 0) v.DestroyFence(device, pending.Fence, null);
                if (pending.Pool.Handle != 0) v.DestroyDescriptorPool(device, pending.Pool, null);
            }
            pendingCommands.Clear();
            if (error is not null)
                ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    protected override void Release()
    {
        lock (deviceSync)
        {
            if (vk is null) return;
            var v = vk;
            try
            {
                if (device.Handle != 0)
                {
                    foreach (var pending in pendingCommands)
                    {
                        var fence = pending.Fence;
                        if (fence.Handle != 0) v.WaitForFences(device, 1, in fence, true, ulong.MaxValue);
                        var cmd = pending.Command;
                        if (cmd.Handle != 0) v.FreeCommandBuffers(device, commandPool, 1, in cmd);
                        if (pending.Fence.Handle != 0) v.DestroyFence(device, pending.Fence, null);
                        if (pending.Pool.Handle != 0) v.DestroyDescriptorPool(device, pending.Pool, null);
                    }
                    pendingCommands.Clear();
                    v.DeviceWaitIdle(device);

                    if (pipeline.Handle != 0) v.DestroyPipeline(device, pipeline, null);
                    if (pipelineLayout.Handle != 0) v.DestroyPipelineLayout(device, pipelineLayout, null);
                    if (descriptorSetLayout.Handle != 0) v.DestroyDescriptorSetLayout(device, descriptorSetLayout, null);
                    if (shaderModule.Handle != 0) v.DestroyShaderModule(device, shaderModule, null);
                    if (commandPool.Handle != 0) v.DestroyCommandPool(device, commandPool, null);
                    v.DestroyDevice(device, null);
                }
                if (instance.Handle != 0)
                    v.DestroyInstance(instance, null);
            }
            finally
            {
                pipeline = default;
                pipelineLayout = default;
                descriptorSetLayout = default;
                shaderModule = default;
                commandPool = default;
                device = default;
                instance = default;
                v.Dispose();
                vk = null;
            }
        }
    }

    private static void Check(Result result, string operation)
    {
        if (result != Result.Success)
            throw new InvalidOperationException($"Vulkan {operation} failed: {result}.");
    }
}
