using System.Collections.Concurrent;

namespace Kitchen.Api;

/// <summary>
/// A file in memory, in small pieces that are taken up only as it arrives. Dispose of it, and the next file uses them again.
/// So there are never more pieces than <see cref="InHand"/> allows. Left to .NET, those of files that are done with stay for
/// a while, and with little memory it runs out.
/// </summary>
public sealed class Pieces : Stream
{
    private const int PieceSize = 64 * 1024;

    private static readonly ConcurrentStack<byte[]> Spare = [];

    private readonly List<byte[]> pieces = [];
    private long length, position;

    /// <summary>Reads what comes, and stops soon after it is over the most, in bytes.</summary>
    public static async Task<Pieces> Receive(Stream from, long most, CancellationToken cancel)
    {
        var file = new Pieces();
        try
        {
            while (file.length <= most)
            {
                var piece = Spare.TryPop(out var spare) ? spare : new byte[PieceSize];
                file.pieces.Add(piece);
                var read = await from.ReadAtLeastAsync(piece, piece.Length, throwOnEndOfStream: false, cancel);
                file.length += read;
                if (read < piece.Length) break;
            }
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Once only, and then there is nothing left to read, because another file may have them.
        length = 0;
        if (pieces.Count > 0) Spare.PushRange([.. pieces]);
        pieces.Clear();
        base.Dispose(disposing);
    }

    public override int Read(Span<byte> to)
    {
        var left = length - position;
        if (left <= 0) return 0;
        var (piece, start) = Math.DivRem(position, PieceSize);
        var read = (int)Math.Min(Math.Min(left, PieceSize - start), to.Length);
        pieces[(int)piece].AsSpan((int)start, read).CopyTo(to);
        position += read;
        return read;
    }

    public override int Read(byte[] to, int offset, int count) => Read(to.AsSpan(offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> to, CancellationToken cancel = default) => new(Read(to.Span));

    public override Task<int> ReadAsync(byte[] to, int offset, int count, CancellationToken cancel) => Task.FromResult(Read(to, offset, count));

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => position;
        set => position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override long Seek(long offset, SeekOrigin from) => Position = offset + from switch
    {
        SeekOrigin.Current => position,
        SeekOrigin.End => length,
        _ => 0,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] from, int offset, int count) => throw new NotSupportedException();
}
