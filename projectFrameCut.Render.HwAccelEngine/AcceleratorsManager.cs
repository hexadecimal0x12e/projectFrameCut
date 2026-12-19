#if WINDOWS || LINUX || HEADLESS
using ILGPU;
using ILGPU.Runtime;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Render.HwAccelEngine
{
    public static class AcceleratorsManager
    {
        private static int activeExecutions;
        private static bool resetting;
        public sealed class ExecutionLease : IDisposable
        {
            public Accelerator[] Accelerators { get; }

            private bool disposed;
            internal ExecutionLease(Accelerator[] accelerators) => Accelerators = accelerators;
            public void Dispose()
            {
                lock (InitializationLock)
                {
                    if (disposed)
                        return;
                    disposed = true;
                    activeExecutions--;
                    Monitor.PulseAll(InitializationLock);
                }
            }
        }

        public static ExecutionLease AcquireExecution()
        {
            lock (InitializationLock)
            {
                while (resetting)
                    Monitor.Wait(InitializationLock);
                var accelerators = Accelerators;
                activeExecutions++;
                return new(accelerators);
            }
        }

        private static readonly object InitializationLock = new();
        private static readonly List<Accelerator> ownedAccelerators = [];
        private static Context? context;
        private static Accelerator? defaultAccelerator;
        private static Accelerator[] acceleratorsForRendering = Array.Empty<Accelerator>();
        private static volatile bool isDefaultInitialized;
        private static volatile bool areRenderingAcceleratorsInitialized;
        private static volatile bool useExternalBackend;
        private static int temporaryLocalScopes;
        private static bool isMultiAccelEnabled;
        private static AcceleratorsStore? configurationOverride;
        private static bool IsExternalBackendActive => useExternalBackend && Volatile.Read(ref temporaryLocalScopes) == 0;
        public static bool UseExternalBackend
        {
            get => useExternalBackend;
            set
            {
                lock (InitializationLock)
                {
                    if (useExternalBackend == value)
                        return;
                    useExternalBackend = value;
                    if (value && temporaryLocalScopes == 0)
                        DisposeOwnedResources();
                    Logger.Log(value ? "[AcceleratorsManager] Local ILGPU initialization disabled; compute is handled by the RPC Worker." : "[AcceleratorsManager] RPC Worker is unavailable; local ILGPU initialization is enabled.");
                }
            }
        }

        public static IDisposable? BeginTemporaryLocalAcceleration()
        {
            lock (InitializationLock)
            {
                if (!useExternalBackend)
                    return null;
                temporaryLocalScopes++;
            }
            return new TemporaryLocalAccelerationScope();
        }

        private sealed class TemporaryLocalAccelerationScope : IDisposable
        {
            private bool disposed;
            public void Dispose()
            {
                lock (InitializationLock)
                {
                    if (disposed)
                        return;
                    disposed = true;
                    temporaryLocalScopes--;
                    if (temporaryLocalScopes == 0 && useExternalBackend)
                        DisposeOwnedResources();
                }
            }
        }

        public static Accelerator? DefaultAccelerator
        {
            get
            {
                EnsureInitialized();
                return defaultAccelerator;
            }

            set
            {
                lock (InitializationLock)
                {
                    defaultAccelerator = value;
                    isDefaultInitialized = true;
                }
            }
        }

        public static Accelerator[] AcceleratorsForRendering
        {
            get
            {
                EnsureInitialized(true);
                return acceleratorsForRendering;
            }

            set
            {
                lock (InitializationLock)
                {
                    acceleratorsForRendering = value ?? Array.Empty<Accelerator>();
                    areRenderingAcceleratorsInitialized = true;
                    isMultiAccelEnabled = acceleratorsForRendering.Length > 1;
                }
            }
        }

        public static bool IsRendering = false;
        public static bool IsMultiAccelEnabled
        {
            get
            {
                if (!areRenderingAcceleratorsInitialized)
                {
                    var store = ReadConfiguration();
                    return store is not null && store.EnableMultiAccel && store.RenderingAcceleratorNames.Distinct().Skip(1).Any();
                }

                return isMultiAccelEnabled;
            }

            private set => isMultiAccelEnabled = value;
        }

        /// <summary>
        /// Gets the accelerators for the current workload. The first access creates
        /// the ILGPU context and devices; loading the plugin itself does not.
        /// </summary>
        public static Accelerator[] Accelerators
        {
            get
            {
                EnsureInitialized(IsRendering);
                if (IsRendering)
                    return acceleratorsForRendering;
                return defaultAccelerator is not null ? [defaultAccelerator] : Array.Empty<Accelerator>();
            }
        }

        /// <summary>
        /// Enumerate all available ILGPU devices for settings UI using a temporary context.
        /// </summary>
        public static AcceleratorDeviceInfo[] DiscoverDevices()
        {
            try
            {
                using var discoveryContext = Context.Create(b => b.Default().EnableAlgorithms());
                var list = discoveryContext.Devices.ToList();
                var result = new AcceleratorDeviceInfo[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    result[i] = new AcceleratorDeviceInfo
                    {
                        Index = i,
                        Name = list[i].Name,
                        Type = list[i].AcceleratorType.ToString()
                    };
                }

                return result;
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "discover ILGPU accelerators");
                return Array.Empty<AcceleratorDeviceInfo>();
            }
        }

        // Settings and workers resolve the same selection without creating local accelerators.
        public static AcceleratorsStore GetConfiguration(AcceleratorDeviceInfo[]? devices = null)
        {
            lock (InitializationLock)
            {
                var store = ReadConfiguration();
                if (devices is null)
                    return new AcceleratorsStore
                    {
                        MainAcceleratorName = store?.MainAcceleratorName ?? "",
                        RenderingAcceleratorNames = store?.RenderingAcceleratorNames?.ToArray() ?? [],
                        EnableMultiAccel = store?.EnableMultiAccel ?? false
                    };
                var main = devices.FirstOrDefault(d => d.Name == store?.MainAcceleratorName)
                    ?? devices.FirstOrDefault(d => d.Type != "CPU");
                var names = store is { EnableMultiAccel: true } && store.RenderingAcceleratorNames.Length > 0
                    ? store.RenderingAcceleratorNames.Where(name => devices.Any(d => d.Name == name)).Distinct().ToArray()
                    : Array.Empty<string>();
                if (names.Length == 0 && main is not null)
                    names = [main.Name];
                return new AcceleratorsStore
                {
                    MainAcceleratorName = main?.Name ?? "",
                    RenderingAcceleratorNames = names,
                    EnableMultiAccel = store?.EnableMultiAccel ?? false
                };
            }
        }

        private static void EnsureInitialized(bool forRendering = false)
        {
            if (IsExternalBackendActive || (forRendering ? areRenderingAcceleratorsInitialized : isDefaultInitialized))
                return;
            lock (InitializationLock)
            {
                if (!IsExternalBackendActive && !(forRendering ? areRenderingAcceleratorsInitialized : isDefaultInitialized))
                    InitializeCore(forRendering);
            }
        }

        /// <summary>
        /// Explicitly reloads accels.json. Normal callers should use the accelerator
        /// properties and let them initialize on demand.
        /// </summary>
        public static void InitializeAccelerators()
        {
            lock (InitializationLock)
            {
                DisposeOwnedResources();
                if (!IsExternalBackendActive)
                    InitializeCore(IsRendering);
            }
        }

        private static void InitializeCore(bool initializeRendering)
        {
            try
            {
                context ??= Context.Create(builder => builder.Default().EnableAlgorithms());
                var allDevices = context.Devices.ToList();
                var store = GetConfiguration(allDevices.Select((d, i) => new AcceleratorDeviceInfo
                {
                    Index = i,
                    Name = d.Name,
                    Type = d.AcceleratorType.ToString()
                }).ToArray());
                Accelerator GetOrCreateAccelerator(ILGPU.Runtime.Device device)
                {
                    var existing = ownedAccelerators.FirstOrDefault(a => a.Name == device.Name);
                    if (existing is not null)
                        return existing;
                    var accelerator = device.CreateAccelerator(context);
                    ownedAccelerators.Add(accelerator);
                    return accelerator;
                }

                if (!isDefaultInitialized)
                {
                    var mainDevice = allDevices.FirstOrDefault(c => c.Name == store.MainAcceleratorName);
                    defaultAccelerator = mainDevice is not null ? GetOrCreateAccelerator(mainDevice) : null;
                    isDefaultInitialized = true;
                    Logger.Log($"[AcceleratorsManager] Initialized default accelerator: {defaultAccelerator?.Name ?? "none"} ({defaultAccelerator?.AcceleratorType.ToString() ?? "none"}).");
                }

                if (initializeRendering && !areRenderingAcceleratorsInitialized)
                {
                    if (store.EnableMultiAccel)
                    {
                        acceleratorsForRendering = store.RenderingAcceleratorNames
                            .Select(name => allDevices.First(c => c.Name == name))
                            .Select(GetOrCreateAccelerator).Distinct().ToArray();
                    }
                    else
                    {
                        acceleratorsForRendering = defaultAccelerator is not null ? [defaultAccelerator] : Array.Empty<Accelerator>();
                    }
                    IsMultiAccelEnabled = acceleratorsForRendering.Length > 1;
                    areRenderingAcceleratorsInitialized = true;
                    Logger.Log($"[AcceleratorsManager] Initialized {acceleratorsForRendering.Length} rendering accelerator(s): {string.Join(", ", acceleratorsForRendering.Select(a => $"{a.Name} ({a.AcceleratorType})"))}.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "initialize ILGPU accelerators");
                DisposeOwnedResources();
                throw;
            }
        }

        private static AcceleratorsStore? ReadConfiguration()
        {
            if (configurationOverride is not null)
                return configurationOverride;
#if HEADLESS
            var plugin = GlobalPluginHelper.PluginGetter?.Invoke("projectFrameCut.Render.HwAccelEngine");
            var dataPath = plugin is not null ? Path.Combine(plugin.GetPluginDataRoot(), "accels.json") : null;
#else
            var dataPath = HwAccelEnginePlugin.dataRootPath is not null ? Path.Combine(HwAccelEnginePlugin.dataRootPath, "accels.json") : null;
#endif
            if (dataPath is null || !File.Exists(dataPath))
                return null;
            try
            {
                return JsonSerializer.Deserialize<AcceleratorsStore>(File.ReadAllText(dataPath));
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "read ILGPU accelerator configuration");
                return null;
            }
        }

        private static void DisposeOwnedResources()
        {
            while (resetting)
                Monitor.Wait(InitializationLock);
            resetting = true;
            try
            {
                while (activeExecutions > 0)
                    Monitor.Wait(InitializationLock);
                // Only a non-null context marks accelerators owned by this manager.
                if (context is not null)
                {
                    foreach (var accelerator in ownedAccelerators)
                        accelerator.Dispose();
                    context.Dispose();
                }

                ownedAccelerators.Clear();
                context = null;
                defaultAccelerator = null;
                acceleratorsForRendering = Array.Empty<Accelerator>();
                IsMultiAccelEnabled = false;
                isDefaultInitialized = false;
                areRenderingAcceleratorsInitialized = false;
                projectFrameCut.Render.Effect.EffectHelper.InvalidateImplementations();
            }
            finally
            {
                resetting = false;
                Monitor.PulseAll(InitializationLock);
            }
        }

        /// <summary>
        /// Persist accelerator selection and invalidate the current devices. The new
        /// selection is created only when an accelerator property is next requested.
        /// </summary>
        public static void ApplyConfiguration(string mainDeviceName, string[] renderingDeviceNames, bool enableMultiAccel)
        {
#if WINDOWS || LINUX
            if (HwAccelEnginePlugin.dataRootPath is null)
                throw new InvalidOperationException("The hardware accelerator configuration directory is not initialized.");
            var dataPath = Path.Combine(HwAccelEnginePlugin.dataRootPath, "accels.json");
            var store = new AcceleratorsStore
            {
                MainAcceleratorName = mainDeviceName,
                RenderingAcceleratorNames = renderingDeviceNames.ToArray(),
                EnableMultiAccel = enableMultiAccel
            };
            lock (InitializationLock)
            {
                Directory.CreateDirectory(HwAccelEnginePlugin.dataRootPath);
                File.WriteAllText(dataPath, JsonSerializer.Serialize(store));
                configurationOverride = null;
                DisposeOwnedResources();
            }
            Logger.Log($"[AcceleratorsManager] Saved accelerator configuration to '{dataPath}': main={mainDeviceName}, rendering={string.Join(", ", renderingDeviceNames)}, multi={enableMultiAccel}.");
#endif
        }

        public static void SetDefaultAccelerator(string deviceName)
        {
            ApplyConfiguration(deviceName, [deviceName], false);
        }

        public static void ConfigureDevices(string mainDeviceName, string[] renderingDeviceNames, bool enableMultiAccel)
        {
            lock (InitializationLock)
            {
                DisposeOwnedResources();
                configurationOverride = new AcceleratorsStore
                {
                    MainAcceleratorName = mainDeviceName,
                    RenderingAcceleratorNames = renderingDeviceNames.ToArray(),
                    EnableMultiAccel = enableMultiAccel
                };
            }
            Logger.Log($"[AcceleratorsManager] Using accelerator configuration: main={mainDeviceName}, rendering={string.Join(", ", renderingDeviceNames)}, multi={enableMultiAccel}.");
        }

        public static void ReleaseResources()
        {
            lock (InitializationLock)
            {
                DisposeOwnedResources();
                configurationOverride = null;
            }
        }

        public sealed class AcceleratorsStore
        {
            public string MainAcceleratorName { get; set; } = "";
            public string[] RenderingAcceleratorNames { get; set; } = Array.Empty<string>();
            public bool EnableMultiAccel { get; set; }
        }
    }

    public class AcceleratorDeviceInfo
    {
        public int Index { get; set; }
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
    }
}
#endif
