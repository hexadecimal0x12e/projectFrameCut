using projectFrameCut.Render.Contracts;
using System.Runtime.InteropServices;

namespace projectFrameCut.ExternalSourceExample;

public sealed class ExampleMaskSourceProvider : IExternalMaskSourceProvider
{
    public IReadOnlyList<ExternalMaskSourceDescriptor> MaskSources { get; } = [new()
    {
        IsDeterministic = true, SourceId = "invert", Name = "Example invert mask", Fields = [new()
        {
            Id = "Enabled", FieldType = 1UL << 8, DefaultValue = "true",
        }],
    }];

    public ValueTask<ExternalVideoFrame> ProcessMaskAsync(ExternalMaskSourceProcessRequest request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Source.SourceId != "invert") throw new ArgumentException("Unknown mask source.");
        var frame = RenderRpcSerializer.Clone(request.Backdrop);
        if (request.Arguments.TryGetValue("Enabled", out var enabled) && !enabled.BooleanValue) return ValueTask.FromResult(frame);
        int width = frame.Width;
        if (frame.UsesFloat16)
        {
            var red = MemoryMarshal.Cast<byte, Half>(frame.Red.AsSpan());
            var green = MemoryMarshal.Cast<byte, Half>(frame.Green.AsSpan());
            var blue = MemoryMarshal.Cast<byte, Half>(frame.Blue.AsSpan());
            for (int y = 0; y < frame.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = y * width; i < (y + 1) * width; i++)
                {
                    red[i] = Half.One - red[i];
                    green[i] = Half.One - green[i];
                    blue[i] = Half.One - blue[i];
                }
            }
        }
        else if (frame.BitsPerChannel == 8)
        {
            for (int y = 0; y < frame.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = y * width; i < (y + 1) * width; i++)
                {
                    frame.Red[i] = (byte)(byte.MaxValue - frame.Red[i]);
                    frame.Green[i] = (byte)(byte.MaxValue - frame.Green[i]);
                    frame.Blue[i] = (byte)(byte.MaxValue - frame.Blue[i]);
                }
            }
        }
        else
        {
            var red = MemoryMarshal.Cast<byte, ushort>(frame.Red.AsSpan());
            var green = MemoryMarshal.Cast<byte, ushort>(frame.Green.AsSpan());
            var blue = MemoryMarshal.Cast<byte, ushort>(frame.Blue.AsSpan());
            for (int y = 0; y < frame.Height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = y * width; i < (y + 1) * width; i++)
                {
                    red[i] = (ushort)(ushort.MaxValue - red[i]);
                    green[i] = (ushort)(ushort.MaxValue - green[i]);
                    blue[i] = (ushort)(ushort.MaxValue - blue[i]);
                }
            }
        }
        return ValueTask.FromResult(frame);
    }
}
