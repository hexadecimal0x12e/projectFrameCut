using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;

namespace projectFrameCut.UI.Tests;

/// <summary>
/// Generates self-contained PNG, WAV, and SRT media files in temporary test directories.
/// </summary>
internal static class TestMediaBuilder
{
    public static string CreatePngImage(string directory, string fileName = "test_image.png", int width = 320, int height = 180)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int r = (x * 255) / Math.Max(1, width - 1);
                int g = (y * 255) / Math.Max(1, height - 1);
                int b = ((x + y) * 127) / Math.Max(1, width + height - 2);
                bitmap.SetPixel(x, y, System.Drawing.Color.FromArgb(255, r, g, b));
            }
        }

        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        return path;
    }

    public static string CreateWavAudio(string directory, string fileName = "test_tone.wav", double durationSeconds = 1.0, int sampleRate = 48000)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        const short channels = 2;
        const short bitsPerSample = 16;
        int frameCount = Math.Max(1, (int)Math.Round(durationSeconds * sampleRate));
        int blockAlign = channels * (bitsPerSample / 8);
        int byteRate = sampleRate * blockAlign;
        int dataSize = frameCount * blockAlign;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        Span<byte> header = stackalloc byte[44];
        "RIFF"u8.CopyTo(header[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], 36 + dataSize);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header[22..24], channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..32], byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..34], (short)blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..36], bitsPerSample);
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..44], dataSize);
        fs.Write(header);

        var buffer = new byte[dataSize];
        for (int i = 0; i < frameCount; i++)
        {
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 8000);
            int offset = i * blockAlign;
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset, 2), sample);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset + 2, 2), sample);
        }

        fs.Write(buffer);
        return path;
    }

    public static string CreateSrtSubtitle(string directory, string fileName = "test_subtitles.srt")
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        const string content = """
            1
            00:00:00,000 --> 00:00:01,500
            Hello FrameCut Automation

            2
            00:00:01,600 --> 00:00:03,000
            Second Subtitle Cue
            """;
        File.WriteAllText(path, content);
        return path;
    }
}
