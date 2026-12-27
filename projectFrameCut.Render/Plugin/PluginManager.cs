using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Render.Sources;
using projectFrameCut.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using projectFrameCut.Drawing.Vector.ImportExport;

namespace projectFrameCut.Render.Plugin
{
    public static class PluginManager
    {
        public const int CurrentPluginAPIVersion = IPluginBase.CurrentPluginAPIVersion;
        private static Dictionary<string, IPluginBase> loadedPlugins = new();
        private static readonly HashSet<string> projectPluginIds = new(StringComparer.Ordinal);
        public static IReadOnlyDictionary<string, IPluginBase> LoadedPlugins => loadedPlugins;
        public static IReadOnlyCollection<string> ProjectPluginIds => projectPluginIds;
        public static Func<string, ProjectJSONStructure, CancellationToken, Task>? ProjectPluginLoader { get; set; }
        public static Func<Task>? ProjectPluginUnloader { get; set; }
        public static bool Inited { get; private set; } = false;

        public static Func<string, string?>? ExtenedLocalizationGetter = null;
        public static string CurrentLocale = "en-US";

        public static void InitGlobalGetter()
        {
            if (GlobalPluginHelper.PluginGetter is null)
            {
                //LogDiagnostic($"Initing Global getter, {Environment.StackTrace}");
                GlobalPluginHelper.PluginGetter = (id) =>
                {
                    if (loadedPlugins.TryGetValue(id, out IPluginBase? value))
                    {
                        return value;
                    }
                    return null;
                };
                return;
            }
            throw new InvalidOperationException("GlobalPluginHelper has already been initialized.");
        }

        public static void Init(IEnumerable<IPluginBase> plugins)
        {
            if (Inited) throw new InvalidOperationException("PluginManager has already been initialized.");
            Inited = true;
            loadedPlugins.Clear();
            projectPluginIds.Clear();
            foreach (var plugin in plugins)
            {
                if (plugin.Properties.TryGetValue("IsInternalPlugin", out var value) && bool.TryParse(value, out var result) && result) plugin.OnLoaded(out _);
                loadedPlugins.Add(plugin.PluginID, plugin);
                IPluginBase.EffectImplementations.Register(plugin.PluginID, plugin.EffectImplementationProvider);
                IPluginBase.ResourceKinds.Register(plugin.PluginID, plugin.ResourceKindCapabilities);
                Logger.Log($"Plugin {plugin.PluginID} loaded.");
            }


        }

        public static void Unload(string id)
        {
            if (loadedPlugins.TryGetValue(id, out IPluginBase? value))
            {
                try
                {
                    value.OnClosing();
                }
                catch { }
                loadedPlugins.Remove(id);
                IPluginBase.EffectImplementations.Unregister(id);
                IPluginBase.ResourceKinds.Unregister(id);
                projectPluginIds.Remove(id);
                Logger.Log($"Plugin {id} unloaded.");
            }
        }

        public static void ForceUnloadAll()
        {
            Inited = false;
            foreach (var item in loadedPlugins)
            {
                try
                {
                    item.Value.OnClosing();
                }
                catch { }
                IPluginBase.EffectImplementations.Unregister(item.Key);
                IPluginBase.ResourceKinds.Unregister(item.Key);
            }
            loadedPlugins.Clear();
            projectPluginIds.Clear();
        }

        public static void LoadFrom(IPluginBase pluginInstance)
        {
            ArgumentNullException.ThrowIfNull(pluginInstance, nameof(pluginInstance));
            try
            {
                if (pluginInstance.PluginAPIVersion == CurrentPluginAPIVersion)
                {
                    if (!loadedPlugins.TryAdd(pluginInstance.PluginID, pluginInstance))
                    {
                        var old = loadedPlugins[pluginInstance.PluginID];
                        loadedPlugins[pluginInstance.PluginID] = pluginInstance;
                        IPluginBase.EffectImplementations.Register(pluginInstance.PluginID, pluginInstance.EffectImplementationProvider);
                        IPluginBase.ResourceKinds.Register(pluginInstance.PluginID, pluginInstance.ResourceKindCapabilities);
                        try { old.OnClosing(); } catch { }
                    }
                    else
                    {
                        IPluginBase.EffectImplementations.Register(pluginInstance.PluginID, pluginInstance.EffectImplementationProvider);
                        IPluginBase.ResourceKinds.Register(pluginInstance.PluginID, pluginInstance.ResourceKindCapabilities);
                    }
                }
                else
                {
                    throw new InvalidProgramException($"Plugin {pluginInstance.Name} has incompatible API version {pluginInstance.PluginAPIVersion}, expected {CurrentPluginAPIVersion}.");
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "load plugins from assembly", "PluginManager");
                return;
            }

            Logger.Log($"Plugin {pluginInstance.PluginID} loaded.");

        }

        public static void LoadProjectPlugin(IPluginBase pluginInstance)
        {
            ArgumentNullException.ThrowIfNull(pluginInstance);
            if (pluginInstance.PluginAPIVersion != CurrentPluginAPIVersion)
                throw new InvalidProgramException($"Plugin {pluginInstance.Name} has incompatible API version {pluginInstance.PluginAPIVersion}, expected {CurrentPluginAPIVersion}.");
            if (loadedPlugins.ContainsKey(pluginInstance.PluginID))
                throw new InvalidOperationException($"Plugin id '{pluginInstance.PluginID}' is already loaded.");
            loadedPlugins.Add(pluginInstance.PluginID, pluginInstance);
            IPluginBase.EffectImplementations.Register(pluginInstance.PluginID, pluginInstance.EffectImplementationProvider);
            IPluginBase.ResourceKinds.Register(pluginInstance.PluginID, pluginInstance.ResourceKindCapabilities);
            projectPluginIds.Add(pluginInstance.PluginID);
            Logger.Log($"Project plugin {pluginInstance.PluginID} loaded.");
        }

        public static void UnloadProjectPlugins()
        {
            foreach (var id in projectPluginIds.ToArray())
                Unload(id);
            projectPluginIds.Clear();
        }

        public static void UnloadPlugin(string id)
        {
            if (loadedPlugins.TryGetValue(id, out IPluginBase? value))
            {
                value.OnClosing();
                loadedPlugins.Remove(id);
                IPluginBase.EffectImplementations.Unregister(id);
                IPluginBase.ResourceKinds.Unregister(id);
                projectPluginIds.Remove(id);
                Logger.Log($"Plugin {id} unloaded.");
            }
        }

        public static string GetLocalizationItem(string key, string fallback)
        {
            foreach (var plugin in LoadedPlugins.Values)
            {
                var localizedString = plugin.ReadLocalizationItem(key, CurrentLocale);
                if (!string.IsNullOrEmpty(localizedString))
                {
                    return localizedString;
                }
            }
            if (ExtenedLocalizationGetter != null)
            {
                var str = ExtenedLocalizationGetter(key);
                return str ?? fallback;
            }
            return fallback;
        }

        public static string GetLocalizationItemInSpecificPlugin(this IPluginBase src, string key, string fallback)
        {
            var localizedString = src?.ReadLocalizationItem(key, CurrentLocale);
            if (!string.IsNullOrEmpty(localizedString))
            {
                return localizedString;
            }
            return fallback;
        }



        public static IClip CreateClip(JsonElement source)
        {
            var dto = source.Deserialize<ClipDraftDTO>();
            if (dto?.MetaData is { } metadata)
            {
                int count = metadata.Count;
                ClipInitializationFailure.Clear(metadata);
                if (metadata.Count != count)
                {
                    source = JsonSerializer.SerializeToElement(dto);
                    Log($"Cleared saved initialization failure for clip {dto.Name} ({dto.Id}).");
                }
            }
            if (dto is not null && ProjectReferencePart.Read(dto.MetaData) is { } part)
                return new ReferencePartClip(dto, part);
            var type = source.GetProperty("FromPlugin").GetString();
            var name = source.GetProperty("Name").GetString();

            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("Invalid clip data.");
            }

            if (PluginManager.LoadedPlugins.TryGetValue(type, out var plugin))
            {
                if (dto is not null && VideoClipRotation.Migrate(dto)) source = JsonSerializer.SerializeToElement(dto);
                var clip = plugin.ClipCreator(source);
                if (clip is TextClip { ClipType: ClipMode.TextClip } textClip)
                {
                    textClip.ExtraData ??= new();
                    if (dto?.MetaData is { } textData)
                        foreach (var (key, value) in textData)
                            if (key != nameof(IClip.ExtraData)) textClip.ExtraData[key] = value;
                    textClip.InitializeTextEntries();
                }
                else clip.ExtraData = dto?.MetaData ?? new();
                if (clip is TtsClip ttsClip)
                {
                    ttsClip.InitializeTtsSource();
                }
                clip.Rotation = VideoClipRotation.Normalize(dto?.Rotation ?? 0);
                clip.Opacity = dto?.Opacity ?? 1;
                if (clip is IVectorContentClip vectorClip)
                {
                    vectorClip.ClipAntiAliasMode = source.TryGetProperty("VectorAntiAliasMode", out var aaModeProp) && aaModeProp.ValueKind == JsonValueKind.String
                        ? Enum.TryParse<AntiAliasMode>(aaModeProp.GetString(), out var parsedMode) && Enum.IsDefined<AntiAliasMode>(parsedMode) ? parsedMode : null
                        : null;
                }
                return clip;
            }
            else
            {
                throw new ArgumentException($"Plugin not found: {type}");
            }
        }

        public static ISoundTrack CreateSoundTrack(JsonElement source)
        {
            var referenceDto = source.Deserialize<SoundtrackDTO>();
            if (referenceDto?.MetaData is { } metadata)
            {
                int count = metadata.Count;
                ClipInitializationFailure.Clear(metadata);
                if (metadata.Count != count) source = JsonSerializer.SerializeToElement(referenceDto);
            }
            if (referenceDto is not null && ProjectReferencePart.Read(referenceDto.MetaData) is { } part)
                return ProjectReferenceRuntime.CreateDetachedTrack(referenceDto, part);
            var type = source.GetProperty("FromPlugin").GetString();
            var name = source.GetProperty("Name").GetString();

            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("Invalid soundtrack data.");
            }

            if (PluginManager.LoadedPlugins.TryGetValue(type, out var plugin))
            {
                return plugin.SoundTrackCreator(source);
            }
            throw new ArgumentException($"Plugin not found: {type}");

        }

        public static ISoundTrack CreateNewSoundTrack(string pluginID, string soundTrackType, string id, string name)
        {
            if (PluginManager.LoadedPlugins.TryGetValue(pluginID, out var plugin))
            {
                if (plugin.SoundTrackProvider.TryGetValue(soundTrackType, out var creator))
                {
                    return creator(id, name);
                }
                else
                {
                    throw new ArgumentException($"SoundTrack type not found: {soundTrackType} in plugin {pluginID}");
                }
            }
            throw new ArgumentException($"Plugin not found: {pluginID}");

        }

        public static IEffect CreateEffect(EffectAndMixtureJSONStructure stru, EffectImplementType type = EffectImplementType.NotSpecified)
        {
            IEffect effect = null!;
            if (PluginManager.LoadedPlugins.TryGetValue(stru.FromPlugin, out var plugin))
            {
                // Strip the reserved __Binding_* keys before the factory consumes the parameters
                // (ConvertElementDictToObjectDict would throw on undefined parameter types), then
                // restore the original dictionary so the binding state survives for later rebuilds.
                var originalParameters = stru.Parameters;
                var stripped = StripBindings(originalParameters ?? new Dictionary<string, object>());
                bool replaced = !ReferenceEquals(stripped, originalParameters);
                if (replaced) stru.Parameters = stripped;
                try
                {
                    effect = plugin.EffectCreator(stru, type);
                }
                catch (Exception ex)
                {
                    Log(ex, $"Create effect {stru.Name}/{stru.TypeName}", effect);
                    throw;
                }
                finally
                {
                    if (replaced) stru.Parameters = originalParameters;
                }
                try
                {
                    effect.Index = stru.Index;
                    effect.Enabled = stru.Enabled;
                    effect.BindedEffectProvidingSystemID = stru.BindedEffectGroupID;
                    effect.Initialize();
                }
                catch (Exception ex)
                {
                    Log(ex, $"Init effect {effect?.Name}/{stru.TypeName}", effect);
                    if (effect is IDisposable disposable) disposable.Dispose();
                    throw;
                }
                return effect;
            }
            else
            {
                throw new ArgumentException($"Plugin not found: {stru.FromPlugin}");
            }
        }
        public static IEffect CreateEffect(EffectAndMixtureJSONStructure stru, int relativeWidth, int relativeHeight)
        {
            // Only use the provided resolution as fallback when the effect doesn't have its own
            if (stru.RelativeWidth <= 0) stru.RelativeWidth = relativeWidth;
            if (stru.RelativeHeight <= 0) stru.RelativeHeight = relativeHeight;
            return CreateEffect(stru, stru.ImplementType);
        }

        public static string NormalizeVideoDecoderName(string? name) => name switch
        {
            "DecoderContext8Bit" or "DecoderContext16Bit" => nameof(DecoderContextFP16),
            "DecoderContextHW" => nameof(DecoderContextHWFP16),
            "HDRDecoderContext" => nameof(HDRDecoderContextFP16),
            _ => name ?? string.Empty,
        };

        public static IVideoSource CreateVideoSource(string filePath, IPicture.PicturePixelMode? PreferredTargetPPB = null)
        {
            if (ProjectExternalVideoSource.IsPath(filePath)) return ProjectExternalVideoSource.Open(filePath);
            if (RemoteRpcVideoSource.IsPath(filePath)) return RemoteRpcVideoSource.Open(filePath);
            if (FilePayloadReference.IsPath(filePath))
            {
                var stream = FilePayloadSourceRuntime.OpenStream(filePath);
                try { return CreateVideoSourceFromStream(stream, stream.Length, FilePayloadSourceRuntime.GetExtension(filePath)); }
                catch { stream.Dispose(); throw; }
            }
            if (filePath.StartsWith("#"))
            {
                var part = filePath.Substring(1).Split(',', 2);
                if (part.Length != 2) throw new ArgumentException($"Invalid specified video decoder path '{filePath}'.", nameof(filePath));
                var decoder = NormalizeVideoDecoderName(part[0]);
                var supportedPlugin = LoadedPlugins.Values.FirstOrDefault(p => p.VideoSourceProvider.ContainsKey(decoder));
                if (supportedPlugin is null) throw new NotSupportedException($"The specificed video decoder '{decoder}' was not found for the file '{filePath}'.");
                return supportedPlugin.VideoSourceProvider[decoder].CreateNew(part[1]);

            }
            else if (!File.Exists(filePath) && !filePath.StartsWith("#"))
            {
                throw new FileNotFoundException("The specified video file was not found.", filePath);
            }

            foreach (var plugin in LoadedPlugins.Values)
            {
                try
                {
                    var source = plugin.VideoSourceCreator(filePath);
                    if (source != null)
                    {
                        return source;
                    }
                }
                catch (Exception ex)
                {
                    if (Debugger.IsAttached) Log(ex, $"Init decoder for {filePath}");
                    // Ignore and try next plugin
                }
            }
            throw new NotSupportedException($"No suitable video source found for the given file '{filePath}'.");
        }

        /// <summary>
        /// Creates a decoder directly over a seekable stream. Used for file payload references
        /// so the selected file never has to be copied into the asset library.
        /// </summary>
        public static IVideoSource CreateVideoSourceFromStream(Stream stream, long length, string extensionHint)
        {
            ArgumentNullException.ThrowIfNull(stream);
            var extension = string.IsNullOrWhiteSpace(extensionHint) ? string.Empty :
                extensionHint.StartsWith('.') ? extensionHint : "." + extensionHint;
            foreach (var plugin in LoadedPlugins.Values)
            {
                foreach (var provider in plugin.VideoSourceProvider.Values)
                {
                    if (extension.Length > 0 && !provider.PreferredExtension.Contains(extension, StringComparer.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var source = provider.FromStream(stream, length);
                        if (source is not null) return source;
                    }
                    catch (Exception ex)
                    {
                        if (Debugger.IsAttached) Log(ex, $"Create stream decoder for {extension}");
                    }
                    if (stream.CanSeek) stream.Position = 0;
                    else throw new NotSupportedException($"The '{extension}' decoder consumed a non-seekable file payload stream.");
                }
            }
            if (stream.CanSeek) stream.Position = 0;
            return new DecoderContextFP16(stream, length);
        }

        public static IAudioSource CreateAudioSource(string filePath)
        {
            if (FilePayloadReference.IsPath(filePath))
                filePath = FilePayloadSourceRuntime.MaterializeToCache(filePath);
            if (ProjectExternalAudioSource.IsPath(filePath) || RemoteRpcAudioSource.IsPath(filePath))
            {
                var source = ProjectExternalAudioSource.IsPath(filePath) ? ProjectExternalAudioSource.Open(filePath) : RemoteRpcAudioSource.Open(filePath);
                try { source.Initialize(); return source; }
                catch { source.Dispose(); throw; }
            }
            if (!File.Exists(filePath) && !filePath.StartsWith("#"))
            {
                throw new FileNotFoundException("The specified video file was not found.", filePath);
            }
            foreach (var plugin in LoadedPlugins.Values)
            {
                try
                {
                    var source = plugin.AudioSourceCreator(filePath);
                    if (source != null)
                    {
                        return source;
                    }
                }
                catch
                {
                    // Ignore and try next plugin
                }
            }
            throw new NotSupportedException($"No suitable audio source found for the given file '{filePath}'.");
        }

        /// <summary>
        /// Create a registered virtual video source. When <paramref name="pluginId"/> is omitted, the type name must be unique across loaded plugins.
        /// </summary>
        public static IVirtualVideoSource CreateVirtualVideoSource(string typeName, string? pluginId = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
            IPluginBase plugin;
            if (!string.IsNullOrWhiteSpace(pluginId))
            {
                plugin = LoadedPlugins.GetValueOrDefault(pluginId)
                    ?? throw new KeyNotFoundException($"Plugin '{pluginId}' was not found.");
            }
            else
            {
                var providers = LoadedPlugins.Values.Where(p => p.VirtualVideoSourceProvider.ContainsKey(typeName)).ToArray();
                if (providers.Length == 0) throw new NotSupportedException($"No virtual video source registered for '{typeName}'.");
                if (providers.Length > 1)
                    throw new InvalidOperationException($"Multiple plugins provide virtual video source '{typeName}': {string.Join(", ", providers.Select(p => p.PluginID))}. Specify the plugin ID.");
                plugin = providers[0];
            }
            var source = plugin.VirtualVideoSourceCreator(typeName);
            Logger.Log($"Created virtual video source '{typeName}' from plugin '{plugin.PluginID}'.");
            return source;
        }

        /// <summary>
        /// Create a registered virtual audio source. When <paramref name="pluginId"/> is omitted, the type name must be unique across loaded plugins.
        /// </summary>
        public static IVirtualAudioSource CreateVirtualAudioSource(string typeName, string? pluginId = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
            IPluginBase plugin;
            if (!string.IsNullOrWhiteSpace(pluginId))
            {
                plugin = LoadedPlugins.GetValueOrDefault(pluginId)
                    ?? throw new KeyNotFoundException($"Plugin '{pluginId}' was not found.");
            }
            else
            {
                var providers = LoadedPlugins.Values.Where(p => p.VirtualAudioSourceProvider.ContainsKey(typeName)).ToArray();
                if (providers.Length == 0) throw new NotSupportedException($"No virtual audio source registered for '{typeName}'.");
                if (providers.Length > 1)
                    throw new InvalidOperationException($"Multiple plugins provide virtual audio source '{typeName}': {string.Join(", ", providers.Select(p => p.PluginID))}. Specify the plugin ID.");
                plugin = providers[0];
            }
            var source = plugin.VirtualAudioSourceCreator(typeName);
            Logger.Log($"Created virtual audio source '{typeName}' from plugin '{plugin.PluginID}'.");
            return source;
        }

        /// <summary>
        /// Create a registered mask source, or open an external RPC / project external mask source path.
        /// When <paramref name="pluginId"/> is omitted, the type name must be unique across loaded plugins.
        /// </summary>
        public static IMaskSource CreateMaskSource(string typeName, string? pluginId = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
            IPluginBase plugin;
            if (!string.IsNullOrWhiteSpace(pluginId))
            {
                plugin = LoadedPlugins.GetValueOrDefault(pluginId)
                    ?? throw new KeyNotFoundException($"Plugin '{pluginId}' was not found.");
            }
            else
            {
                if (RemoteRpcMaskSource.IsPath(typeName)) return RemoteRpcMaskSource.Open(typeName);
                if (ProjectExternalMaskSource.IsPath(typeName)) return ProjectExternalMaskSource.Open(typeName);
                var providers = LoadedPlugins.Values.Where(p => p.MaskSourceProvider.ContainsKey(typeName)).ToArray();
                if (providers.Length == 0) throw new NotSupportedException($"No mask source registered for '{typeName}'.");
                if (providers.Length > 1)
                    throw new InvalidOperationException($"Multiple plugins provide mask source '{typeName}': {string.Join(", ", providers.Select(p => p.PluginID))}. Specify the plugin ID.");
                plugin = providers[0];
            }
            if (!plugin.MaskSourceProvider.TryGetValue(typeName, out var factory))
                throw new NotSupportedException($"Mask source '{typeName}' is not provided by plugin '{plugin.PluginID}'.");
            var source = factory() ?? throw new InvalidOperationException($"Mask source factory '{typeName}' returned null.");
            if (!string.Equals(source.TypeName, typeName, StringComparison.Ordinal))
                throw new InvalidOperationException($"Mask source factory '{typeName}' returned '{source.TypeName}'.");
            return source;
        }

        /// <summary>
        /// Lists all available mask sources from loaded plugins, external RPC clients, and project external source hosts.
        /// </summary>
        public static IEnumerable<IMaskSource> GetAvailableMaskSources() =>
            LoadedPlugins.Values.SelectMany(p => p.MaskSourceProvider)
                .Where(p => !RemoteRpcMaskSource.IsPath(p.Key) && !ProjectExternalMaskSource.IsPath(p.Key))
                .DistinctBy(p => p.Key, StringComparer.Ordinal)
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Value())
            .Concat(ExternalMaskSourceRegistry.List().Sources.Select(s => new RemoteRpcMaskSource(s)))
            .Concat(ProjectExternalSourceRuntime.Current.GetMaskSources().Select(s => new ProjectExternalMaskSource(s.ClientId, s)));

        public readonly record struct RegisteredTtsTimbre(
            string PluginId,
            string ProviderTypeName,
            ITtsSystemProvider.TtsSourceDescriptor Descriptor,
            Func<ITtsSource> Factory);

        /// <summary>
        /// Lists all available TTS timbres across all loaded plugins and their <see cref="ITtsSystemProvider"/> instances.
        /// </summary>
        public static IReadOnlyList<RegisteredTtsTimbre> GetAvailableTtsTimbres()
        {
            var result = new List<RegisteredTtsTimbre>();
            foreach (var plugin in LoadedPlugins.Values)
            {
                IReadOnlyDictionary<string, Func<ITtsSystemProvider>> providers;
                try { providers = plugin.TtsSystemProvider; }
                catch (Exception ex)
                {
                    Log(ex, $"Enumerate TTS system providers of plugin '{plugin.PluginID}'", nameof(PluginManager));
                    continue;
                }
                foreach (var (providerTypeName, createProvider) in providers)
                {
                    try
                    {
                        var provider = createProvider();
                        if (provider is null) continue;
                        provider.Initialize();
                        foreach (var (descriptor, createSource) in provider.Timbres)
                        {
                            if (string.IsNullOrWhiteSpace(descriptor.TimbreIdentifier) || createSource is null) continue;
                            result.Add(new RegisteredTtsTimbre(plugin.PluginID, providerTypeName, descriptor, createSource));
                        }
                    }
                    catch (Exception ex)
                    {
                        Log(ex, $"Enumerate TTS timbres from provider '{providerTypeName}' of plugin '{plugin.PluginID}'", nameof(PluginManager));
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Finds a registered TTS timbre matching the given identifier (and optional provider/plugin hints).
        /// </summary>
        public static RegisteredTtsTimbre? TryFindTtsTimbre(string? timbreIdentifier, string? providerTypeName = null, string? pluginId = null)
        {
            var timbres = GetAvailableTtsTimbres();
            if (timbres.Count == 0) return null;

            bool MatchesScope(RegisteredTtsTimbre item) =>
                (string.IsNullOrWhiteSpace(pluginId) || string.Equals(item.PluginId, pluginId, StringComparison.Ordinal))
                && (string.IsNullOrWhiteSpace(providerTypeName) || string.Equals(item.ProviderTypeName, providerTypeName, StringComparison.Ordinal));

            if (!string.IsNullOrWhiteSpace(timbreIdentifier))
            {
                var exactScoped = timbres.FirstOrDefault(t => MatchesScope(t)
                    && string.Equals(t.Descriptor.TimbreIdentifier, timbreIdentifier, StringComparison.Ordinal));
                if (exactScoped.Factory is not null) return exactScoped;

                var exact = timbres.FirstOrDefault(t =>
                    string.Equals(t.Descriptor.TimbreIdentifier, timbreIdentifier, StringComparison.Ordinal));
                if (exact.Factory is not null) return exact;

                var ignoreCase = timbres.FirstOrDefault(t =>
                    string.Equals(t.Descriptor.TimbreIdentifier, timbreIdentifier, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t.Descriptor.DisplayName, timbreIdentifier, StringComparison.OrdinalIgnoreCase)
                    || string.Equals($"{t.Descriptor.DisplayName} ({t.Descriptor.MainSupportedLanguage})", timbreIdentifier, StringComparison.OrdinalIgnoreCase));
                if (ignoreCase.Factory is not null) return ignoreCase;
            }
            else if (!string.IsNullOrWhiteSpace(providerTypeName))
            {
                var fallbackScoped = timbres.FirstOrDefault(MatchesScope);
                if (fallbackScoped.Factory is not null) return fallbackScoped;
            }

            return null;
        }

        /// <summary>
        /// Creates and initializes an <see cref="ITtsSource"/> for the specified timbre identifier.
        /// </summary>
        public static ITtsSource? TryCreateTtsSource(string? timbreIdentifier, string? providerTypeName = null, string? pluginId = null)
        {
            if (TryFindTtsTimbre(timbreIdentifier, providerTypeName, pluginId) is not { Factory: not null } entry)
                return null;
            var source = entry.Factory();
            source?.Initialize();
            return source;
        }

        public static IVideoWriter CreateVideoWriter(string codec)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(codec);
            codec = codec switch
            {
                "VideoWriter" => nameof(VideoWriterFP16),
                "VideoWriterHWAccel" => nameof(VideoWriterHWAccelFP16),
                "HDRVideoWriter" => nameof(HDRVideoWriterFP16),
                _ => codec,
            };
            var codecCandidates = GetVideoWriterCodecCandidates(codec);

            foreach (var plugin in LoadedPlugins.Values)
            {
                try
                {
                    foreach (var item in plugin.VideoWriterProvider)
                    {
                        var keyMatch = codecCandidates.FirstOrDefault(c => string.Equals(item.Key, c, StringComparison.OrdinalIgnoreCase));
                        if (keyMatch is not null)
                        {
                            var writer = item.Value(keyMatch);
                            TryAssignWriterCodec(writer, keyMatch);
                            return writer;
                        }
                    }
                }
                catch
                {
                    // Ignore and try next plugin
                }
            }

            // Fallback: probe each writer implementation by asking whether it supports the codec.
            // IMPORTANT: dispose non-selected instances to avoid leaking unmanaged resources.
            foreach (var candidateCodec in codecCandidates)
            {
                foreach (var plugin in LoadedPlugins.Values)
                {
                    foreach (var item in plugin.VideoWriterProvider)
                    {
                        IVideoWriter? instance = null;
                        var selected = false;
                        try
                        {
                            instance = item.Value(candidateCodec);
                            if (instance.SupportCodec(candidateCodec))
                            {
                                TryAssignWriterCodec(instance, candidateCodec);
                                selected = true;
                                return instance;
                            }
                        }
                        catch
                        {
                            // Ignore and try next plugin/writer
                        }
                        finally
                        {
                            if (!selected && instance is not null)
                            {
                                try { instance.Dispose(); } catch { }
                            }
                        }
                    }
                }
            }

            throw new NotSupportedException($"No suitable video writer found for the codec '{codec}'. Tried candidates: {string.Join(", ", codecCandidates)}.");
        }

        private static void TryAssignWriterCodec(IVideoWriter writer, string codecName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(writer.CodecName) || !writer.SupportCodec(writer.CodecName))
                {
                    writer.CodecName = codecName;
                }
            }
            catch
            {
                // Keep writer as-is when plugin doesn't expose codec assignment.
            }
        }

        private static List<string> GetVideoWriterCodecCandidates(string codec)
        {
            var requestedCodec = codec.Trim();
            var candidates = new List<string>();

            void AddCandidate(string name)
            {
                if (!string.IsNullOrWhiteSpace(name) && !candidates.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(name);
                }
            }

            AddCandidate(requestedCodec);

            switch (requestedCodec.ToLowerInvariant())
            {
                case "h264":
                case "avc":
                case "avc1":
                case "x264":
                case "libx264":
                    AddCandidate("libx264");
                    AddCandidate("h264_nvenc");
                    AddCandidate("h264_qsv");
                    AddCandidate("h264_amf");
                    AddCandidate("h264_videotoolbox");
                    AddCandidate("h264");
                    break;

                case "h265":
                case "hevc":
                case "h265/hevc":
                case "x265":
                case "libx265":
                    AddCandidate("libx265");
                    AddCandidate("hevc_nvenc");
                    AddCandidate("hevc_qsv");
                    AddCandidate("hevc_amf");
                    AddCandidate("hevc_videotoolbox");
                    AddCandidate("hevc");
                    break;

                case "av1":
                    AddCandidate("libaom-av1");
                    AddCandidate("svtav1");
                    AddCandidate("rav1e");
                    AddCandidate("av1_nvenc");
                    AddCandidate("av1_qsv");
                    AddCandidate("av1_amf");
                    AddCandidate("av1");
                    break;
            }

            try
            {
                var availableVideoEncoders = FFmpegHelper.CodecUtils
                    .GetCodecsByType(FFmpeg.AutoGen.AVMediaType.AVMEDIA_TYPE_VIDEO, true)
                    .Select(c => c.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var supportedCandidates = candidates
                    .Where(c => availableVideoEncoders.Contains(c))
                    .ToList();

                if (supportedCandidates.Count > 0)
                {
                    return supportedCandidates;
                }
            }
            catch
            {
                // Fallback to static candidate list when ffmpeg probing isn't available.
            }

            return candidates;
        }

        /// <summary>
        /// Remove all reserved <c>__Binding_</c> keys and all raw <see cref="Func{T}"/> / <see cref="Lazy{T}"/>
        /// dynamic values from the parameters.
        /// </summary>
        private static Dictionary<string, object> StripBindings(Dictionary<string, object> parameters)
        {
            if (parameters is null) return parameters;
            bool needsStrip = false;
            foreach (var kvp in parameters)
            {
                if (kvp.Key.StartsWith(DynamicParam.BindingPrefix, StringComparison.Ordinal) || DynamicParam.IsDynamicValue(kvp.Value))
                {
                    needsStrip = true;
                    break;
                }
            }
            if (!needsStrip) return parameters;

            var result = new Dictionary<string, object>(parameters.Count);
            foreach (var kvp in parameters)
            {
                if (kvp.Key.StartsWith(DynamicParam.BindingPrefix, StringComparison.Ordinal) || DynamicParam.IsDynamicValue(kvp.Value))
                    continue;
                result[kvp.Key] = kvp.Value;
            }
            return result;
        }
    }
}
