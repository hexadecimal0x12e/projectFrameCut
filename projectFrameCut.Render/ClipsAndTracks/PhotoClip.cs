using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Effect;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Render.Plugin;
using System.Text.Json;

namespace projectFrameCut.Render.ClipsAndTracks
{
    public class PhotoClip : IImmutableContentClip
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

        public string? FilePath { get; set; } = string.Empty;
        public bool NeedFilePath => true;
        public Dictionary<string, object> ExtraData { get; set; }
        public bool ExtendToWholeDraft { get; set; }

        public bool Use16bpp = false;


        [System.Text.Json.Serialization.JsonIgnore]
        public IPicture? source { get; set; } = null;

        public ClipMode ClipType => ClipMode.PhotoClip;
        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;
        public bool IsVector => false;
        public bool IsFrameIndependent => true;

        public string BindedSoundTrack { get; init; } = "";



        public EffectAndMixtureJSONStructure[]? Effects { get; init; }
        public EffectProviderJSONStructure[]? EffectProviders { get; init; }
        public IEffect[]? EffectsInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectProvider[]? EffectProvidersInstances { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Picture;
        [System.Text.Json.Serialization.JsonIgnore]
        public IEffectStagePlan? EffectStagePlan { get; set; }
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public int TargetX { get; set; }
        public int TargetY { get; set; }
        public float Rotation { get; set; }
        public float Opacity { get; set; } = 1;
        public int StartingX { get; set; }
        public int StartingY { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields { get; } =
            new Dictionary<string, ClipArgumentFieldDescriptor>(ClipArgumentHandler.SourceCropFields)
            {
                [nameof(FilePath)] = ClipArgumentHandler.Field(nameof(FilePath), c => c.FilePath ?? "",
                    (c, v) => c.FilePath = (string)v, EffectArgumentFieldType.String, "", "General_VideoCodec_Source") with { Evaluation = ClipArgumentEvaluation.Initialization },
            };
        internal string? ActiveFilePath { get; private set; }
        public ISpeedVarianceProvider? SpeedVarianceProviderInstance { get; set; }
        public IMixture? MixtureInstance { get; set; }
        public ISourceReplacementEffect? AlternativeSource { get; set; }

        public IClip CopyForFrame()
        {
            var copy = (PhotoClip)ClipArgumentHandler.Copy(this);
            copy.ExtraData = ExtraData is null ? new() : new(ExtraData);
            return copy;
        }

        public PhotoClip()
        {
           EffectHelper.ResolveClipEffects(this);
        }
        public IPicture GetContent(int targetWidth, int targetHeight, IPicture.PicturePixelMode targetPPB)
        {
            ArgumentNullException.ThrowIfNull(source, $"PhotoClip {Id}'s source is null. Please init it.");

            bool directCropEnabled = ExtraData?.TryGetValue("__Internal_DirectCropEnabled__", out var directCropRaw) == true
                && (directCropRaw is true
                    || directCropRaw is JsonElement { ValueKind: JsonValueKind.True }
                    || bool.TryParse(directCropRaw?.ToString(), out var parsedDirectCrop) && parsedDirectCrop);
            if (directCropEnabled || StartingX > 0 || StartingY > 0)
            {
                int cropWidth = targetWidth, cropHeight = targetHeight;
                if (directCropEnabled)
                {
                    if (EffectParamConvert.TryConvertToInt(ExtraData?.GetValueOrDefault("__Internal_DirectCropWidth__"), out int width) && width > 0)
                        cropWidth = width;
                    if (EffectParamConvert.TryConvertToInt(ExtraData?.GetValueOrDefault("__Internal_DirectCropHeight__"), out int height) && height > 0)
                        cropHeight = height;
                }
                return EffectRuntimeDefaults.Execute("PhotoCrop", "Crop", EffectImplementType.IPicture,
                    new() { ["Width"] = cropWidth, ["Height"] = cropHeight, ["StartX"] = StartingX, ["StartY"] = StartingY }, e =>
                    {
                        e.Parameters["Width"] = cropWidth;
                        e.Parameters["Height"] = cropHeight;
                        e.Parameters["StartX"] = StartingX;
                        e.Parameters["StartY"] = StartingY;
                        return ((INormalEffect)e).Render(source, targetWidth, targetHeight).ToBitPerPixel(targetPPB);
                    });
            }
            else
            {
                return source.Resize(targetWidth, targetHeight, true).ToBitPerPixel(targetPPB);
            }
        }

        void IClip.ReInit(IPicture.PicturePixelMode targetPPB)
        {
            ClipInitializationFailure.Clear(this);
            EffectHelper.ResolveClipEffects(this);
            ActiveFilePath = ClipArgumentBinding.GetInitializationArguments(this)[nameof(FilePath)].ToString();
            if (string.IsNullOrWhiteSpace(ActiveFilePath)) throw new InvalidOperationException($"PhotoClip {Id}'s source path is empty.");
            source = LoadSourcePicture(ActiveFilePath);
            source.CanBeDisposed = false;
            source.ProcessStack = new List<PictureProcessStack>
            {
                new PictureProcessStack
                {
                    Operator = GetType(),
                    OperationDisplayName = $"Created for PhotoClip {Name} ({Id})",
                    ProcessingFuncStackTrace = null,
                    Properties = new Dictionary<string, object>
                    {
                        { "Path", ActiveFilePath }
                    }
                }
            };

        }

        private static IPicture LoadSourcePicture(string path)
        {
            try
            {
                return PictureFP16.Load(path);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                // The drawing library only decodes PNG/VFD directly. Decode JPEG and
                // other image formats through the bundled FFmpeg build instead.
                using var video = PluginManager.CreateVideoSource(path);
                video.Initialize();
                var frame = video.GetFrame(0U);
                if (frame is PictureFP16) return frame;
                using (frame) return PictureFP16.FromPicture(frame);
            }
        }


        void IDisposable.Dispose()
        {
            projectFrameCut.Render.Effect.EffectHelper.ReleaseClipEffects(this);
            source?.CanBeDisposed = false;
            source?.Dispose(true);
        }

    }

}
