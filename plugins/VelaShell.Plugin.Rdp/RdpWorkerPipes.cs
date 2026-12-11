using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using VelaShell.Rdp;

namespace VelaShell.Plugin.Rdp;

internal static class RdpWorkerPipes
{
    internal static string Name() => "vela-rdp-" + Guid.NewGuid().ToString("N");
    internal static NamedPipeServerStream Server(string name) => new(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    internal static async Task AcceptAsync(NamedPipeServerStream pipe, byte[] token, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            byte[] received = new byte[32];
            try
            {
                await pipe.ReadExactlyAsync(received, deadline.Token).ConfigureAwait(false);
                if (token.Length == 32 && CryptographicOperations.FixedTimeEquals(received, token)) { return; }
            }
            catch (IOException) { }
            pipe.Disconnect();
        }
    }

    internal static async Task<NamedPipeClientStream> ConnectAsync(string name, byte[] token, CancellationToken cancellationToken)
    {
        if (!name.StartsWith("vela-rdp-", StringComparison.Ordinal) || name.Length != 41 || token.Length != 32)
        {
            throw new InvalidDataException("Invalid RDP worker pipe descriptor.");
        }
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(15000, cancellationToken).ConfigureAwait(false);
            await pipe.WriteAsync(token, cancellationToken).ConfigureAwait(false);
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal static void Validate(int width, int height, RdpFrameRegion region)
    {
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || region.X < 0 || region.Y < 0 ||
            region.Width <= 0 || region.Height <= 0 || region.Width > width || region.Height > height ||
            region.X > width - region.Width || region.Y > height - region.Height)
        {
            throw new InvalidDataException("Invalid RDP worker frame dimensions.");
        }
    }

    internal static async Task WriteFrameAsync(Stream pipe, int width, int height, RdpFrameRegion region,
        byte[] pixels, CancellationToken cancellationToken)
    {
        Validate(width, height, region);
        if (pixels.Length != checked(width * height * 4)) { throw new InvalidDataException("Invalid RDP worker surface length."); }
        byte[] header = new byte[28];
        int[] values = [0x31504452, width, height, region.X, region.Y, region.Width, region.Height];
        for (int i = 0; i < values.Length; i++) { BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(i * 4), values[i]); }
        await pipe.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        int length = checked(region.Width * region.Height * 4);
        if (region.Width == width)
        {
            await pipe.WriteAsync(pixels.AsMemory(region.Y * width * 4, length), cancellationToken).ConfigureAwait(false);
            return;
        }
        byte[] packed = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            for (int row = 0; row < region.Height; row++)
            {
                pixels.AsSpan(((region.Y + row) * width + region.X) * 4, region.Width * 4)
                    .CopyTo(packed.AsSpan(row * region.Width * 4, region.Width * 4));
            }
            await pipe.WriteAsync(packed.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(packed); }
    }

    internal static Task<(int Width, int Height, RdpFrameRegion Region, byte[] Pixels)> ReadFrameAsync(Stream pipe, CancellationToken cancellationToken) =>
        ReadFrameAsync(pipe, null, cancellationToken);

    internal static async Task<(int Width, int Height, RdpFrameRegion Region, byte[] Pixels)> ReadFrameAsync(Stream pipe, byte[]? buffer, CancellationToken cancellationToken)
    {
        byte[] header = new byte[28];
        await pipe.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int Read(int offset) => BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset));
        if (Read(0) != 0x31504452) { throw new InvalidDataException("Invalid RDP worker frame version."); }
        int width = Read(4), height = Read(8);
        var region = new RdpFrameRegion(Read(12), Read(16), Read(20), Read(24));
        Validate(width, height, region);
        int length = checked(region.Width * region.Height * 4);
        byte[] pixels = buffer is not null && buffer.Length >= length ? buffer : new byte[length];
        await pipe.ReadExactlyAsync(pixels.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        return (width, height, region, pixels);
    }
}
