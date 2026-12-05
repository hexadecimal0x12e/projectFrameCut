#if ANDROID || HEADLESS
using projectFrameCut.Render.PreviewAudio;
using System.Security.Cryptography;

namespace projectFrameCut.Services;

internal enum AndroidPreviewAudioCommand { Initialize, Write, Start, Pause, Resume, Flush, SetVolume, GetClock }

internal sealed record AndroidPreviewAudioRequest(AndroidPreviewAudioCommand Command,
    PreviewAudioFormat Format = default, int SampleCount = 0, float Volume = 1);

internal sealed record AndroidPreviewAudioReply(PreviewAudioSinkClock Clock);

internal static class AndroidPreviewAudioProtocol
{
    internal const string PortName = "preview-audio";
    internal const int MaxPacketSamples = 8192;

    internal static byte[] GetKey(string workerToken) =>
        HMACSHA256.HashData(Convert.FromHexString(workerToken), "projectFrameCut:preview-audio"u8);
}
#endif
