using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Plugin;
using System.Text.Json.Serialization;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Render.RenderAPIBase.Context;
using FFmpeg.AutoGen;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Render.ClipsAndTracks
{
    public class VideoClip : IRotatableClip
    {
        private static readonly int MaxDecoderPoolSize = 12;

        private static readonly Lock DecoderPoolRegistryLock = new();
        private static readonly Dictionary<string, VideoDecoderPool> DecoderPools = new(StringComparer.OrdinalIgnoreCase);

        private VideoDecoderPool? _decoderPool;
        private string? _decoderPoolKey;
        private long _nextRemoteReconnectAttempt;
        private ProjectExternalSourceHost? _externalSourceHost;
        private string? initializedFilePath;
        private string? initializedDecoder;
        internal string? ActiveFilePath => initializedFilePath ?? FilePath;
        private string ActiveDecoder => initializedDecoder ?? TargetDecoder;

        public required Guid Id { get; init; }
        public required string Name { get; init; }
        public uint LayerIndex { get; init; } = 0;
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public float FrameTime { get; init; }
        public float SecondPerFrameRatio { get => 1; init { } }

        public string? FilePath { get; set; }

        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Picture;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public Dictionary<string, object> ExtraData { get; set; }
        public bool ExtendToWholeDraft { get; set; }

        public bool NeedFilePath => true;

        [System.Text.Json.Serialization.JsonIgnore]
        public IVideoSource? Decoder { get; set; } = null;

        [JsonIgnore]
        public uint? SourceFrameCount => Decoder is { TotalFrames: >= 0 } decoder
            ? (uint)Math.Min(uint.MaxValue, decoder.TotalFrames) : null;

        internal bool HasCurrentDecoder => !RemoteRpcVideoSource.IsExternalPath(ActiveFilePath)
            || _decoderPoolKey == BuildDecoderPoolKey(ActiveFilePath!, ActiveDecoder);

        public ClipMode ClipType => ClipMode.VideoClip;
        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;
        public bool IsFrameIndependent => Decoder?.IsFrameIndependent == true;

        public string BindedSoundTrack { get; init; } = "";
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        private IReadOnlyDictionary<string, ClipArgumentFieldDescriptor>? argumentFields;
        private string? argumentFieldsSourcePath;

        [JsonIgnore]
        public IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields
        {
            get
            {
                string? path = FilePath;
                if (argumentFields is not null && string.Equals(argumentFieldsSourcePath, path, StringComparison.Ordinal))
                    return argumentFields;
                argumentFieldsSourcePath = path;
                return argumentFields = BuildArgumentFields(path);
            }
        }

        private static IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> BuildArgumentFields(string? path)
        {
            var fields = new Dictionary<string, ClipArgumentFieldDescriptor>(ClipArgumentHandler.SourceCropFields)
            {
                [nameof(FilePath)] = ClipArgumentHandler.Field(nameof(FilePath), c => c.FilePath ?? "",
                    (c, v) => c.FilePath = (string)v, EffectArgumentFieldType.String, "", "General_VideoCodec_Source") with { Evaluation = ClipArgumentEvaluation.Initialization },
                [nameof(TargetDecoder)] = ClipArgumentHandler.Field(nameof(TargetDecoder), c => ((VideoClip)c).TargetDecoder,
                    (c, v) => ((VideoClip)c).TargetDecoder = (string)v, EffectArgumentFieldType.String, "", "Effect_ClipArguments_TargetDecoder") with { Evaluation = ClipArgumentEvaluation.Initialization },
                [SoundTrackMetadata.VolumeKey] = SoundTrackMetadata.VolumeArgument,
                [nameof(HDRBrightnessOffset)] = ClipArgumentHandler.Field(nameof(HDRBrightnessOffset),
                    c => (float)((VideoClip)c).HDRBrightnessOffset, (c, v) => ((VideoClip)c).HDRBrightnessOffset = (float)v,
                    EffectArgumentFieldType.Numeric, localizedNameKey: "General_VideoCodec_HDRBrightnessOffset"),
            };
            if (ExternalSourceClipArguments.GetVideoSourceFields(path) is { Count: > 0 } source)
                foreach (var (id, descriptor) in ExternalSourceClipArguments.CreateFields(source))
                    fields[id] = descriptor;
            return fields;
        }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }
        public IMixture? MixtureInstance { get; set; }

        private string _targetDecoder = string.Empty;
        public string TargetDecoder
        {
            get => _targetDecoder;
            set => _targetDecoder = PluginManager.NormalizeVideoDecoderName(value);
        }
        public double HDRBrightnessOffset { get; set; } = 0;

        [JsonIgnore()]
        public string? DecoderName => Decoder?.TypeName;

        public ISourceReplacementEffect? AlternativeSource { get; set; }

        public IClip CopyForFrame()
        {
            var copy = (VideoClip)ClipArgumentHandler.Copy(this);
            copy.ExtraData = ExtraData is null ? new() : new(ExtraData);
            return copy;
        }

        public VideoClip()
        {
           EffectHelper.ResolveClipEffects(this);
        }

        public IPicture GetFrameRelativeToStartPointOfSource(uint targetFrame, int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB)
            => GetUnrotatedFrame(targetFrame, targetWidth, targetHeight, targetPPB);

        public IPicture GetUnrotatedFrame(uint targetFrame, int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB)
        {
            if (ClipArgumentBinding.IsFrameCopy(this) && (_decoderPool is null || !HasCurrentDecoder))
                return ClipArgumentBinding.GetOwner(this) is VideoClip owner
                    ? owner.GetUnrotatedFrame(targetFrame, targetWidth, targetHeight, targetPPB)
                    : ClipInitializationFailure.CreateFallbackFrame(targetWidth, targetHeight, targetPPB, ExtraData);
            var now = Environment.TickCount64;
            if (_decoderPool is not null && RemoteRpcVideoSource.IsExternalPath(ActiveFilePath)
                && _decoderPoolKey != BuildDecoderPoolKey(ActiveFilePath!, ActiveDecoder))
                ((IClip)this).ReInit(targetPPB);
            var retryAt = Volatile.Read(ref _nextRemoteReconnectAttempt);
            if (_decoderPool is null && RemoteRpcVideoSource.IsExternalPath(ActiveFilePath) && now >= retryAt
                && Interlocked.CompareExchange(ref _nextRemoteReconnectAttempt, now + 2000, retryAt) == retryAt)
            {
                ((IClip)this).ReInit(targetPPB);
                if (_decoderPool is not null) Volatile.Write(ref _nextRemoteReconnectAttempt, 0);
            }
            if (_decoderPool is null)
            {
                if (!IsVirtualSourcePath(ActiveFilePath) && !File.Exists(ActiveFilePath))
                {
                    ClipInitializationFailure.Mark(this, "SourceNotFound", new FileNotFoundException($"VideoClip {Name}'s source is not available: {ActiveFilePath}.", ActiveFilePath));
                    return ClipInitializationFailure.CreateFallbackFrame(targetWidth, targetHeight, targetPPB, ExtraData);
                }
                else
                {
                    if (!ClipInitializationFailure.HasDeferredFailures(ExtraData))
                        ClipInitializationFailure.Mark(this, "SourceReading", new InvalidOperationException($"VideoClip {Name}'s decoder is not initialized, maybe because the video file is corrupted or the decoder is not available."));
                    return ClipInitializationFailure.CreateFallbackFrame(targetWidth, targetHeight, targetPPB, ExtraData);
                }
            }

            try
            {
                using var decoderLease = _decoderPool.Rent(targetFrame);
                var decoder = decoderLease.Decoder;
                if (decoder is RemoteRpcVideoSource argumented)
                    argumented.SourceArguments = ExternalSourceClipArguments.ReadArguments(this);
                targetFrame = ClampFrameToDecoderRange(decoder, targetFrame);
                var (sourceX, sourceY, sourceWidth, sourceHeight) = GetSourceRegion(decoder.Width, decoder.Height);
                IPicture result;
                if (decoder is IHDRVideoSource { HasHdrContent: true } h)
                {
                    result = h.GetHDRFrame(targetFrame, sourceX, sourceY, sourceWidth, sourceHeight,
                            targetWidth, targetHeight, hasAlpha: true)
                        .SetBrightnessOffset((Half)HDRBrightnessOffset)
                        .ToBitPerPixel(targetPPB);
                }
                else
                {
                    result = decoder.GetFrame(targetFrame, sourceX, sourceY, sourceWidth, sourceHeight,
                        targetWidth, targetHeight);
                    EffectPictureProcessing.RequireFP16(result, $"Video source {decoder.TypeName}, clip {Name}/{Id}");
                    if (result is HDRPictureFP16 hdr) hdr.SetBrightnessOffset((Half)HDRBrightnessOffset);
                    if (targetPPB != IPicture.PicturePixelMode.Float16Picture) result = result.ToBitPerPixel(targetPPB);
                }

                // Only publish the position after a successful decode. Decoder.Index is a request
                // counter, not a source-frame position, and must never be used for pool routing.
                decoderLease.MarkPosition(targetFrame);
                if (decoder is RemoteRpcVideoSource) ClipInitializationFailure.Clear(this);
                return result;
            }
            catch (Exception ex) when (RemoteRpcVideoSource.IsExternalPath(ActiveFilePath))
            {
                ClipInitializationFailure.Mark(this, "SourceReading", ex);
                Log(ex, $"Read external RPC video source for clip {Name}", this);
                return ClipInitializationFailure.CreateFallbackFrame(targetWidth, targetHeight, targetPPB, ExtraData);
            }
        }

        internal (int X, int Y, int Width, int Height) GetSourceRegion(int width, int height)
        {
            int x = Math.Clamp(StartingX, 0, Math.Max(0, width - 1));
            int y = Math.Clamp(StartingY, 0, Math.Max(0, height - 1));
            width = Math.Max(1, width - x);
            height = Math.Max(1, height - y);
            if (SoundTrackMetadata.ReadBool(ExtraData, "__Internal_DirectCropEnabled__"))
            {
                if (EffectParamConvert.TryConvertToInt(ExtraData.GetValueOrDefault("__Internal_DirectCropWidth__"), out int w) && w > 0)
                    width = Math.Min(width, w);
                if (EffectParamConvert.TryConvertToInt(ExtraData.GetValueOrDefault("__Internal_DirectCropHeight__"), out int h) && h > 0)
                    height = Math.Min(height, h);
            }
            return (x, y, width, height);
        }

        private uint ClampFrameToDecoderRange(IVideoSource? decoder, uint targetFrame)
        {
            if (decoder is null)
            {
                return targetFrame;
            }

            long totalFrames = decoder.TotalFrames;
            if (totalFrames <= 0)
            {
                return targetFrame;
            }

            uint maxFrame = (uint)Math.Max(0, totalFrames - 1);
            return targetFrame > maxFrame ? maxFrame : targetFrame;
        }

        void IClip.ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ClipInitializationFailure.Clear(this);
            initializedFilePath = null;
            initializedDecoder = null;
            try
            {
                EffectHelper.ResolveClipEffects(this);
                var arguments = ClipArgumentBinding.GetInitializationArguments(this);
                initializedFilePath = arguments[nameof(FilePath)].ToString();
                initializedDecoder = PluginManager.NormalizeVideoDecoderName(arguments[nameof(TargetDecoder)].ToString());
            }
            catch (Exception ex)
            {
                ClipInitializationFailure.Mark(this, "ResolveEffect", ex);
            }

            string file = ActiveFilePath ?? "";
            if (string.IsNullOrWhiteSpace(file) || !IsVirtualSourcePath(file) && !File.Exists(file))
            {
                ReleaseDecoderPool();
                ClipInitializationFailure.Mark(this, "SourceNotFound", new FileNotFoundException($"VideoClip {Name}'s source is not available: {file}.", file));
                return;
            }
            if (ProjectExternalVideoSource.IsPath(file)) _externalSourceHost ??= ProjectExternalSourceRuntime.Current;
            string decoder = ActiveDecoder;
            try
            {
                var poolKey = BuildDecoderPoolKey(file, decoder);
                if (_decoderPool is not null && string.Equals(_decoderPoolKey, poolKey, StringComparison.OrdinalIgnoreCase) && !_decoderPool.Disposed)
                {
                    Decoder = _decoderPool.RepresentativeDecoder;
                    ClipInitializationFailure.ClearRecovered(this, "SourceReading", "SourceNotFound", "SourceNotMatch", "ExternalSourceUnavailable");
                    return;
                }

                ReleaseDecoderPool();

                var pool = AcquireDecoderPool(poolKey, () => CreateDecoderInstance(file, decoder));
                _decoderPoolKey = poolKey;
                _decoderPool = pool;
                Decoder = pool.RepresentativeDecoder;
                ClipInitializationFailure.ClearRecovered(this, "SourceReading", "SourceNotFound", "SourceNotMatch", "ExternalSourceUnavailable");
            }
            catch (Exception ex)
            {
                ClipInitializationFailure.Mark(this, "SourceReading", ex);
            }

        }

        private static bool IsVirtualSourcePath(string? path) => path?.StartsWith('#') == true;


        void IDisposable.Dispose()
        {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this);
            ReleaseDecoderPool();
        }

        private IVideoSource CreateDecoderInstance(string file, string decoder)
        {
            try
            {
                if (ProjectExternalVideoSource.IsPath(file))
                    return ProjectExternalVideoSource.Open(file, _externalSourceHost ?? ProjectExternalSourceRuntime.Current);
                if (FilePayloadReference.IsPath(file))
                    return PluginManager.CreateVideoSource(file);

                if (!string.IsNullOrWhiteSpace(decoder) && decoder != "auto")
                {
                    var supportedPlugin = PluginManager.LoadedPlugins.Values.FirstOrDefault(p => p.VideoSourceProvider.ContainsKey(decoder))
                        ?? throw new NotSupportedException($"The specified video decoder '{decoder}' was not found for the file '{file}'.");
                    return supportedPlugin.VideoSourceProvider[decoder].CreateNew(file);
                }

                return PluginManager.CreateVideoSource(file);
            }
            catch (Exception ex)
            {
                ClipInitializationFailure.Mark(this, "SourceReading", ex);
                throw;
            }
        }

        private void ReleaseDecoderPool()
        {
            var pool = _decoderPool;
            var poolKey = _decoderPoolKey;
            _decoderPool = null;
            _decoderPoolKey = null;
            Decoder = null;

            if (pool is null || string.IsNullOrWhiteSpace(poolKey))
            {
                return;
            }

            ReleaseDecoderPool(poolKey, pool);
        }

        internal static void ReleaseDecoderPool(string poolKey, VideoDecoderPool pool)
        {
            lock (DecoderPoolRegistryLock)
            {
                if (!DecoderPools.TryGetValue(poolKey, out var existing) || !ReferenceEquals(existing, pool))
                {
                    return;
                }

                if (existing.ReleaseOwner())
                {
                    DecoderPools.Remove(poolKey);
                }
            }
        }

        internal static VideoDecoderPool AcquireDecoderPool(string poolKey, Func<IVideoSource> decoderFactory)
        {
            lock (DecoderPoolRegistryLock)
            {
                if (!DecoderPools.TryGetValue(poolKey, out var pool))
                {
                    pool = new VideoDecoderPool(poolKey, decoderFactory);
                    DecoderPools[poolKey] = pool;
                }

                pool.AddOwner();
                return pool;
            }
        }

        private string BuildDecoderPoolKey(string filePath, string targetDecoder)
        {
            var normalizedPath = IsVirtualSourcePath(filePath) ? filePath : Path.GetFullPath(filePath);
            var normalizedDecoder = string.IsNullOrWhiteSpace(targetDecoder) ? "auto" : targetDecoder.Trim();
            return $"{normalizedPath}::{normalizedDecoder}{(ProjectExternalVideoSource.IsPath(filePath) ? "::" + (_externalSourceHost ?? ProjectExternalSourceRuntime.Current).CacheToken
                : RemoteRpcVideoSource.IsPath(filePath) ? "::" + ExternalVideoSourceRegistry.CacheToken : string.Empty)}";
        }

        internal sealed class VideoDecoderPool : IDisposable
        {
            private readonly string _poolKey;
            private readonly Func<IVideoSource> _decoderFactory;
            private readonly List<PooledDecoderEntry> _decoders = [];
            private readonly object _sync = new();
            private int _ownerCount;
            private bool _disposed;

            public VideoDecoderPool(string poolKey, Func<IVideoSource> decoderFactory)
            {
                _poolKey = poolKey;
                _decoderFactory = decoderFactory;

                var representative = CreateDecoder();
                _decoders.Add(new PooledDecoderEntry(representative));
                LogDiagnostic($"[DecoderPool] Created '{_poolKey}', limit={MaxDecoderPoolSize}.");
            }

            public IVideoSource RepresentativeDecoder
            {
                get
                {
                    lock (_sync)
                    {
                        return _decoders[0].Decoder;
                    }
                }
            }

            public bool Disposed
            {
                get
                {
                    lock (_sync)
                    {
                        return _disposed;
                    }
                }
            }

            public void AddOwner()
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        throw new ObjectDisposedException(nameof(VideoDecoderPool), $"Decoder pool '{_poolKey}' is already disposed.");
                    }

                    _ownerCount++;
                }
            }

            public bool ReleaseOwner()
            {
                lock (_sync)
                {
                    if (_ownerCount > 0)
                    {
                        _ownerCount--;
                    }

                    if (_ownerCount > 0)
                    {
                        return false;
                    }

                    _disposed = true;
                    Monitor.PulseAll(_sync);
                    foreach (var entry in _decoders)
                    {
                        if (!entry.InUse)
                        {
                            entry.Dispose();
                        }
                    }

                    return true;
                }
            }

            public DecoderLease Rent(uint targetFrame)
            {
                var token = ValueProviderFrameContext.CancellationToken;
                lock (_sync)
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_disposed)
                            throw new ObjectDisposedException(nameof(VideoDecoderPool), $"Decoder pool '{_poolKey}' is already disposed.");
                        _decoders.RemoveAll(e => !e.InUse && e.Decoder.Disposed);
                        var entry = GetBestFreeEntry(targetFrame);
                        if (entry is null && _decoders.Count < MaxDecoderPoolSize)
                        {
                            entry = new PooledDecoderEntry(CreateDecoder());
                            _decoders.Add(entry);
                        }
                        if (entry is not null)
                        {
                            entry.InUse = true;
                            entry.OwnerThread = Environment.CurrentManagedThreadId;
                            return new DecoderLease(this, entry);
                        }
                        if (_decoders.Any(e => e.InUse && e.OwnerThread == Environment.CurrentManagedThreadId))
                            throw new InvalidOperationException($"Recursive decoding exhausted the decoder pool '{_poolKey}'.");
                        Monitor.Wait(_sync, 50);
                    }
                }
            }

            private PooledDecoderEntry? GetBestFreeEntry(uint targetFrame)
            {
                PooledDecoderEntry? bestEntry = null;
                PooledDecoderEntry? unpositionedEntry = null;
                long bestDistance = long.MaxValue;

                foreach (var entry in _decoders)
                {
                    if (entry.InUse || entry.Decoder.Disposed)
                    {
                        continue;
                    }

                    if (!entry.HasSuccessfulPosition)
                    {
                        unpositionedEntry ??= entry;
                        continue;
                    }

                    long distance = (long)targetFrame - entry.LastSuccessfulFrame;
                    if (distance < 0) distance = (1L << 32) - distance;
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        bestEntry = entry;
                    }
                }

                return bestDistance >= (1L << 32) ? unpositionedEntry ?? bestEntry : bestEntry ?? unpositionedEntry;
            }

            private IVideoSource CreateDecoder()
            {
                var decoder = _decoderFactory();
                decoder.EnableLock = true;
                return decoder;
            }

            internal void Return(PooledDecoderEntry entry)
            {
                lock (_sync)
                {
                    entry.InUse = false;
                    entry.OwnerThread = 0;
                    Monitor.PulseAll(_sync);
                    if (_disposed)
                    {
                        entry.Dispose();
                        return;
                    }
                }
            }

            internal void MarkPosition(PooledDecoderEntry entry, uint frameIndex)
            {
                lock (_sync)
                {
                    if (_disposed || !entry.InUse)
                        return;

                    entry.LastSuccessfulFrame = frameIndex;
                    entry.HasSuccessfulPosition = true;
                }
            }

            public void Dispose()
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                    Monitor.PulseAll(_sync);
                    foreach (var entry in _decoders)
                    {
                        if (!entry.InUse)
                        {
                            entry.Dispose();
                        }
                    }
                }
            }

            internal sealed class PooledDecoderEntry
            {
                public PooledDecoderEntry(IVideoSource decoder)
                {
                    Decoder = decoder;
                }

                public IVideoSource Decoder { get; }
                public bool InUse { get; set; }
                public int OwnerThread { get; set; }
                public uint LastSuccessfulFrame { get; set; }
                public bool HasSuccessfulPosition { get; set; }

                public void Dispose()
                {
                    Decoder.Dispose();
                }
            }

            internal sealed class DecoderLease : IDisposable
            {
                private readonly VideoDecoderPool _pool;
                private readonly PooledDecoderEntry _entry;
                private bool _disposed;

                internal DecoderLease(VideoDecoderPool pool, PooledDecoderEntry entry)
                {
                    _pool = pool;
                    _entry = entry;
                    Decoder = entry.Decoder;
                }

                public IVideoSource Decoder { get; }

                public void MarkPosition(uint frameIndex)
                {
                    _pool.MarkPosition(_entry, frameIndex);
                }

                public void Dispose()
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;

                    _pool.Return(_entry);
                }
            }
        }
    }


    /// <summary>
    /// A video clip that uses an <see cref="IVirtualVideoSource"/> to generate frames procedurally,
    /// such as from a shader, mathematical function, or any other procedural source.
    /// Unlike <see cref="VideoClip"/>, this clip does not require a file on disk —
    /// frames are generated on-the-fly by the <see cref="VirtualSource"/>.
    /// </summary>
    public class VirtualSourceVideoClip : IRotatableClip
    {
        public required Guid Id { get; init; }
        public required string Name { get; init; }
        public uint LayerIndex { get; init; } = 0;
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public float FrameTime { get; init; }
        public float SecondPerFrameRatio { get => 1; init { } }

        [JsonIgnore]
        public string? FilePath { get; set; }

        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Picture;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public Dictionary<string, object> ExtraData { get; set; } = new();
        public bool ExtendToWholeDraft { get; set; }
        [JsonIgnore]
        public bool NeedFilePath => false;

        /// <summary>Key used to store <see cref="BoundResource"/> in <see cref="ExtraData"/>.</summary>
        public const string BoundResourceKey = nameof(BoundResource);

        /// <summary>Plugin that provides <see cref="VirtualSourceType"/>. Empty searches all loaded plugins.</summary>
        public string VirtualSourcePlugin { get; set; } = "";

        /// <summary>The registered type name of the virtual video source.</summary>
        public string VirtualSourceType { get; set; } = "";

        /// <summary>Optional resource library binding for <see cref="IResourceBoundVirtualSource"/> implementations.</summary>
        public ProjectResourceBinding? BoundResource { get; set; }

        private IVirtualVideoSource? virtualSource;

        [JsonIgnore]
        public IVirtualVideoSource? VirtualSource
        {
            get => virtualSource;
            set
            {
                virtualSource = value;
                if (value is null) return;
                if (string.IsNullOrWhiteSpace(VirtualSourceType)) VirtualSourceType = value.TypeName;
                if (string.IsNullOrWhiteSpace(VirtualSourcePlugin)) VirtualSourcePlugin = value.FromPlugin;
                if (value is IResourceBoundVirtualSource resourceSource && BoundResource is null && resourceSource.BoundResource is not null)
                    BoundResource = resourceSource.BoundResource;
            }
        }

        [JsonIgnore]
        public uint? SourceFrameCount => Duration;

        public ClipMode ClipType => ClipMode.VideoClip;
        public string TypeName => "VirtualSourceVideoClip";
        public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public bool IsFrameIndependent => VirtualSource?.IsFrameIndependent == true;

        public string BindedSoundTrack { get; init; } = "";
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }
        public IMixture? MixtureInstance { get; set; }
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        /// <summary>
        /// The native width of the virtual source's generated frames.
        /// Used when <see cref="IVirtualVideoSource.Init"/> is called during <see cref="IClip.ReInit"/>.
        /// If 0 or negative, falls back to <see cref="TargetWidth"/>, then to 1920.
        /// </summary>
        public int VirtualWidth { get; set; }

        /// <summary>
        /// The native height of the virtual source's generated frames.
        /// Used when <see cref="IVirtualVideoSource.Init"/> is called during <see cref="IClip.ReInit"/>.
        /// If 0 or negative, falls back to <see cref="TargetHeight"/>, then to 1080.
        /// </summary>
        public int VirtualHeight { get; set; }

        /// <summary>
        /// The native frame rate of the virtual source, in frames per second.
        /// Used when <see cref="IVirtualVideoSource.Init"/> is called during <see cref="IClip.ReInit"/>.
        /// If 0 or negative, inferred from <see cref="FrameTime"/>, then defaults to 30.
        /// </summary>
        public float VirtualFps { get; set; }

        private const string SourcePrefix = "Source.";
        private IReadOnlyDictionary<string, object> sourceArguments = new Dictionary<string, object>();

        [JsonIgnore]
        public IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields
        {
            get
            {
                var fields = new Dictionary<string, ClipArgumentFieldDescriptor>(ClipArgumentHandler.DefaultFields)
                {
                    [nameof(VirtualWidth)] = ClipArgumentHandler.Field(nameof(VirtualWidth),
                        c => ((VirtualSourceVideoClip)c).VirtualWidth, (c, v) => ((VirtualSourceVideoClip)c).VirtualWidth = (int)v)
                        with { Evaluation = ClipArgumentEvaluation.Initialization },
                    [nameof(VirtualHeight)] = ClipArgumentHandler.Field(nameof(VirtualHeight),
                        c => ((VirtualSourceVideoClip)c).VirtualHeight, (c, v) => ((VirtualSourceVideoClip)c).VirtualHeight = (int)v)
                        with { Evaluation = ClipArgumentEvaluation.Initialization },
                    [nameof(VirtualFps)] = ClipArgumentHandler.Field(nameof(VirtualFps),
                        c => ((VirtualSourceVideoClip)c).VirtualFps, (c, v) => ((VirtualSourceVideoClip)c).VirtualFps = (float)v,
                        EffectArgumentFieldType.Numeric) with { Evaluation = ClipArgumentEvaluation.Initialization },
                };
                if (VirtualSource is not null)
                    foreach (var (id, descriptor) in VirtualSource.ArgumentFields)
                        fields[SourcePrefix + id] = descriptor with { Id = SourcePrefix + id };
                return fields;
            }
        }

        public IClip HandleArguments(IReadOnlyDictionary<string, object> arguments)
        {
            var copy = (VirtualSourceVideoClip)ClipArgumentHandler.Handle(this,
                arguments.Where(p => !p.Key.StartsWith(SourcePrefix, StringComparison.Ordinal)).ToDictionary());
            var values = new Dictionary<string, object>(sourceArguments);
            foreach (var (key, value) in arguments.Where(p => p.Key.StartsWith(SourcePrefix, StringComparison.Ordinal)))
                values[key[SourcePrefix.Length..]] = value;
            copy.sourceArguments = values;
            return copy;
        }

        public VirtualSourceVideoClip()
        {
            (EffectsInstances, SpeedVarianceProviderInstance, MixtureInstance, AlternativeSource)
                = EffectHelper.GetEffectsInstancesSpeedVarianceAndMixture(Effects);
        }

        /// <summary>
        /// Generate a frame from the virtual source at the given source-relative index,
        /// then resize and convert to the target format.
        /// </summary>
        public IPicture GetFrameRelativeToStartPointOfSource(
            uint targetFrame,
            int targetWidth,
            int targetHeight,
            IPicture.PicturePixelMode targetPPB)
            => GetUnrotatedFrame(targetFrame, targetWidth, targetHeight, targetPPB);

        public IPicture GetUnrotatedFrame(uint targetFrame, int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB)
        {
            var source = EnsureVirtualSource();

            // Clamp to valid range — virtual sources are finite (bounded by Duration)
            if (Duration > 0 && targetFrame >= Duration)
            {
                targetFrame = Duration - 1;
            }

            return source
                .Generate(targetFrame, hasAlpha: true, sourceArguments)
                .Resize(targetWidth, targetHeight, true)
                .ToBitPerPixel(targetPPB);
        }

        private IVirtualVideoSource EnsureVirtualSource()
        {
            if (VirtualSource is not null) return VirtualSource;
            if (string.IsNullOrWhiteSpace(VirtualSourceType))
            {
                throw new InvalidOperationException(
                    $"Virtual source type is not set for clip '{Name}' ({Id}). Assign VirtualSource or set VirtualSourceType before use.");
            }
            return VirtualSource = PluginManager.CreateVirtualVideoSource(VirtualSourceType, VirtualSourcePlugin);
        }

        private ProjectResourceBinding? ResolveBoundResource()
        {
            if (BoundResource is { IsValid: true } direct) return direct;
            if (ExtraData is not null && ExtraData.TryGetValue(BoundResourceKey, out var raw)
                && ProjectResourceBinding.TryParse(raw, out var parsed))
                return parsed;
            return null;
        }

        /// <summary>
        /// Initialize (or re-initialize) the virtual source with the clip's native resolution,
        /// frame rate, duration, and target pixel format.
        /// </summary>
        void IClip.ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ClipInitializationFailure.Clear(this);
            var source = EnsureVirtualSource();
            if (source is IResourceBoundVirtualSource resourceSource)
                ProjectResourceSourceRuntime.ApplyBinding(resourceSource, ResolveBoundResource());

            EffectHelper.ResolveClipEffects(this);
            var arguments = ClipArgumentBinding.GetInitializationArguments(this);
            int initWidth = Convert.ToInt32(arguments[nameof(VirtualWidth)]);
            int initHeight = Convert.ToInt32(arguments[nameof(VirtualHeight)]);
            if (initWidth <= 0) initWidth = TargetWidth;
            if (initHeight <= 0) initHeight = TargetHeight;

            // Guard against degenerate or unset dimensions
            if (initWidth <= 0) initWidth = IRenderContext.Current?.TargetWidth ?? 1920;
            if (initHeight <= 0) initHeight = IRenderContext.Current?.TargetHeight ?? 1080;

            // Resolve frame rate
            float configuredFps = Convert.ToSingle(arguments[nameof(VirtualFps)]);
            int fps = (int)(configuredFps > 0
                ? (int)Math.Ceiling(configuredFps)
                : (FrameTime > 0 ? (int)Math.Ceiling(1f / FrameTime) : (1 / (IRenderContext.Current?.TargetSecondPerFrame ?? 30))));

            // Duration must be at least 1 frame for a valid virtual source
            uint duration = Duration > 0 ? Duration : 1;

            var initialization = arguments.Where(p => p.Key.StartsWith(SourcePrefix, StringComparison.Ordinal))
                .ToDictionary(p => p.Key[SourcePrefix.Length..], p => p.Value);
            sourceArguments = ArgumentFields.Where(p => p.Key.StartsWith(SourcePrefix, StringComparison.Ordinal)
                    && p.Value.Evaluation != ClipArgumentEvaluation.Initialization)
                .ToDictionary(p => p.Key[SourcePrefix.Length..], p => p.Value.ReadValue(this));
            source.Init(initWidth, initHeight, fps, duration, targetPPB, initialization);
        }

        void IDisposable.Dispose()
        {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this);
            VirtualSource?.Dispose();
        }
    }
}
