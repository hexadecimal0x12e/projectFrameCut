using projectFrameCut.Drawing.Base;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture
{
    /// <summary>
    /// A single compositing layer pairing a picture with its placement, rotation, and opacity.
    /// </summary>
    public readonly record struct MixtureLayer(
        IPicture Picture,
        ClipPositionTuple Position,
        bool PreserveAspect = false);

    public abstract class MixtureProviderBase : EffectProviderBase
    {
        public const string UpperInputKey = "__Upper__";
        public const string LowerInputKey = "__Lower__";
        public const string ContentPositionKey = "__ContentPosition__";

        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
            new Dictionary<string, EffectArgumentFieldDescriptor>
            {
                [UpperInputKey] = Field(UpperInputKey, EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Mandatory, ""),
                [LowerInputKey] = Field(LowerInputKey, EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Mandatory, ""),
            };

        protected sealed override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
            SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.IPicture, ""));
    }

    public interface IMixture : IEffect
    {
        /// <summary>
        /// Composite multiple layers (each with position, rotation, and opacity) onto an optional base picture in one pass.
        /// </summary>
        IPicture Mix(IPicture? basePicture, IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode targetPPB, int targetWidth, int targetHeight);

        /// <summary>
        /// Composite multiple layers (each with position, rotation, and opacity) onto a transparent canvas in one pass.
        /// </summary>
        IPicture Mix(IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode targetPPB, int targetWidth, int targetHeight)
            => Mix(null, layers, targetPPB, targetWidth, targetHeight);

        /// <summary>
        /// Mix the base picture and the top picture which in same size to produce a new picture.
        /// </summary>
        IPicture Mix(IPicture basePicture, IPicture topPicture, IPicture.PicturePixelMode targetPPB)
            => Mix(basePicture, [new MixtureLayer(topPicture, new ClipPositionTuple(0, 0, basePicture.Width, basePicture.Height, false))], targetPPB, basePicture.Width, basePicture.Height);

        /// <summary>
        /// Mix the base picture and the top picture which in the specific position and size to produce a new picture.
        /// </summary>
        IPicture Mix(IPicture basePicture, IPicture topPicture, IPicture.PicturePixelMode targetPPB, int topStartX, int topStartY, int targetWidth, int targetHeight)
            => Mix(basePicture, [new MixtureLayer(topPicture, new ClipPositionTuple(topStartX, topStartY, topPicture.Width, topPicture.Height, false))], targetPPB, targetWidth, targetHeight);

        bool IEffect.Enabled { get => false; set { } }
        int IEffect.RelativeWidth { get => -1; set { } }
        int IEffect.RelativeHeight { get => -1; set { } }
        int IEffect.Index { get => int.MaxValue; set { } }
        EffectType IEffect.TypeOfEffect => EffectType.MixtureProvider;
    }
}
