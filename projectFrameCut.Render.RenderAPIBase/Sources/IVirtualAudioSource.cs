using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.Sources
{
    /// <summary>
    /// A procedural audio source that generates PCM samples on demand.
    /// </summary>
    public interface IVirtualAudioSource : IDisposable, IExtensibleObject
    {
        public bool IsDeterministic { get; }

        /// <summary>
        /// Whether the samples generated for the same index are invariant across frames.
        /// Per-frame procedural sources should keep the default <see langword="false"/>.
        /// </summary>
        public bool IsFrameIndependent => false;

        IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields =>
            new Dictionary<string, ClipArgumentFieldDescriptor>();

        void Init(int samplePerSecond, int channelCount, uint targetDuration, IReadOnlyDictionary<string, object> arguments) =>
            Init(samplePerSecond, channelCount, targetDuration);

        IAudioSamples Generate(uint startIndex, int sampleCount, IReadOnlyDictionary<string, object> arguments) =>
            Generate(startIndex, sampleCount);

        /// <summary>
        /// Initialize the virtual audio source.
        /// </summary>
        /// <param name="samplePerSecond">Sample rate of the generated samples.</param>
        /// <param name="channelCount">Number of channels of the generated samples.</param>
        /// <param name="targetDuration">The expected duration of the source, in samples.</param>
        public void Init(int samplePerSecond, int channelCount, uint targetDuration);

        /// <summary>
        /// Generate samples starting from <paramref name="startIndex"/>.
        /// </summary>
        /// <param name="startIndex">The starting sample index.</param>
        /// <param name="sampleCount">The number of samples per channel to generate.</param>
        public IAudioSamples Generate(uint startIndex, int sampleCount);
    }
}
