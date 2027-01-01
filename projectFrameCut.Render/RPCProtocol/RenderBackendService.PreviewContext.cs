using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.Rendering;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    /// <summary>
    /// <see cref="IRenderContext"/> implementation registered on the Render RPC server during
    /// single-frame preview operations (timeline frame preview, clip preview, and render-output preview)
    /// so effects such as <c>RenderContextFramesSource</c> and <c>RenderContextAudioSource</c> can
    /// access the preview rendering environment via <see cref="IRenderContext.Current"/>.
    /// </summary>
    private sealed class PreviewRenderContext : IRenderContext
    {
        private readonly RenderBackendService _owner;
        private readonly BackendSession _session;
        private readonly IClip[] _visualClips;
        private readonly int _projectWidth;
        private readonly int _projectHeight;
        private readonly IPicture.PicturePixelMode _pixelMode;
        private readonly uint _currentFrame;
        private readonly CancellationToken _operationToken;
        private readonly Lock _activeFramesGate = new();
        private readonly HashSet<uint> _activeFrames = [];
        private IAudioSource? _composedAudio;

        public PreviewRenderContext(
            RenderBackendService owner,
            BackendSession session,
            IClip[] visualClips,
            uint currentFrame,
            int targetWidth,
            int targetHeight,
            int projectWidth,
            int projectHeight,
            IPicture.PicturePixelMode pixelMode,
            CancellationToken operationToken)
        {
            _owner = owner;
            _session = session;
            _visualClips = visualClips;
            _currentFrame = currentFrame;
            TargetWidth = Math.Max(1, targetWidth);
            TargetHeight = Math.Max(1, targetHeight);
            _projectWidth = Math.Max(1, projectWidth);
            _projectHeight = Math.Max(1, projectHeight);
            _pixelMode = pixelMode;
            _operationToken = operationToken;
            _activeFrames.Add(currentFrame);
        }

        public double Progress => _session.Duration > 0
            ? Math.Clamp((double)_currentFrame / _session.Duration, 0d, 1d)
            : 0d;

        public IClip[] Clips => _visualClips;

        public IAudioSource ComposedAudio =>
            _composedAudio ??= new AudioSampleSourceAdapter(_session.AudioSamples, _operationToken);

        public int TargetWidth { get; }

        public int TargetHeight { get; }

        public double TargetSecondPerFrame => 1d / Math.Max(1, _session.FrameRate);

        public IPicture? RenderSpecificFrame(uint frameIndex, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_operationToken, token);
            var effectiveToken = linked.Token;
            effectiveToken.ThrowIfCancellationRequested();

            if (frameIndex >= _session.Duration)
                return null;

            lock (_activeFramesGate)
            {
                if (!_activeFrames.Add(frameIndex))
                    return null;
            }

            var previousContext = IRenderContext.Current;
            IRenderContext.Current = this;
            try
            {
                _owner.InitializePreviewClips(_visualClips, _pixelMode, frameIndex, effectiveToken);
                var layers = Timeline.GetFramesInOneFrame(
                    _visualClips,
                    frameIndex,
                    TargetWidth,
                    TargetHeight,
                    _pixelMode,
                    projectRelativeWidth: _projectWidth,
                    projectRelativeHeight: _projectHeight,
                    initializeClips: false);
                return Timeline.MixtureLayers(
                    layers,
                    frameIndex,
                    TargetWidth,
                    TargetHeight,
                    (int)_pixelMode,
                    autoCenterImplicitClip: true,
                    projectRelativeWidth: _projectWidth,
                    projectRelativeHeight: _projectHeight,
                    disposeIntermediateFrames: true,
                    cancellationToken: effectiveToken);
            }
            finally
            {
                IRenderContext.Current = previousContext;
                lock (_activeFramesGate)
                {
                    _activeFrames.Remove(frameIndex);
                }
            }
        }

        public Scope Enter() => new(this);

        public readonly struct Scope : IDisposable
        {
            private readonly IRenderContext? _previous;
            private readonly bool _active;

            public Scope(IRenderContext context)
            {
                _previous = IRenderContext.Current;
                _active = true;
                IRenderContext.Current = context;
            }

            public void Dispose()
            {
                if (_active)
                    IRenderContext.Current = _previous;
            }
        }
    }
}
