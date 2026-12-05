using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace projectFrameCut.AndroidWorkerLauncher;

internal static class LauncherBundle
{
    internal static Dictionary<string, byte[]> ReadMatchingAssemblies(Dictionary<string, string> signedFiles, string entryAssembly)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (Environment.ProcessPath is not { } executable) return result;

        try
        {
            using var file = File.OpenRead(executable);
            using var reader = new BinaryReader(file);
            var header = FindHeader(file);
            if (header <= 0 || header > file.Length - 12) return result;

            // .NET single-file bundle header and file entries, format 6.0.
            file.Position = header;
            if (reader.ReadUInt32() != 6 || reader.ReadUInt32() != 0) return result;
            var count = reader.ReadInt32();
            _ = reader.ReadString(); // Bundle ID
            file.Position += 40; // deps and runtimeconfig locations, then flags
            if (count < 0 || count > (file.Length - file.Position) / 26) return result;

            for (var i = 0; i < count; i++)
            {
                var offset = reader.ReadInt64();
                var size = reader.ReadInt64();
                var compressedSize = reader.ReadInt64();
                var type = reader.ReadByte();
                var name = reader.ReadString();
                if (type != 1 || name == entryAssembly || !signedFiles.TryGetValue(name, out var digest))
                    continue;

                var storedSize = compressedSize == 0 ? size : compressedSize;
                if (offset < 0 || offset >= header || size is <= 0 or > int.MaxValue ||
                    storedSize is <= 0 or > int.MaxValue || storedSize > header - offset)
                    throw new InvalidDataException($"Invalid launcher bundle entry: {name}");

                var next = file.Position;
                file.Position = offset;
                var data = new byte[(int)size];
                if (compressedSize == 0)
                    file.ReadExactly(data);
                else
                {
                    var compressed = new byte[(int)compressedSize];
                    file.ReadExactly(compressed);
                    using var source = new MemoryStream(compressed, writable: false);
                    using var inflated = new DeflateStream(source, CompressionMode.Decompress);
                    inflated.ReadExactly(data);
                }
                file.Position = next;
                if (Convert.ToHexString(SHA256.HashData(data)) == digest)
                    result.Add(name, data);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            result.Clear();
            Console.Error.WriteLine($"Could not read embedded Android worker assemblies: {ex.Message}");
        }
        return result;
    }

    private static long FindHeader(Stream file)
    {
        var marker = Convert.FromHexString("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae");
        var buffer = new byte[64 * 1024];
        var carried = 0;
        while (true)
        {
            var read = file.ReadAtLeast(buffer.AsSpan(carried), buffer.Length - carried, throwOnEndOfStream: false);
            if (read == 0) return 0;

            var chunk = buffer.AsSpan(0, carried + read);
            var index = chunk.IndexOf(marker.AsSpan());
            if (index >= sizeof(long))
                return BinaryPrimitives.ReadInt64LittleEndian(chunk[(index - sizeof(long))..]);

            carried = Math.Min(chunk.Length, marker.Length + sizeof(long) - 1);
            chunk[^carried..].CopyTo(buffer);
        }
    }
}
