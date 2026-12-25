using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PersonalTv.Tuner;

/// <summary>
/// The last moments of a channel, in memory. One connection to the provider writes, and everybody who watches reads at
/// their own pace.
/// </summary>
/// <remarks>
/// Jellyfin's own way writes the whole evening to the disk, which is several gigabytes for a film. This always takes the
/// same small space. Whoever falls too far behind goes on with a newer moment.
/// </remarks>
internal sealed class LiveBuffer
{
    /// <summary>Everything in a transport stream comes in packets of this size, which begin with <see cref="Sync"/>.</summary>
    internal const int Packet = 188;
    private const byte Sync = 0x47;

    private readonly byte[] _ring;
    private readonly int _headStart;
    private readonly object _turn = new();
    private long _written;
    private bool _isOver;
    private TaskCompletionSource _news = NewSignal();

    /// <summary>Initializes a new instance of the <see cref="LiveBuffer"/> class.</summary>
    /// <param name="size">How many bytes are kept.</param>
    /// <param name="headStart">How many of them somebody new gets at once, so that the picture comes quickly.</param>
    public LiveBuffer(int size = 32 * 1024 * 1024, int headStart = 2 * 1024 * 1024)
    {
        _ring = new byte[size];
        _headStart = Math.Min(headStart, size / 2);
    }

    /// <summary>Gets how much came in so far.</summary>
    public long Written
    {
        get
        {
            lock (_turn)
            {
                return _written;
            }
        }
    }

    /// <summary>Adds what came from the provider.</summary>
    public void Write(ReadOnlySpan<byte> bytes)
    {
        TaskCompletionSource news;
        lock (_turn)
        {
            if (bytes.Length > _ring.Length)
            {
                _written += bytes.Length - _ring.Length;
                bytes = bytes[^_ring.Length..];
            }

            var place = (int)(_written % _ring.Length);
            var first = Math.Min(bytes.Length, _ring.Length - place);
            bytes[..first].CopyTo(_ring.AsSpan(place));
            bytes[first..].CopyTo(_ring);
            _written += bytes.Length;
            news = _news;
            _news = NewSignal();
        }

        news.TrySetResult();
    }

    /// <summary>Nothing more will come. Readers get what is left, and then the end.</summary>
    public void End()
    {
        TaskCompletionSource news;
        lock (_turn)
        {
            _isOver = true;
            news = _news;
        }

        news.TrySetResult();
    }

    /// <summary>For somebody who begins to watch.</summary>
    public Stream NewReader()
    {
        lock (_turn)
        {
            return new Reader(this, PacketAtOrAfter(Math.Max(0, _written - _headStart)));
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Copies what is there.</summary>
    /// <returns>How much it was. Zero means the end, and null that nothing new is there yet.</returns>
    private int? Read(ref long position, Span<byte> target, out Task news)
    {
        lock (_turn)
        {
            news = _news.Task;
            if (position < _written - _ring.Length)
            {
                position = PacketAtOrAfter(_written - _headStart);
            }

            var count = (int)Math.Min(target.Length, _written - position);
            if (count == 0)
            {
                return _isOver || target.Length == 0 ? 0 : null;
            }

            var place = (int)(position % _ring.Length);
            var first = Math.Min(count, _ring.Length - place);
            _ring.AsSpan(place, first).CopyTo(target);
            _ring.AsSpan(0, count - first).CopyTo(target[first..]);
            position += count;
            return count;
        }
    }

    /// <summary>
    /// Finds where a packet begins. Three of them in a row are proof enough. If the channel is something else, it begins
    /// where it was asked to.
    /// </summary>
    private long PacketAtOrAfter(long position)
    {
        for (var start = position; start < position + Packet && start + (2 * Packet) < _written; start++)
        {
            if (At(start) == Sync && At(start + Packet) == Sync && At(start + (2 * Packet)) == Sync)
            {
                return start;
            }
        }

        return position;

        byte At(long index) => _ring[index % _ring.Length];
    }

    private sealed class Reader(LiveBuffer buffer, long position) : Stream
    {
        private long _position = position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (buffer.Read(ref _position, target.Span, out var news) is { } count)
                {
                    return count;
                }

                await news.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override Task<int> ReadAsync(byte[] target, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(target.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(Span<byte> target)
        {
            while (true)
            {
                if (buffer.Read(ref _position, target, out var news) is { } count)
                {
                    return count;
                }

                news.GetAwaiter().GetResult();
            }
        }

        public override int Read(byte[] target, int offset, int count) => Read(target.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] source, int offset, int count) => throw new NotSupportedException();
    }
}
