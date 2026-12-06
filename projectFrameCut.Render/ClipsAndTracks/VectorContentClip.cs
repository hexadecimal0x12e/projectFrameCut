using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent.Components;
using projectFrameCut.Render.VectorContent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.ClipsAndTracks
{
    public class VectorCanvasClip : IVectorContentClip
    {
        [JsonIgnore]
        public bool ProcessesVectorPictureEffects => true;

        // ── IClip required properties ──────────────────────

        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;

        public virtual ClipMode ClipType => ClipMode.VectorCanvasClip;

        public required Guid Id { get; init; }
        public required string Name { get; init; }
        public string BindedSoundTrack { get; init; } = "";
        public uint LayerIndex { get; init; }
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        public float FrameTime { get; init; }

        [JsonIgnore]
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }

        [JsonIgnore]
        public IMixture? MixtureInstance { get; set; }

        public bool ExtendToWholeDraft { get; set; }

        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }

        [JsonIgnore]
        public IEffect[]? EffectsInstances { get; set; }
        [JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Vector;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }

        public string? FilePath { get; set; }
        public virtual bool NeedFilePath => false;

        public Dictionary<string, object> ExtraData { get; set; } = new();

        public AntiAliasMode? ClipAntiAliasMode { get; set; }

        // ── Vector-specific state ──────────────────────────

        /// <summary>
        /// The vector components that make up the canvas.
        /// </summary>
        [JsonIgnore]
        public List<IVectorComponent> Components { get; set; } = new();

        public ISourceReplacementEffect? AlternativeSource { get; set; }

        private const string ComponentPrefix = "Component.";
        private static readonly EffectPortTypeContract PointsContract = new("projectFrameCut.Vector.Points", "Points");

        private static object ReadComponentArgument(IVectorComponent component, EffectArgumentFieldDescriptor field)
        {
            object value = component.Parameters.GetValueOrDefault(field.Id) ?? field.DefaultValue;
            return field.TypeContract == PointsContract ? PointsContract.CreateValue(value) : value;
        }

        private static object WriteComponentArgument(EffectArgumentFieldDescriptor field, object value)
        {
            var result = EffectFieldTypes.ConvertInput(field.FieldType, value) ?? value;
            if (field.TypeContract != PointsContract) return result;
            if (result is CustomEffectPortValue data && data.ContractId == PointsContract.Id && data.Data.ValueKind == JsonValueKind.Array)
                return data.Data;
            throw new ArgumentException($"Invalid vector argument '{field.Id}'.");
        }

        private List<IVectorComponent> GetParameterComponents() => Components.Count > 0 ? Components : DeserializeComponents();

        private static IEnumerable<IVectorComponent> EnumerateComponents(IEnumerable<IVectorComponent> components)
        {
            foreach (var component in components)
            {
                yield return component;
                if (component is ComponentGroup group)
                    foreach (var child in EnumerateComponents(group.Children)) yield return child;
            }
        }

        private static IEnumerable<EffectArgumentFieldDescriptor> GetComponentFields(IVectorComponent component)
        {
            if (component is not (BaseShapeComponent or TextComponent or ComponentGroup)) return component.ParameterFields.Values;
            return component.Parameters.Where(p => p.Key is not ("Children" or "IsSVG" or "IsImportedGroup" or "SourceFile")
                && !p.Key.StartsWith("TextStyleProvider_", StringComparison.Ordinal))
                .Select(p => new EffectArgumentFieldDescriptor
                {
                    Id = p.Key,
                    FieldType = EffectParamConvert.Normalize(p.Value) switch
                    {
                        bool => EffectArgumentFieldType.Boolean,
                        string => EffectArgumentFieldType.String,
                        int or long => p.Key is "LayerIndex" or "TextAlignment"
                            ? EffectArgumentFieldType.Integer : EffectArgumentFieldType.Numeric,
                        float or double or decimal or uint or ulong => EffectArgumentFieldType.Numeric,
                        _ => EffectArgumentFieldType.Unknown,
                    },
                }).Where(f => f.FieldType != EffectArgumentFieldType.Unknown)
                .Concat(component is BaseShapeComponent && component.Parameters.ContainsKey("Points")
                    ? [new EffectArgumentFieldDescriptor { Id = "Points", FieldType = EffectArgumentFieldType.CustomType, TypeContract = PointsContract }]
                    : Array.Empty<EffectArgumentFieldDescriptor>());
        }

        [JsonIgnore]
        public virtual IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields
        {
            get
            {
                var fields = new Dictionary<string, ClipArgumentFieldDescriptor>(ClipArgumentHandler.DefaultFields);
                foreach (var component in EnumerateComponents(GetParameterComponents()))
                    foreach (var descriptor in GetComponentFields(component))
                    {
                        string key = $"{ComponentPrefix}{component.Id:D}.{descriptor.Id}";
                        fields.TryAdd(key, new ClipArgumentFieldDescriptor
                        {
                            Id = key, FieldType = descriptor.FieldType, TypeContract = descriptor.TypeContract,
                            DefaultValue = descriptor.DefaultValue, MinValue = descriptor.MinValue, MaxValue = descriptor.MaxValue,
                            PresetOptions = descriptor.PresetOptions, Remarks = descriptor.Remarks,
                            ReadValue = _ => ReadComponentArgument(component, descriptor),
                            WriteValue = (c, value) =>
                            {
                                var clip = (VectorCanvasClip)c;
                                if (clip.Components.Count == 0) clip.Components = clip.DeserializeComponents();
                                var target = EnumerateComponents(clip.Components).First(x => x.Id == component.Id);
                                target.Parameters[descriptor.Id] = WriteComponentArgument(descriptor, value);
                                clip.SerializeComponents(clip.Components);
                            },
                        });
                    }
                return fields;
            }
        }

        public virtual IClip CopyForFrame() => ClipArgumentHandler.Copy(this);

        public virtual IClip HandleArguments(IReadOnlyDictionary<string, object> arguments)
        {
            var copy = (VectorCanvasClip)ClipArgumentHandler.Handle(this,
                arguments.Where(p => !p.Key.StartsWith(ComponentPrefix, StringComparison.Ordinal)).ToDictionary());
            if (arguments.Keys.Any(key => key.StartsWith(ComponentPrefix, StringComparison.Ordinal)))
            {
                copy.Components = GetParameterComponents().Select(VectorComponentSerializer.Clone).ToList();
                foreach (var component in EnumerateComponents(copy.Components))
                    foreach (var field in GetComponentFields(component))
                        if (arguments.TryGetValue($"{ComponentPrefix}{component.Id:D}.{field.Id}", out var value))
                            component.Parameters[field.Id] = WriteComponentArgument(field, value);
            }
            return copy;
        }

        public virtual VectorPicture GetVectorPictureRelativeToStartPointOfSource(
            uint frameIndex, int requiredWidth, int requiredHeight)
        {
            var picture = BuildVectorPicture(frameIndex);
            int width = Math.Max(1, TargetWidth > 0 ? TargetWidth : requiredWidth);
            int height = Math.Max(1, TargetHeight > 0 ? TargetHeight : requiredHeight);
            // Resolve component coordinates in the clip's own canvas before output scaling.
            return VectorPictureEffectProcessing.Process(this, new VectorPicture
            {
                Elements = picture.Elements.Select(e => (VectorCanvasElement)new VectorContent.VectorViewportElement(
                    e, width, height, 0, 0, width, height)).ToList()
            }, frameIndex, CalculateProgress(frameIndex), requiredWidth, requiredHeight);
        }

        private VectorPicture BuildVectorPicture(uint frameIndex)
        {
            float progress = CalculateProgress(frameIndex);
            var result = new VectorPicture();
            foreach (var component in Components)
            {
                result.Elements.AddRange(VectorContent.VectorComponentProcessing.Compute(component,
                    (EffectsInstances ?? []).Where(e => e.Enabled).OrderBy(e => e.Index).OfType<IVectorComponentEffect>(),
                    frameIndex, progress));
            }
            EffectStagePlan?.Complete(this, EffectStage.VectorContent,
                VectorPictureEffectProcessing.GetTargetFrame(this, frameIndex));
            return result;
        }

        // ── IClip frame methods ────────────────────────────

        public virtual IPicture GetFrameRelativeToStartPointOfSource(
            uint frameIndex, int requiredWidth, int requiredHeight,
            IPicture.PicturePixelMode targetPPB)
        {
            requiredWidth = Math.Max(1, requiredWidth);
            requiredHeight = Math.Max(1, requiredHeight);
            var vectorPicture = GetVectorPictureRelativeToStartPointOfSource(
                frameIndex, requiredWidth, requiredHeight);

            int sourceWidth = TargetWidth > 0 ? TargetWidth : requiredWidth;
            int sourceHeight = TargetHeight > 0 ? TargetHeight : requiredHeight;
            if (this is VectorComponentClip componentClip)
            {
                var viewport = componentClip.ReadViewport();
                sourceWidth = viewport[2];
                sourceHeight = viewport[3];
            }
            vectorPicture = VectorPictureRasterization.ScaleStrokes(vectorPicture,
                Math.Min((float)requiredWidth / sourceWidth, (float)requiredHeight / sourceHeight));

            var aa = ClipAntiAliasMode ?? IVectorContentClip.GlobalDefaultAntiAliasMode;
            var rasterizer = IVectorContentClip.GlobalDefaultRasterizer;

            IPicture raster = rasterizer.Convert(
                vectorPicture,
                requiredWidth,
                requiredHeight,
                transparentBackground: true,
                aaMode: aa);

            if (raster.BitPerPixel == targetPPB) return raster;
            try { return raster.ToBitPerPixel(targetPPB); }
            finally { raster.Dispose(); }
        }

        // ── Lifecycle ──────────────────────────────────────

        public virtual void ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ClipInitializationFailure.Clear(this);
            Components = DeserializeComponents();

            EffectHelper.ResolveClipEffects(this);
        }

        public virtual void Dispose() {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this); }

        // ── Progress calculation ───────────────────────────

        /// <summary>
        /// Maps a zero-based source frame index to a normalised progress [0…1].
        /// When <see cref="Duration"/> ≤ 1 the result is always 0 (single-frame
        /// clip cannot animate).
        /// </summary>
        private float CalculateProgress(uint frameIndex)
        {
            if (Duration <= 1)
                return 0f;

            return Math.Clamp(frameIndex / (float)(Duration - 1), 0f, 1f);
        }

        // ── Component serialisation via ExtraData ────────────

        private const string ComponentsDataKey = "VectorCanvas.Components";

        private List<IVectorComponent> DeserializeComponents()
        {
            try { return VectorContent.VectorComponentSerializer.Read(ExtraData); }
            catch (Exception ex)
            {
                Log(ex, $"Restore vector components of {Id}", this);
                throw;
            }
        }

        /// <summary>
        /// Serialises the <see cref="Components"/> list into <see cref="ExtraData"/>
        /// so they persist with the clip's metadata.
        /// </summary>
        public void SerializeComponents(List<IVectorComponent> components)
        {
            ExtraData ??= new();
            ExtraData[ComponentsDataKey] = VectorContent.VectorComponentSerializer.Serialize(components);
        }

    }

    // ── VectorPhotoClip — immutable vector clip from SVG file ──

    public class VectorPhotoClip : IImmutableVectorContentClip
    {
        public AntiAliasMode? ClipAntiAliasMode { get; set; }

        public ClipMode ClipType => ClipMode.PhotoClip;
        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;
        public bool IsVector => true;

        public Guid Id { get; init; }
        public string Name { get; init; }
        public string BindedSoundTrack { get; init; }
        public uint LayerIndex { get; init; }
        public uint SubLayerIndex { get; init; }
        public uint StartFrame { get; init; }
        public uint RelativeStartFrame { get; init; }
        public uint Duration { get; set; }
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        public float FrameTime { get; init; }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }
        public IMixture? MixtureInstance { get; set; }
        public bool ExtendToWholeDraft { get; set; }
        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.VectorImage;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public string? FilePath { get; set; }

        public bool NeedFilePath => true;

        public Dictionary<string, object> ExtraData { get; set; } = new();

        [System.Text.Json.Serialization.JsonIgnore]
        public VectorPicture? Picture { get; set; }
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        public void Dispose()
        {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this);
            Picture = null;
        }

        public VectorPicture GetVectorPicture(int requiredWidth, int requiredHeight) => Picture ?? throw new InvalidOperationException("Vector picture is not initialized.");

        public void ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ClipInitializationFailure.Clear(this);
            if (FilePath is null) throw new NullReferenceException($"PhotoClip {Id}'s source path is null.");
            Picture = SVGToVectorElement.ImportFromFile(FilePath);
           EffectHelper.ResolveClipEffects(this);
        }
    }
}
