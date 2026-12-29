using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Text;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Text.Json;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Sources;
using projectFrameCut.Render.Benchmark;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Transform;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent.Components;
using projectFrameCut.Render.ClipsAndTracks.Text;

namespace projectFrameCut.Render.Plugin;


/// <summary>
/// This is the base plugin contains almost all fundamental components required by projectFrameCut.
/// </summary>
public class InternalPluginBase : IPluginBase
{
    public const string InternalPluginBaseID = "projectFrameCut.Render.Plugins.InternalPluginBase";

    public string PluginID => InternalPluginBaseID;

    public int PluginAPIVersion => IPluginBase.CurrentPluginAPIVersion;

    public int PluginAPIMinorVersion => 0;

    public string Name => "Internal fundamental plugin";

    public string Author => "hexadecimal0x12e";

    public string Description => "Plugin that provide fundamental components for projectFrameCut.";

    public Version Version => Assembly.GetExecutingAssembly().GetName().Version ?? new(1, 0, 0, 0);

    public string AuthorUrl => "https://hexadecimal0x12e.com";

    public string? PublishingUrl => null;

    public IReadOnlyDictionary<string, string> Properties => new Dictionary<string, string>
    {
        { "IsFFmpegLibraryProvider","false" },
        { "IsInternalPlugin","true" }
    };

    public Dictionary<string, Dictionary<string, string>> LocalizationProvider => new Dictionary<string, Dictionary<string, string>>
    {

    };

    public Dictionary<string, Func<ITextClipStyleProvider>> TextClipStyleProvider => new()
    {
        ["Basic"] = () => new BasicTextStyleProvider(),
        ["Title"] = () => new TitleTextStyleProvider(),
        ["Pinyin"] = () => new PinyinTextStyleProvider(),
    };

    public IReadOnlyList<VectorComponentCapability> VectorComponentCapabilities => new VectorComponentCapability[]
    {
        new("Rectangle", "", "\ueb54", "", "VectorContentHandler_Rectangle_DisplayName"),
        new("RoundedRectangle", "", "\ue3c6", "", "VectorContentHandler_RoundedRectangle_DisplayName"),
        new("Ellipse", "", "\ue836", "", "VectorContentHandler_Ellipse_DisplayName"),
        new("Line", "", "\uf108", "", "VectorContentHandler_Line_DisplayName"),
        new("CubicBezier", "", "\ue6e1", "", "VectorContentHandler_CubicBezier_DisplayName"),
        new("QuadraticBezier", "", "\ue922", "", "VectorContentHandler_QuadraticBezier_DisplayName"),
        new("Arc", "", "\ue155", "", "VectorContentHandler_Arc_DisplayName"),
        new("Polygon", "", "\ueb39", "", "VectorContentHandler_Polygon_DisplayName"),
        new("Polyline", "", "\uebbb", "", "VectorContentHandler_Polyline_DisplayName"),
        new("Text", "", "\ue262", "", "VectorContentHandler_Text_DisplayName"),
    };

    public Dictionary<string, Func<IEffectProvider>> EffectProviderProvider => new Dictionary<string, Func<IEffectProvider>>
    {
        { "Fade", () => new FadeTransformProvider() },
        { "Crossfade", () => new CrossfadeTransformProvider() },
        { "AudioFade", () => new AudioFadeTransformProvider() },
        { "AudioCrossfade", () => new AudioCrossfadeTransformProvider() },
        { "AudioVolume", () => new AudioVolumeEffectProvider() },
        { "ExternalSourceTransform", () => new ExternalSourceTransformProvider() },
        { "ZoomIn", () => new ZoomInEffectProvider() },
        { "RemoveColor", () => new RemoveColorEffectProvider() },
        { "Jitter", () => new JitterEffectProvider() },
        { "Jelly", () => new JellyEffectProvider() },
        { "Blur", () => new BlurEffectProvider() },
        { "Crop", () => new CropEffectProvider() },
        { "Resize", () => new ResizeEffectProvider() },
        { "Rotate", () => new RotateEffectProvider() },
        { "Place", () => new PlaceEffectProvider() },
        { "ClipPosition", () => new ClipPositionProvider() },
        { "SplitClipPosition", () => new SplitClipPositionProvider() },
        { "Flip", () => new FlipEffectProvider() },
        { "Sharpen", () => new SharpenEffectProvider() },
        { "Vignette", () => new VignetteEffectProvider() },
        { "FadeOpacity", () => new FadeOpacityEffectProvider() },
        { "ColorAdjustment", () => new ColorAdjustmentEffectProvider() },
        { CustomToSpeedVarianceProvider.ConversionTypeName, () => new CustomToSpeedVarianceProvider() },
        { SpeedVarianceToCustomProvider.ProviderTypeName, () => new SpeedVarianceToCustomProvider() },
        { "ClassicSpeedVarianceProvider", () => new ClassicSpeedVarianceProviderEffectProvider() },
        { "ReverseSpeedVarianceProvider", () => new ReverseSpeedVarianceProviderEffectProvider() },
        { "ClassicOverlayMixture", () => new ClassicOverlayMixtureProvider() },
        { "AudioMixture", () => new AudioMixtureProvider() },
        { RenderOutputProvider.ProviderTypeName, () => new RenderOutputProvider() },
        { AudioOutputProvider.ProviderTypeName, () => new AudioOutputProvider() },
        { MixtureSourceProvider.SelfTypeName, () => new MixtureSourceProvider(false) },
        { MixtureSourceProvider.UnderTypeName, () => new MixtureSourceProvider(true) },
        { AudioMixtureSourceProvider.SelfTypeName, () => new AudioMixtureSourceProvider(false) },
        { AudioMixtureSourceProvider.UnderTypeName, () => new AudioMixtureSourceProvider(true) },
        { "ProgressPlacer", () => new ProgressPlacerProvider() },
        { "ProgressCrop", () => new ProgressCropProvider() },
        { "TextFadeIn", () => new TextFadeInEffectProvider() },
        { "IntArithmeticAdd", () => new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Add } },
        { "IntArithmeticSubtract", () => new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Subtract } },
        { "IntArithmeticMultiply", () => new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Multiply } },
        { "IntArithmeticDivide", () => new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Divide } },
        { "IntConstant", () => new IntConstantValueProviderProvider() },
        { "ArrayGet", () => new ArrayGetProvider() },
        { "ArraySet", () => new ArraySetProvider() },
        { "ArrayAppend", () => new ArrayAppendProvider() },
        { "DictionaryGet", () => new DictionaryGetProvider() },
        { "DictionarySet", () => new DictionarySetProvider() },
        { "DictionaryAppend", () => new DictionaryAppendProvider() },
        { "VideoFramesSource", () => new VideoFramesSourceProvider() },
        { "AudioSamplesSource", () => new AudioSamplesSourceProvider() },
        { "RenderContextFramesSource", () => new RenderContextFramesSourceProvider() },
        { "RenderContextAudioSource", () => new RenderContextAudioSourceProvider() },
        { "IsUpstreamAvailableOrDefault", () => new IsUpstreamAvailableOrDefaultEffectProvider() },
        { "IfConditionNode", () => new IfConditionNodeEffectProvider() },
        { "ConditionComputeNode", () => new ConditionComputeNodeEffectProvider() },
        { "ConditionalLoopNode", () => new ConditionalLoopNodeEffectProvider() },
        { "ValueTypeConversionNode", () => new ValueTypeConversionNodeProvider() },
        { "NumericComparisonNode", () => new NumericComparisonNodeEffectProvider() },
        { "AdvancedMath1", () => new AdvancedMathEffectProvider(1) },
        { "AdvancedMath2", () => new AdvancedMathEffectProvider(2) },
        { "AdvancedMath3", () => new AdvancedMathEffectProvider(3) },
        { "LinearRangeFunctionNode", () => new LinearRangeFunctionNodeEffectProvider() },
        { "EqualityComparisonNode", () => new EqualityComparisonNodeEffectProvider() },
        { "IntOverlay", () => new IntOverlayEffectProvider() },
        { "SplitPictureChannels", () => new SplitPictureChannelsEffectProvider() },
        { "MergePictureChannels", () => new MergePictureChannelsEffectProvider() },
        { "CreatePictureFP16", () => new CreatePictureFP16Provider() },
        { "CreateHDRPictureFP16", () => new CreateHDRPictureFP16Provider() },
        { "ReadPictureFP16Pixel", () => new ReadPictureFP16PixelProvider() },
        { "WritePictureFP16Pixel", () => new WritePictureFP16PixelProvider() },
        { "PictureChannelAverage", () => new PictureChannelAverageEffectProvider() },
        { "Oscilloscope", () => new OscilloscopeEffectProvider() },
        { "ClipValueOutput", () => new ClipValueExportProvider() },
        { "ClipValueInput", () => new ClipValueImportProvider() },
        { "EffectVariableWrite", () => new EffectVariableWriteProvider() },
        { "EffectVariableRead", () => new EffectVariableReadProvider() },
        { "BlendModeMixture", () => new BlendModeMixtureProvider { ProviderTypeName = "BlendModeMixture" } },
        { "AddMixture", () => new BlendModeMixtureProvider { MixtureType = "Add" } },
        { "SubtractMixture", () => new BlendModeMixtureProvider { MixtureType = "Subtract" } },
        { "MultiplyMixture", () => new BlendModeMixtureProvider { MixtureType = "Multiply" } },
        { "ScreenMixture", () => new BlendModeMixtureProvider { MixtureType = "Screen" } },
        { "OverlayBlendMixture", () => new BlendModeMixtureProvider { MixtureType = "OverlayBlend" } },
        { "DarkenMixture", () => new BlendModeMixtureProvider { MixtureType = "Darken" } },
        { "LightenMixture", () => new BlendModeMixtureProvider { MixtureType = "Lighten" } },
        { "DifferenceMixture", () => new BlendModeMixtureProvider { MixtureType = "Difference" } },
    };

    public IReadOnlyDictionary<EffectImplementationKey, Func<IEffect>> EffectImplementationProvider =>
        FullDynamicEffectFactories.Add(new Dictionary<EffectImplementationKey, Func<IEffect>>
        {
            [new("Fade", EffectImplementType.IPicture)] = () => new FadeTransform(),
            [new("Crossfade", EffectImplementType.IPicture)] = () => new CrossfadeTransform(),
            [new("AudioFade", EffectImplementType.NotSpecified)] = () => new AudioFadeTransform(),
            [new("AudioCrossfade", EffectImplementType.NotSpecified)] = () => new AudioCrossfadeTransform(),
            [new("AudioVolume", EffectImplementType.NotSpecified)] = () => new AudioVolumeEffect(),
            [new("ExternalSourceTransform", EffectImplementType.IPicture)] = () => new ExternalSourceTransform(),
            [new("ClipPosition", EffectImplementType.NotSpecified)] = () => new ClipPositionEffect(),
            [new("SplitClipPosition", EffectImplementType.NotSpecified)] = () => new SplitClipPositionEffect(),
            [new("RemoveColor", EffectImplementType.IPicture)] = () => new RemoveColorEffect_IPicture(),
            [new("ClassicOverlayMixture", EffectImplementType.IPicture)] = () => new ClassicOverlayMixture(),
            [new("AudioMixture", EffectImplementType.NotSpecified)] = () => new AudioMixture(),
            [new("AddMixture", EffectImplementType.IPicture)] = () => new AddMixture(),
            [new("SubtractMixture", EffectImplementType.IPicture)] = () => new SubtractMixture(),
            [new("MultiplyMixture", EffectImplementType.IPicture)] = () => new MultiplyMixture(),
            [new("ScreenMixture", EffectImplementType.IPicture)] = () => new ScreenMixture(),
            [new("OverlayBlendMixture", EffectImplementType.IPicture)] = () => new OverlayBlendMixture(),
            [new("DarkenMixture", EffectImplementType.IPicture)] = () => new DarkenMixture(),
            [new("LightenMixture", EffectImplementType.IPicture)] = () => new LightenMixture(),
            [new("DifferenceMixture", EffectImplementType.IPicture)] = () => new DifferenceMixture(),
            [new("Blur", EffectImplementType.IPicture)] = () => new BlurEffect_IPicture(),
            [new("Crop", EffectImplementType.IPicture)] = () => new CropEffect_IPicture(),
            [new("Resize", EffectImplementType.IPicture)] = () => new ResizeEffect(),
            [new("Rotate", EffectImplementType.IPicture)] = () => new RotateEffect(),
            [new("Place", EffectImplementType.IPicture)] = () => new PlaceEffect(),
            [new("ProgressCrop", EffectImplementType.IPicture)] = () => new ProgressCropper_IPicture(),
            [new("Flip", EffectImplementType.IPicture)] = () => new FlipEffect_IPicture(),
            [new("Sharpen", EffectImplementType.IPicture)] = () => new SharpenEffect_IPicture(),
            [new("Vignette", EffectImplementType.IPicture)] = () => new VignetteEffect_IPicture(),
            [new("FadeOpacity", EffectImplementType.IPicture)] = () => new FadeOpacityEffect_IPicture(),
            [new("ColorAdjustment", EffectImplementType.IPicture)] = () => new ColorAdjustmentEffect_IPicture(),
            [new("ZoomIn", EffectImplementType.IPicture)] = () => new ZoomInContinuousEffect(),
            [new("TextFadeIn", EffectImplementType.IPicture)] = () => new TextFadeInContinuousEffect(),
            [new("Jitter", EffectImplementType.NotSpecified)] = () => new JitterEffect(),
            [new("Jelly", EffectImplementType.NotSpecified)] = () => new JellyEffect(),
            [new("ProgressPlacer", EffectImplementType.NotSpecified)] = () => new ProgressPlacer(),
            [new(CustomToSpeedVarianceProvider.ConversionTypeName, EffectImplementType.NotSpecified)] = () => new CustomToSpeedVarianceEffect(),
            [new(SpeedVarianceToCustomProvider.ProviderTypeName, EffectImplementType.NotSpecified)] = () => new SpeedVarianceToCustomEffect(),
            [new("ClassicSpeedVarianceProvider", EffectImplementType.NotSpecified)] = () => new ClassicSpeedVarianceProvider(),
            [new("ReverseSpeedVarianceProvider", EffectImplementType.NotSpecified)] = () => new ReverseSpeedVarianceProvider(),
            [new("SplitPictureChannels", EffectImplementType.NotSpecified)] = () => new SplitPictureChannelsEffect(),
            [new("IntConstant", EffectImplementType.NotSpecified)] = () => new IntConstantValueProviderEffect(),
            [new("IsUpstreamAvailableOrDefault", EffectImplementType.NotSpecified)] = () => new IsUpstreamAvailableOrDefaultEffect(),
            [new("IfConditionNode", EffectImplementType.NotSpecified)] = () => new IfConditionNodeEffect(),
            [new("ConditionComputeNode", EffectImplementType.NotSpecified)] = () => new ConditionComputeNodeEffect(),
            [new("ConditionalLoopNode", EffectImplementType.NotSpecified)] = () => new ConditionalLoopNodeEffect(),
            [new("ValueTypeConversionNode", EffectImplementType.NotSpecified)] = () => new ValueTypeConversionNodeEffect(),
            [new("NumericComparisonNode", EffectImplementType.NotSpecified)] = () => new NumericComparisonNodeEffect(),
            [new("AdvancedMath1", EffectImplementType.NotSpecified)] = () => new AdvancedMathEffect(1),
            [new("AdvancedMath2", EffectImplementType.NotSpecified)] = () => new AdvancedMathEffect(2),
            [new("AdvancedMath3", EffectImplementType.NotSpecified)] = () => new AdvancedMathEffect(3),
            [new("LinearRangeFunctionNode", EffectImplementType.NotSpecified)] = () => new LinearRangeFunctionNodeEffect(),
            [new("EqualityComparisonNode", EffectImplementType.NotSpecified)] = () => new EqualityComparisonNodeEffect(),
            [new("IntOverlay", EffectImplementType.NotSpecified)] = () => new IntOverlayEffect(),
            [new("MergePictureChannels", EffectImplementType.NotSpecified)] = () => new MergePictureChannelsEffect(),
            [new("CreatePictureFP16", EffectImplementType.NotSpecified)] = () => new CreateFP16PictureEffect("CreatePictureFP16", false),
            [new("CreateHDRPictureFP16", EffectImplementType.NotSpecified)] = () => new CreateFP16PictureEffect("CreateHDRPictureFP16", true),
            [new("ReadPictureFP16Pixel", EffectImplementType.NotSpecified)] = () => new ReadPictureFP16PixelEffect(),
            [new("WritePictureFP16Pixel", EffectImplementType.NotSpecified)] = () => new WritePictureFP16PixelEffect(),
            [new("PictureChannelAverage", EffectImplementType.IPicture)] = () => new PictureChannelAverageEffect(),
            [new("Oscilloscope", EffectImplementType.IPicture)] = () => new OscilloscopeEffect(),
            [new("ClipValueOutput", EffectImplementType.NotSpecified)] = () => new ClipValueEndpointEffect("ClipValueOutput", true),
            [new("ClipValueInput", EffectImplementType.NotSpecified)] = () => new ClipValueEndpointEffect("ClipValueInput", false),
            [new("EffectVariableWrite", EffectImplementType.NotSpecified)] = () => new EffectVariableEffect("EffectVariableWrite"),
            [new("EffectVariableRead", EffectImplementType.NotSpecified)] = () => new EffectVariableEffect("EffectVariableRead"),
            [new("IntArithmeticAdd", EffectImplementType.NotSpecified)] = () => new IntArithmeticValueProviderEffect { TypeName = "IntArithmeticAdd", Operation = IntArithmeticOperation.Add },
            [new("IntArithmeticSubtract", EffectImplementType.NotSpecified)] = () => new IntArithmeticValueProviderEffect { TypeName = "IntArithmeticSubtract", Operation = IntArithmeticOperation.Subtract },
            [new("IntArithmeticMultiply", EffectImplementType.NotSpecified)] = () => new IntArithmeticValueProviderEffect { TypeName = "IntArithmeticMultiply", Operation = IntArithmeticOperation.Multiply },
            [new("IntArithmeticDivide", EffectImplementType.NotSpecified)] = () => new IntArithmeticValueProviderEffect { TypeName = "IntArithmeticDivide", Operation = IntArithmeticOperation.Divide },
            [new("ArrayGet", EffectImplementType.NotSpecified)] = () => new ArrayGetEffect(),
            [new("ArraySet", EffectImplementType.NotSpecified)] = () => new ArraySetEffect(),
            [new("ArrayAppend", EffectImplementType.NotSpecified)] = () => new ArrayAppendEffect(),
            [new("DictionaryGet", EffectImplementType.NotSpecified)] = () => new DictionaryGetEffect(),
            [new("DictionarySet", EffectImplementType.NotSpecified)] = () => new DictionarySetEffect(),
            [new("DictionaryAppend", EffectImplementType.NotSpecified)] = () => new DictionaryAppendEffect(),
            [new("VideoFramesSource", EffectImplementType.FullDynamicValueProvider)] = () => new VideoFramesSourceEffect(),
            [new("AudioSamplesSource", EffectImplementType.FullDynamicValueProvider)] = () => new AudioSamplesSourceEffect(),
            [new("RenderContextFramesSource", EffectImplementType.FullDynamicValueProvider)] = () => new RenderContextFramesSourceEffect(),
            [new("RenderContextAudioSource", EffectImplementType.FullDynamicValueProvider)] = () => new RenderContextAudioSourceEffect(),
        });





    public Dictionary<string, IVideoSource> VideoSourceProvider =>
        new Dictionary<string, (Func<bool>, IVideoSource)>
        {
            { "DecoderContextHWFP16", (HWAccelDecodeOptionGetter, new DecoderContextHWFP16()) },
            { "DecoderContextFP16", (AlwaysTrue, new DecoderContextFP16()) },
            { "HDRDecoderContextFP16", (AlwaysTrue, new HDRDecoderContextFP16())},
            { "AlphaBrightnessDecoderContext", (AlwaysTrue, new AlphaBrightnessDecoderContext()) },
            { "HttpDecoderContext", (AlwaysTrue, new HttpDecoderContext()) },
            { "FFmpegDeviceDecoderContext", (AlwaysTrue, new FFmpegDeviceDecoderContext()) },
            { "EmptyVideoSource", (AlwaysTrue, new EmptyVideoSource()) }
        }.ComputeCondition();

    public IVideoSource VideoSourceCreator(string filePath)
    {
        if (AlphaBrightnessDecoderContext.IsAlphaBrightnessVideo(filePath)) return new AlphaBrightnessDecoderContext(filePath);
        var prefered = VideoSourceProvider.Values.Where((k) => k.PreferredExtension.Contains(Path.GetExtension(filePath)));
        if (prefered.Any())
        {
            return prefered.First().CreateNew(filePath);
        }
        else
        {
            foreach (var provider in VideoSourceProvider.Values)
            {
                var instance = provider.CreateNew(filePath);
                if (instance.TryInitialize())
                {
                    return instance;
                }
                else
                {
                    instance.Dispose();
                }
            }
        }
        throw new NotSupportedException($"No suitable video source found for the given file '{filePath}'.");
    }



    public Dictionary<string, string> Configuration { get => new(); set { } }

    public Dictionary<string, Dictionary<string, string>> ConfigurationDisplayString => new Dictionary<string, Dictionary<string, string>> { };

    public Dictionary<string, Func<string, string, ISoundTrack>> SoundTrackProvider => new Dictionary<string, Func<string, string, ISoundTrack>>
    {
        {"NormalTrack", new((i,n) => new NormalSoundTrack{Id = i, Name = n, Ratio = 1f, Volume = 1f}) }
    };

    public Dictionary<string, Func<string, IAudioSource>> AudioSourceProvider => new Dictionary<string, Func<string, IAudioSource>>
    {
        {"AudioDecoder", (s) => new Float32bitAudioDecoder(s) }
    };

    public Dictionary<string, Func<IVirtualVideoSource>> VirtualVideoSourceProvider => new()
    {
        ["EmptyVirtualVideoSource"] = () => new EmptyVirtualVideoSource(),
    };

    public Dictionary<string, Func<IVirtualAudioSource>> VirtualAudioSourceProvider => new()
    {
        ["EmptyVirtualAudioSource"] = () => new EmptyVirtualAudioSource(),
        ["SineWave"] = () => new SineWaveAudioSource(),
        ["SquareWave"] = () => new SquareWaveAudioSource(),
        ["TriangleWave"] = () => new TriangleWaveAudioSource(),
        ["SawtoothWave"] = () => new SawtoothWaveAudioSource(),
        ["PulseWave"] = () => new PulseWaveAudioSource(),
    };

    public virtual IReadOnlyDictionary<string, Func<ITtsSystemProvider>> TtsSystemProvider { get; } =
        new Dictionary<string, Func<ITtsSystemProvider>>();

    public Dictionary<string, Func<string, IVideoWriter>> VideoWriterProvider =>
        new Dictionary<string, (Func<bool>, Func<string, IVideoWriter>)>
        {
            { "VideoWriterHWAccelFP16", ((() => HWAccelEncodeOptionGetter() && !(OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())), new((_) => new VideoWriterHWAccelFP16())) },
            { "VideoWriterFP16", (AlwaysTrue, new((_) => new VideoWriterFP16())) },
            { "HDRVideoWriterFP16", (AlwaysTrue, new((_) => new HDRVideoWriterFP16())) },
            { "AlphaBrightnessVideoWriter", (AlwaysTrue, new((_) => new AlphaBrightnessVideoWriter())) },
            { "BlackHoleWriter", (AlwaysTrue, new((_) => new BlackholeVideoWriter())) }
        }.ComputeCondition();

    public Dictionary<string, Func<IMaskSource>> MaskSourceProvider => new Dictionary<string, Func<IMaskSource>>
    {
        {"Blur", () => new BlurMaskSource() },
        {"Mosaic", () => new MosaicMaskSource() },
        {"Passthrough", () => new PassthroughMaskSource() }
    };  

    IClip IPluginBase.ClipCreator(JsonElement element)
    {
        ClipMode type = (ClipMode)element.GetProperty("ClipType").GetInt32();
        Logger.Log($"Found clip {type}, name: {element.GetProperty("Name").GetString()}, id: {element.GetProperty("Id").GetString()}");
        return type switch
        {
            ClipMode.VideoClip => HandleVideoClip(element),
            ClipMode.PhotoClip => HandlePhotoClip(element),
            ClipMode.SolidColorClip => element.Deserialize<SolidColorClip>() ?? throw new NullReferenceException(),
            ClipMode.TextClip => element.Deserialize<TextClip>() ?? throw new NullReferenceException(),
            ClipMode.SubtitleClip => element.Deserialize<SubtitleClip>() ?? throw new NullReferenceException(),
            ClipMode.AudioClip when element.TryGetProperty("TypeName", out var virtualAudioType)
                && virtualAudioType.GetString() == nameof(VirtualSourceAudioClip)
                => element.Deserialize<VirtualSourceAudioClip>() ?? throw new NullReferenceException(),
            ClipMode.AudioClip when element.TryGetProperty(TtsClip.TimbreKey, out _)
                || element.TryGetProperty(TtsClip.SourceKey, out _)
                || element.TryGetProperty("TypeName", out var typeName) && typeName.GetString() == nameof(TtsClip)
                => element.Deserialize<TtsClip>() ?? throw new NullReferenceException(),
            ClipMode.AudioClip => element.Deserialize<SoundTrackToClipWrapper>() ?? throw new NullReferenceException(),
            ClipMode.MarkingClip when IsRenderOutputMarker(element) => element.Deserialize<RenderOutputClip>() ?? throw new NullReferenceException(),
            ClipMode.MarkingClip => element.Deserialize<MarkingClip>() ?? throw new NullReferenceException(),
            ClipMode.TransformClip => throw new NotSupportedException("Standalone transform clips are no longer supported."),
            ClipMode.VectorCanvasClip => element.Deserialize<VectorCanvasClip>() ?? throw new NullReferenceException(),
            ClipMode.VectorComponentClip => element.Deserialize<VectorComponentClip>() ?? throw new NullReferenceException(),
            ClipMode.MaskClip => element.Deserialize<MaskClip>() ?? throw new NullReferenceException(),
            ClipMode.ProjectReferenceClip => element.Deserialize<ProjectReferenceClip>() ?? throw new NullReferenceException(),
            _ => throw new NotSupportedException($"Unknown or unsupported clip type {type}."),
        };
    }

    private static bool IsRenderOutputMarker(JsonElement element) =>
        element.TryGetProperty("TypeName", out var typeName)
        && RenderOutputClip.IsRenderOutputMarker(typeName.GetString());

    private static IClip HandleVideoClip(JsonElement element)
    {
        if (element.TryGetProperty("TypeName", out var e) && e.GetString() == "VirtualSourceVideoClip")
        {
            return element.Deserialize<VirtualSourceVideoClip>() ?? throw new NullReferenceException();
        }
        return element.Deserialize<VideoClip>() ?? throw new NullReferenceException();
    }

    private static IClip HandlePhotoClip(JsonElement element)
    {
        bool isVect = false;
        try
        {
            isVect = element.GetProperty("IsVector").GetBoolean();

        }
        catch { }

        if (isVect || (element.TryGetProperty("FilePath", out var filePathProperty) && !string.IsNullOrEmpty(filePathProperty.GetString()) && (Path.GetExtension(filePathProperty.GetString()) ?? "").ToLowerInvariant() == ".svg"))
        {
            return element.Deserialize<VectorPhotoClip>() ?? throw new NullReferenceException();
        }
        else
        {
            return element.Deserialize<PhotoClip>() ?? throw new NullReferenceException();
        }
    }

    ISoundTrack IPluginBase.SoundTrackCreator(JsonElement element)
    {
        TrackMode type = (TrackMode)element.GetProperty("TrackType").GetInt32();
        Logger.Log($"Found sound track {type}, name: {element.GetProperty("Name").GetString()}, id: {element.GetProperty("Id").GetString()}");
        return type switch
        {
            TrackMode.NormalTrack => element.Deserialize<NormalSoundTrack>() ?? throw new NullReferenceException(),
            _ => throw new NotSupportedException($"Unknown or unsupported sound track type {type}."),
        };
    }

    IVectorComponent IPluginBase.VectComponentCreator(JsonElement element)
    {
        var typeName = element.GetProperty("TypeName").GetString();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return typeName switch
        {
            "Rectangle" => element.Deserialize<RectangleComponent>(options)!,
            "RoundedRectangle" => element.Deserialize<RoundedRectangleComponent>(options)!,
            "Ellipse" => element.Deserialize<EllipseComponent>(options)!,
            "Line" => element.Deserialize<LineComponent>(options)!,
            "CubicBezier" => element.Deserialize<CubicBezierComponent>(options)!,
            "QuadraticBezier" => element.Deserialize<QuadraticBezierComponent>(options)!,
            "Arc" => element.Deserialize<ArcComponent>(options)!,
            "Polygon" => element.Deserialize<PolygonComponent>(options)!,
            "Polyline" => element.Deserialize<PolylineComponent>(options)!,
            "ComponentGroup" => element.Deserialize<ComponentGroup>(options)!,
            "EvaluatedVectorComponent" => element.Deserialize<projectFrameCut.Render.VectorContent.EvaluatedVectorComponent>(options)!,
            "Text" => element.Deserialize<TextComponent>(options)!,
            _ => throw new NotSupportedException($"Unknown component type: {typeName}"),
        };
    }

    string? IPluginBase.ReadLocalizationItem(string key, string locate)
    {
        if (key == "DisplayName_Transform_Fade" && locate == "zh-CN") return "淡入淡出";
        var map = ISimpleLocalizerBase_PropertyPanel.GetMapping();
        var loc = map.GetValueOrDefault(locate) ?? map.First().Value;
        var text = loc.IsItemExist(key) ? loc.DynamicLookup(key, key) : null;
        if (!string.IsNullOrEmpty(text) && !text.StartsWith("Unset localization item:", StringComparison.Ordinal)) return text;
        return map.First().Value.IsItemExist(key) ? map.First().Value.DynamicLookup(key, key) : null;
    }

    bool IPluginBase.OnLoaded(out string FailedReason)
    {
        projectFrameCut.Drawing.Processing.Resizing.PictureResizer.Default = new EffectPictureResizer();
        try
        {
            TextClipFontRegistry.Initialize();
        }
        catch (Exception ex)
        {
            Log(ex, "Init Fone cache", this);
        }
        FailedReason = "";
        return true;
    }
    public static Func<bool> HWAccelDecodeOptionGetter = new(() => ((GlobalPluginHelper.MessagingService?.Call("projectFrameCut.Program", "GetSetting", ["codec_PreferredHWAccelDecoding"]) ?? "true") is string hwaccel && bool.TryParse(hwaccel, out var result) && result));
    public static Func<bool> HWAccelEncodeOptionGetter = new(() => ((GlobalPluginHelper.MessagingService?.Call("projectFrameCut.Program", "GetSetting", ["codec_PreferredHWAccelEncoding"]) ?? "true") is string hwaccel && bool.TryParse(hwaccel, out var result) && result));
    private static bool AlwaysTrue() => true;
}
