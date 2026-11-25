﻿﻿﻿﻿﻿using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace projectFrameCut.Shared
{
    public enum ClipMode
    {
        VideoClip,
        PhotoClip,
        SolidColorClip,
        TextClip,
        ExtendClip,
        AudioClip,
        SubtitleClip,
        MarkingClip,
        TransformClip,
        VectorCanvasClip,
        VectorComponentClip,
        MaskClip,
        ProjectReferenceClip,
        Special = -1
    }

    public enum AssetType
    {
        Video,
        Audio,
        Image,
        Font,
        Other,
        VectorComposition,
        Subtitle
    }

    public enum TrackMode
    {
        NormalTrack,
        ExtendTrack,
        SpecialTrack
    }

    public enum EffectType
    {
        NormalEffect = 0,
        ContinuousEffect = 1,
        // DO NOT use 2 as it is reserved for deprecated BindableEffect effects.
        AudioNormalEffect = 3,
        AudioContinuousEffect = 4,
        // DO NOT use 5 as it is reserved for deprecated BindableEffect effects.
        SpeedVarianceProvider = 6,
        ClipPositionProvider = 7,
        ContinuousClipPositionProvider = 8,
        MixtureProvider = 9,
        TextEffect = 10,
        ContinuousTextEffect = 11,
        SourceReplacement = 12,
        NonIPictureOutputValueProvider = 13,
        VectorComponentEffect = 14,
        Transform = 15,
        VectorPictureEffect = 16,
        FullDynamicValueProviderEffect = 17,
        NotSpecified = -1,
    }

    [Flags]
    public enum EffectTarget
    {
        NotSpecified = -1,
        Video = 2,
        Audio = 4,
        SpeedVariance = 8,
        Mixture = 16,
        ColorAdjustment = 32,
        Text = 64,
        SourceReplacement = 128,
        ValueProvider = 256,
        VectorComponent = 512,
        Transform = 1024,
        VectorPicture = 2048,
        Pipeline = 4096, 
        ClipPosition = 8192,

        IsKeyFramed = 1 << 16,
        IsNotVisibleInEffectEditor = 1 << 17,
        IsNotVisibleInNewEffectSelector = 1 << 18,
        InternalUse = 1 << 19,
    }

    public enum EffectStage
    {
        Text = 100,
        VectorContent,
        SourceReplacement,
        Render,
        Composition,
        /// <summary>
        /// Speed / timing stage. Speed providers map timeline frames to source frames before decoding.
        /// </summary>
        SpeedVariance = 105,
    }

    /// <summary>
    /// <b>This system was deprecated in favor of a more modern approach provided by IEffectProvider.</b>
    /// </summary>
    public enum EffectImplementType
    {
        None = -1,
        NotSpecified,
        IPicture,
        [Obsolete("ImageSharp-based effects are deprecated and this enum is kept for backward compatibility only. Please use IPicture-based implementations instead.", false)]
        ImageSharp_Deprecated,
        HwAcceleration,
        Custom1,
        Custom2,
        Custom3,
        Custom4,
        Custom5,
        StaticOrHalfDynamicValueProvider,
        FullDynamicValueProvider,
    }

    [Flags]
    public enum TransformDefinition
    {
        /// <summary>
        /// Indicates that the transform supports one input clip. This flag is used to specify that the transform can operate with a single input source.
        /// </summary>
        SupportOneInput = 1 << 0,
        /// <summary>
        /// Indicates that the transform supports two input clips. This flag is used to specify that the transform can operate with two input sources.
        /// </summary>
        SupportTwoInput = 1 << 1,

        /// <summary>
        /// Indicates that the transform is requires a clip(image) input.
        /// </summary>
        Clip = 1 << 10,
        /// <summary>
        /// Indicates that the transform is requires an audio input.
        /// </summary>
        Audio = 1 << 11,

    }

    public enum TextLanguage
    {
        Unknown,
        English,
        Chinese,
        Japanese,
        Korean,
        Russian,
        Thai,
        Arabic
    }

    public enum ClipChangeOperatorKind
    {
        Unknown,
        User,
        AIAgent,
        ExternalApp = 4,
        ExternalRPC,
        System,
    }

    public record struct AcceleratorInfo(uint index, string name, string Type);

    /// <summary>
    /// A tuple representing the position of a clip on the target canvas. The position is represented by a tuple of (X, Y, Width, Height).
    /// </summary>
    /// <param name="TargetX">The X coordinate of the clip's position.</param>
    /// <param name="TargetY">The Y coordinate of the clip's position.</param>
    /// <param name="TargetWidth">The width of the clip.</param>
    /// <param name="TargetHeight">The height of the clip.</param>
    /// <param name="IsDelta">Indicates whether the position is a delta relative to the previous position.</param>
    /// <param name="Rotation">Clockwise rotation in degrees around the target rectangle's center.</param>
    /// <param name="Opacity">Opacity from 0 to 1; multiplied with the previous opacity when IsDelta is true.</param>
    public record struct ClipPositionTuple(int TargetX, int TargetY, int TargetWidth, int TargetHeight, bool IsDelta, float Rotation = 0, float Opacity = 1)
    {
        public ClipPositionTuple() : this(0, 0, 0, 0, false) { }

        public readonly ClipPositionTuple Apply(ClipPositionTuple value) => value.IsDelta
            ? new(TargetX + value.TargetX, TargetY + value.TargetY, TargetWidth + value.TargetWidth,
                TargetHeight + value.TargetHeight, false, Rotation + value.Rotation, Opacity * value.Opacity)
            : value;
    }

}
