using FFmpeg.AutoGen;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System;
using System.IO;

namespace projectFrameCut.Render.EncodeAndDecode
{
    public sealed unsafe class Float32bitAudioDecoder : IAudioSource<float>
    {
        public bool IsDeterministic => true;

        private readonly string _path;
        private readonly Lock _gate = new();
        private AVFormatContext* _fmt = null;
        private AVCodecContext* _codec = null;
        private SwrContext* _swr = null;
        private AVPacket* _pkt = null;
        private AVFrame* _frm = null;
        private int _audioStreamIndex = -1;
        private bool _isDisposed = false;
        private float[][]? _window;
        private long _windowStart = -1;
        private int _windowCount;
        private float* _decoded;
        private int _decodedCapacity;
        private long _decodedStart;
        private int _decodedCount;
        private long? _nextSample;
        private long? _endSample;
        private bool _fromStart = true;
        private bool _draining;

        public bool Disposed => _isDisposed;

        public uint Duration { get; private set; }
        public double? DurationSeconds { get; private set; }

        public string[] PreferredExtension => new[] { ".mp3", ".wav", ".m4a", ".flac", ".aac" };

        public int ChannelCount { get; private set; }

        public int SamplePerSecond { get; private set; }

        public Float32bitAudioDecoder(string path)
        {
            _path = path;
            Initialize();
        }

        public IAudioSource<float> CreateNew(string newSource) => new Float32bitAudioDecoder(newSource);


        public void Initialize()
        {
            if (string.IsNullOrEmpty(_path)) return;

            // Check if file exists first
            if (!File.Exists(_path))
            {
                throw new FileNotFoundException($"Audio file not found: {_path}");
            }

            _fmt = ffmpeg.avformat_alloc_context();
            fixed (AVFormatContext** fmtPtr = &_fmt)
            {
                int err = ffmpeg.avformat_open_input(fmtPtr, _path, null, null);
                if (err != 0)
                {
                    var errMsg = FFmpegHelper.GetErrorString(err);
                    throw new InvalidOperationException($"Could not open audio file '{_path}': {errMsg} (error code: {err})");
                }
            }

            if (ffmpeg.avformat_find_stream_info(_fmt, null) < 0)
            {
                throw new InvalidDataException($"Could not find stream information in '{_path}'.");
            }

            _audioStreamIndex = ffmpeg.av_find_best_stream(_fmt, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (_audioStreamIndex < 0)
            {
                throw new InvalidDataException($"No audio stream found in '{_path}'.");
            }

            AVStream* stream = _fmt->streams[_audioStreamIndex];
            AVCodec* codec = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
            if (codec == null)
            {
                throw new NotSupportedException($"Audio codec (id: {stream->codecpar->codec_id}) is not supported. Make sure FFmpeg is compiled with the required decoder.");
            }

            _codec = ffmpeg.avcodec_alloc_context3(codec);
            ffmpeg.avcodec_parameters_to_context(_codec, stream->codecpar);
            _codec->pkt_timebase = stream->time_base;
            if (ffmpeg.avcodec_open2(_codec, codec, null) < 0)
            {
                throw new InvalidOperationException("Could not open audio codec.");
            }

            _pkt = ffmpeg.av_packet_alloc();
            _frm = ffmpeg.av_frame_alloc();

            int streamChannels = stream->codecpar->ch_layout.nb_channels;
            ChannelCount = streamChannels > 0 ? streamChannels : (_codec->ch_layout.nb_channels > 0 ? _codec->ch_layout.nb_channels : 2);

            int streamSampleRate = stream->codecpar->sample_rate;
            SamplePerSecond = streamSampleRate > 0 ? streamSampleRate : (_codec->sample_rate > 0 ? _codec->sample_rate : 44100);

            double seconds = stream->duration * ffmpeg.av_q2d(stream->time_base);
            DurationSeconds = double.IsFinite(seconds) && seconds >= 0 ? seconds : null;
            Duration = DurationSeconds.HasValue ? (uint)Math.Min(uint.MaxValue, DurationSeconds.Value) : uint.MaxValue;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_isDisposed) return;
                if (_frm != null) { fixed (AVFrame** p = &_frm) ffmpeg.av_frame_free(p); }
                if (_pkt != null) { fixed (AVPacket** p = &_pkt) ffmpeg.av_packet_free(p); }
                if (_codec != null) { fixed (AVCodecContext** p = &_codec) ffmpeg.avcodec_free_context(p); }
                if (_fmt != null) { fixed (AVFormatContext** p = &_fmt) ffmpeg.avformat_close_input(p); }
                if (_swr != null) { fixed (SwrContext** p = &_swr) ffmpeg.swr_free(p); }
                ffmpeg.av_free(_decoded);
                _window = null;
                _isDisposed = true;
            }
        }

        public IAudioSamples<float> GetSample(uint startIndex, long count)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                if (count < 0 || count > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(count));

                int channels = ChannelCount > 0 ? ChannelCount : 2;
                var result = new float[channels][];
                for (int c = 0; c < channels; c++) result[c] = new float[(int)count];

                int copied = 0;
                while (copied < count && SamplePerSecond > 0)
                {
                    long position = (long)startIndex + copied;
                    long windowStart = position / SamplePerSecond * SamplePerSecond;
                    if (_windowStart != windowStart) FillWindow(windowStart);
                    int offset = (int)(position - windowStart);
                    if (offset >= _windowCount) break;
                    int length = Math.Min((int)count - copied, _windowCount - offset);
                    for (int c = 0; c < channels; c++)
                        _window![c].AsSpan(offset, length).CopyTo(result[c].AsSpan(copied));
                    copied += length;
                }

                if (copied != count)
                    for (int c = 0; c < channels; c++) Array.Resize(ref result[c], copied);

                return channels == 2
                    ? new FloatStereoAudioSamples { Left = result[0], Right = result[1], SampleCount = copied, SamplePerSecond = SamplePerSecond }
                    : new FloatAudioSamples { Channels = result, SampleCount = copied, SamplePerSecond = SamplePerSecond };
            }
        }

        private void FillWindow(long start)
        {
            if (_endSample is { } last && start >= last)
            {
                _windowStart = start;
                _windowCount = 0;
                return;
            }

            if (_window is null)
            {
                _window = new float[ChannelCount][];
                for (int c = 0; c < ChannelCount; c++) _window[c] = new float[SamplePerSecond];
            }
            else
            {
                foreach (var channel in _window) channel.AsSpan().Clear();
            }
            _windowStart = -1;

            if (_nextSample is { } next ? start < _decodedStart || start - next > SamplePerSecond : start > SamplePerSecond)
                Seek(start);

            long end = start + SamplePerSecond;
            long position = start;
            while (position < end)
            {
                if (_decodedCount == 0 || position >= _decodedStart + _decodedCount)
                {
                    if (!DecodeFrame(position)) break;
                    continue;
                }

                // Keep the unused part of each decoded frame for the next window.
                position = Math.Min(end, Math.Max(position, _decodedStart));
                if (position == end) break;
                int length = (int)(Math.Min(end, _decodedStart + _decodedCount) - position);
                int offset = (int)(position - _decodedStart);
                for (int c = 0; c < ChannelCount; c++)
                    new ReadOnlySpan<float>(_decoded + c * _decodedCapacity + offset, length)
                        .CopyTo(_window[c].AsSpan((int)(position - start)));
                position += length;
            }
            _windowCount = (int)(position - start);
            _windowStart = start;
        }

        private void Seek(long sample)
        {
            AVStream* stream = _fmt->streams[_audioStreamIndex];
            long origin = stream->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : stream->start_time;
            var sampleTimeBase = new AVRational { num = 1, den = SamplePerSecond };
            // Give compressed codecs preroll before the first sample we need.
            long seekSample = Math.Max(0, sample - SamplePerSecond);
            long timestamp = seekSample == 0 ? Math.Min(0, origin)
                : origin + ffmpeg.av_rescale_q(seekSample, sampleTimeBase, stream->time_base);
            int result = ffmpeg.av_seek_frame(_fmt, _audioStreamIndex, timestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
            if (result < 0)
            {
                seekSample = 0;
                result = ffmpeg.av_seek_frame(_fmt, _audioStreamIndex, origin, ffmpeg.AVSEEK_FLAG_BACKWARD);
            }
            FFmpegHelper.Throw(result, "seek audio");
            ffmpeg.avcodec_flush_buffers(_codec);
            if (_swr != null) { fixed (SwrContext** p = &_swr) ffmpeg.swr_free(p); }
            _fromStart = seekSample == 0;
            _draining = false;
            _decodedCount = 0;
            _nextSample = null;
        }

        private bool DecodeFrame(long requestedStart)
        {
            while (true)
            {
                int result = ffmpeg.avcodec_receive_frame(_codec, _frm);
                if (result == 0)
                {
                    if (_nextSample is null)
                    {
                        AVStream* stream = _fmt->streams[_audioStreamIndex];
                        long timestamp = _frm->best_effort_timestamp;
                        long origin = stream->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : stream->start_time;
                        long first = timestamp == ffmpeg.AV_NOPTS_VALUE ? 0 : ffmpeg.av_rescale_q(timestamp - origin,
                            stream->time_base, new AVRational { num = 1, den = SamplePerSecond });
                        if (!_fromStart && (timestamp == ffmpeg.AV_NOPTS_VALUE || first > requestedStart))
                        {
                            Seek(0);
                            continue;
                        }
                        _nextSample = first;
                    }

                    if (_swr == null)
                    {
                        AVChannelLayout output;
                        ffmpeg.av_channel_layout_default(&output, ChannelCount);
                        SwrContext* swr = null;
                        int setup = ffmpeg.swr_alloc_set_opts2(&swr, &output, AVSampleFormat.AV_SAMPLE_FMT_FLTP,
                            SamplePerSecond, &_frm->ch_layout, (AVSampleFormat)_frm->format,
                            _frm->sample_rate > 0 ? _frm->sample_rate : SamplePerSecond, 0, null);
                        ffmpeg.av_channel_layout_uninit(&output);
                        _swr = swr;
                        FFmpegHelper.Throw(setup, "configure audio conversion");
                        result = ffmpeg.swr_init(_swr);
                        if (result < 0)
                        {
                            fixed (SwrContext** p = &_swr) ffmpeg.swr_free(p);
                            FFmpegHelper.Throw(result, "initialize audio conversion");
                        }
                    }
                    if (ConvertFrame(_frm->extended_data, _frm->nb_samples)) return true;
                    continue;
                }
                if (result == ffmpeg.AVERROR_EOF)
                {
                    if (_swr != null && ConvertFrame(null, 0)) return true;
                    _endSample = _nextSample;
                    return false;
                }
                if (result != ffmpeg.AVERROR(ffmpeg.EAGAIN)) FFmpegHelper.Throw(result, "decode audio frame");
                if (_draining) return false;

                while (true)
                {
                    result = ffmpeg.av_read_frame(_fmt, _pkt);
                    if (result == ffmpeg.AVERROR_EOF)
                    {
                        _draining = true;
                        result = ffmpeg.avcodec_send_packet(_codec, null);
                        if (result != ffmpeg.AVERROR_EOF) FFmpegHelper.Throw(result, "drain audio decoder");
                        break;
                    }
                    FFmpegHelper.Throw(result, "read audio packet");
                    if (_pkt->stream_index != _audioStreamIndex)
                    {
                        ffmpeg.av_packet_unref(_pkt);
                        continue;
                    }

                    result = ffmpeg.avcodec_send_packet(_codec, _pkt);
                    ffmpeg.av_packet_unref(_pkt);
                    FFmpegHelper.Throw(result, "send audio packet");
                    break;
                }
            }
        }

        private bool ConvertFrame(byte** input, int samples)
        {
            int capacity = ffmpeg.swr_get_out_samples(_swr, samples);
            FFmpegHelper.Throw(capacity, "get audio conversion capacity");
            if (capacity == 0) return false;
            if (capacity > _decodedCapacity)
            {
                var decoded = (float*)ffmpeg.av_malloc(checked((ulong)capacity * (ulong)ChannelCount * sizeof(float)));
                if (decoded == null) throw new OutOfMemoryException();
                ffmpeg.av_free(_decoded);
                _decoded = decoded;
                _decodedCapacity = capacity;
            }
            byte** planes = stackalloc byte*[ChannelCount];
            for (int c = 0; c < ChannelCount; c++) planes[c] = (byte*)(_decoded + c * _decodedCapacity);
            _decodedCount = ffmpeg.swr_convert(_swr, planes, _decodedCapacity, input, samples);
            FFmpegHelper.Throw(_decodedCount, "convert audio samples");
            _decodedStart = _nextSample!.Value;
            _nextSample = _decodedStart + _decodedCount;
            return _decodedCount > 0;
        }

        public float GetSingleSample(uint index)
        {
            var samples = GetSample(index, 1);
            var left = samples.GetSamples(0);
            if (left.Length == 0)
            {
                throw new IndexOutOfRangeException($"No sample available at index {index}.");
            }

            return left[0];
        }
    }
}
