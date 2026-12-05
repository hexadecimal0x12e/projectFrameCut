using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Services;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace projectFrameCut.Platforms.Headless;

internal static class HeadlessExternalPluginBackend
{
    internal static async Task RunAsync(string[] args, string? pluginAssembly, CancellationToken cancellationToken,
        int? androidPort, string? pluginDataRoot)
    {
        if (pluginAssembly is not null) ArgumentException.ThrowIfNullOrWhiteSpace(pluginAssembly);

        AssemblyDependencyResolver? resolver = null;
        string? assemblyDirectory = null;
        var loadContext = AssemblyLoadContext.Default;
        loadContext.Resolving += ResolveAssembly;
        loadContext.ResolvingUnmanagedDll += ResolveNativeLibrary;
        try
        {
            await ExternalPluginBackend.RunAsync(args, context =>
            {
                if (pluginAssembly is null && context.PluginId != Path.GetFileName(context.PluginId))
                    throw new ArgumentException("--pluginId must be a file name when --pluginAssembly is omitted.");
                var path = Path.GetFullPath(pluginAssembly ?? context.PluginId + ".dll", context.PluginRoot);
                if (!File.Exists(path)) throw new FileNotFoundException($"External backend plugin assembly '{path}' was not found.", path);

                if (androidPort is not null) Directory.CreateDirectory(MauiProgram.CachePath);
                var dataRoot = androidPort is null ? MauiProgram.DataPath ?? CLIProgram.GetOption(args, "dataRoot", required: false) : null;
                CLIProgram.InitializeRenderRuntime(dataRoot ?? CLIProgram.GetOption(args, "sessionRoot")!, loadRenderPlugins: false);
                assemblyDirectory = Path.GetDirectoryName(path);
                resolver = new(path);
                Log($"Loading external backend plugin '{context.PluginId}' from '{path}'.");
                return PluginService.CreateIPluginFromAsb(loadContext.LoadFromAssemblyPath(path), context.PluginRoot, context.Locale)
                    ?? throw new InvalidOperationException("PluginLoader.CreateInstance did not return IPluginBase.");
            }, cancellationToken, androidPort, pluginDataRoot).ConfigureAwait(false);
        }
        finally
        {
            loadContext.Resolving -= ResolveAssembly;
            loadContext.ResolvingUnmanagedDll -= ResolveNativeLibrary;
        }

        Assembly? ResolveAssembly(AssemblyLoadContext context, AssemblyName name)
        {
            if (resolver is null || assemblyDirectory is null) return null;
            var path = resolver.ResolveAssemblyToPath(name) ?? Path.Combine(assemblyDirectory, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        }

        IntPtr ResolveNativeLibrary(Assembly _, string name)
        {
            var path = resolver?.ResolveUnmanagedDllToPath(name);
            return path is null ? IntPtr.Zero : NativeLibrary.Load(path);
        }
    }
}
