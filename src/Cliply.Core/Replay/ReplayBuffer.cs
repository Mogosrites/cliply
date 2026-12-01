using System.Runtime.CompilerServices;
using Cliply.Core.Diagnostics;
using Cliply.Core.Media;

namespace Cliply.Core.Replay;

/// <summary>Block of pinned memory holding encoded packet payloads. Reference counted.</summary>
internal sealed class Chunk
{
    public readonly byte[] Data;
    public int Used;
    public int Refs;

    public Chunk(int size) => Data = GC.AllocateUninitializedArray<byte>(size, pinned: true);
}

/// <summary>Recycles fixed-size chunks to avoid GC pressure from ~5 MB/s of encoded data.</summary>
internal sealed class ChunkPool
{
    public const int ChunkSize = 4 * 1024 * 1024;
    private const int MaxIdle = 6;
    private readonly Stack<Chunk> _idle = new();
    private long _allocated;

    public long AllocatedBytes => Interlocked.Read(ref _allocated);

    public Chunk Rent(int minSize)
    {
        if (minSize <= ChunkSize)
        {
            lock (_idle)
            {
                if (_idle.Count > 0)
                {
                    var c = _idle.Pop();
                    c.Used = 0;
                    c.Refs = 0;
                    return c;
                }
            }
        }
        int size = Math.Max(ChunkSize, minSize);
        Interlocked.Add(ref _allocated, size);
        return new Chunk(size);
    }

    public void Return(Chunk chunk)
    {
        // Privacy: footage that left the replay window is really gone, not just unreferenced.
        chunk.Data.AsSpan(0, Math.Min(chunk.Used, chunk.Data.Length)).Clear();
        chunk.Used = 0;
        if (chunk.Data.Length == ChunkSize)
        {
            lock (_idle)
            {
                if (_idle.Count < MaxIdle) { _idle.Push(chunk); return; }
            }
        }
        Interlocked.Add(ref _allocated, -chunk.Data.Length);
    }
}

/// <summary>An encoded packet stored in the replay buffer (payload lives in a shared chunk).</summary>
public sealed class BufferedPacket
{
    public int Stream { get; init; }
    public long Pts { get; init; }
    public long Dts { get; init; }
    public long Duration { get; init; }
    public bool IsKey { get; init; }
    /// <summary>Presentation time on the recording timeline in microseconds.</summary>
    public long TimeUs { get; init; }
    public int Length { get; init; }
    internal Chunk Chunk { get; init; } = null!;
    internal int Offset { get; init; }

    public unsafe byte* Data => (byte*)Unsafe.AsPointer(ref Chunk.Data[Offset]);
    public ReadOnlySpan<byte> Span => new(Chunk.Data, Offset, Length);
}

public readonly record struct ReplayBufferStats(
    long BufferedDurationUs, long Bytes, int VideoPackets, int AudioPackets, long AllocatedBytes, long RetentionUs);

/// <summary>
/// Ring buffer of encoded packets. Keeps exactly the newest keyframe that is at least
/// "retention" old plus everything after it; older GOPs are dropped. Snapshots reference
/// the stored payloads (no copy) and keep them alive until disposed, so saving a clip never
/// blocks or interrupts the encoder.
/// Stream 0 must be the video stream.
/// </summary>
public sealed class ReplayBuffer
{
    private const int Padding = 64; // FFmpeg input padding requirement
    private readonly object _lock = new();
    private readonly ChunkPool _pool = new();
    private readonly List<RingList<BufferedPacket>> _queues = [];
    private readonly RingList<BufferedPacket> _keyframes = new(512);
    private IReadOnlyList<StreamFormat> _streams = [];
    private Chunk? _current;
    private long _bytes;
    private long _retentionUs = 30_000_000;
    private long _maxBytes = 2L * 1024 * 1024 * 1024;
    private long _droppedForMemory;

    public IReadOnlyList<StreamFormat> Streams { get { lock (_lock) return _streams; } }

    /// <summary>Clears the buffer and sets up streams for a new recording session.</summary>
    public void Reset(IReadOnlyList<StreamFormat> streams)
    {
        lock (_lock)
        {
            ClearLocked();
            _streams = streams;
            _queues.Clear();
            foreach (var _ in streams) _queues.Add(new RingList<BufferedPacket>(1024));
        }
    }

    public void Clear()
    {
        lock (_lock) ClearLocked();
    }

    /// <summary>Replaces a stream's format (e.g. once the parameter sets are known).</summary>
    public void UpdateStreamFormat(int index, StreamFormat format)
    {
        lock (_lock)
        {
            if (index < 0 || index >= _streams.Count) return;
            var copy = _streams.ToArray();
            copy[index] = format;
            _streams = copy;
        }
    }

    public void SetRetention(TimeSpan clipLength)
    {
        lock (_lock) _retentionUs = (long)clipLength.TotalMicroseconds;
    }

    public void SetMaxBytes(long bytes)
    {
        lock (_lock) _maxBytes = Math.Max(64L * 1024 * 1024, bytes);
    }

    public unsafe void Add(int stream, byte* data, int size, long pts, long dts, long duration, bool isKey, long timeUs)
    {
        if (size <= 0) return;
        lock (_lock)
        {
            if (stream < 0 || stream >= _queues.Count) return;
            if (stream == 0 && !isKey && _keyframes.Count == 0) return; // a clip can only start at a keyframe

            int needed = size + Padding;
            if (_current == null || _current.Used + needed > _current.Data.Length)
            {
                if (_current != null) Release(_current); // drop the writer reference
                _current = _pool.Rent(needed);
                _current.Refs = 1; // writer reference
            }

            int offset = _current.Used;
            new ReadOnlySpan<byte>(data, size).CopyTo(_current.Data.AsSpan(offset, size));
            _current.Data.AsSpan(offset + size, Padding).Clear();
            _current.Used += needed;
            Interlocked.Increment(ref _current.Refs);

            var packet = new BufferedPacket
            {
                Stream = stream, Pts = pts, Dts = dts, Duration = duration, IsKey = isKey,
                TimeUs = timeUs, Length = size, Chunk = _current, Offset = offset,
            };
            _queues[stream].AddLast(packet);
            _bytes += size;
            if (stream == 0 && isKey) _keyframes.AddLast(packet);
            if (stream == 0) EvictLocked(timeUs);
        }
    }

    private void EvictLocked(long newestUs)
    {
        var video = _queues[0];
        while (_keyframes.Count >= 2 && _keyframes[1].TimeUs <= newestUs - _retentionUs) DropFirstGopLocked();
        while (_bytes > _maxBytes && _keyframes.Count >= 2)
        {
            DropFirstGopLocked();
            if (++_droppedForMemory % 50 == 1) Log.Warn("Replay", $"Replay buffer reached its memory limit ({_maxBytes / (1024 * 1024)} MB) – dropping oldest data.");
        }

        long minTime = video.Count > 0 ? video[0].TimeUs - 500_000 : newestUs - _retentionUs;
        for (int s = 1; s < _queues.Count; s++)
        {
            var q = _queues[s];
            while (q.Count > 0 && q[0].TimeUs < minTime) RemoveFirstLocked(q);
        }
    }

    private void DropFirstGopLocked()
    {
        var video = _queues[0];
        var nextKey = _keyframes[1];
        while (video.Count > 0 && !ReferenceEquals(video[0], nextKey)) RemoveFirstLocked(video);
        _keyframes.RemoveFirst();
    }

    private void RemoveFirstLocked(RingList<BufferedPacket> queue)
    {
        var p = queue.RemoveFirst();
        _bytes -= p.Length;
        Release(p.Chunk);
    }

    private void Release(Chunk chunk)
    {
        if (Interlocked.Decrement(ref chunk.Refs) == 0) _pool.Return(chunk);
    }

    private void ClearLocked()
    {
        foreach (var q in _queues)
        {
            while (q.Count > 0) RemoveFirstLocked(q);
        }
        _keyframes.Clear();
        if (_current != null) { Release(_current); _current = null; }
        _bytes = 0;
    }

    /// <summary>
    /// Creates a snapshot covering [endUs - lengthUs, endUs], starting at the newest keyframe
    /// at or before the requested start (or the oldest keyframe if less is buffered).
    /// </summary>
    public ReplaySnapshot? CreateSnapshot(long endUs, long lengthUs)
    {
        lock (_lock)
        {
            if (_keyframes.Count == 0 || _queues.Count == 0) return null;
            long startTarget = endUs - lengthUs;
            BufferedPacket start = _keyframes[0];
            for (int i = _keyframes.Count - 1; i >= 0; i--)
            {
                if (_keyframes[i].TimeUs <= startTarget) { start = _keyframes[i]; break; }
            }
            if (start.TimeUs > endUs) return null;

            var packets = new List<BufferedPacket>();
            var video = _queues[0];
            for (int i = video.LowerBound(start.TimeUs, p => p.TimeUs); i < video.Count; i++)
            {
                var p = video[i];
                if (p.TimeUs > endUs) break;
                packets.Add(p);
            }
            for (int s = 1; s < _queues.Count; s++)
            {
                var q = _queues[s];
                for (int i = q.LowerBound(start.TimeUs, p => p.TimeUs); i < q.Count; i++)
                {
                    var p = q[i];
                    if (p.TimeUs > endUs) break;
                    packets.Add(p);
                }
            }
            if (packets.Count == 0) return null;

            // Interleave by time; within a stream the original (decode) order is kept.
            packets.Sort((a, b) => a.TimeUs != b.TimeUs ? a.TimeUs.CompareTo(b.TimeUs) : a.Stream.CompareTo(b.Stream));
            foreach (var p in packets) Interlocked.Increment(ref p.Chunk.Refs);
            long lastVideo = packets.Where(p => p.Stream == 0).Select(p => p.TimeUs).DefaultIfEmpty(start.TimeUs).Max();
            return new ReplaySnapshot(this, _streams, packets, start.TimeUs, lastVideo);
        }
    }

    internal void ReleaseSnapshot(List<BufferedPacket> packets)
    {
        foreach (var p in packets) Release(p.Chunk);
    }

    public ReplayBufferStats GetStats()
    {
        lock (_lock)
        {
            long duration = 0;
            if (_queues.Count > 0 && _queues[0].Count > 0 && _keyframes.Count > 0)
                duration = _queues[0].Last.TimeUs - _keyframes[0].TimeUs;
            int audio = 0;
            for (int s = 1; s < _queues.Count; s++) audio += _queues[s].Count;
            return new ReplayBufferStats(duration, _bytes, _queues.Count > 0 ? _queues[0].Count : 0, audio, _pool.AllocatedBytes, _retentionUs);
        }
    }
}

/// <summary>Immutable view of buffered packets for one clip. Dispose to release the memory.</summary>
public sealed class ReplaySnapshot : IDisposable
{
    private readonly ReplayBuffer _owner;
    private List<BufferedPacket>? _packets;

    internal ReplaySnapshot(ReplayBuffer owner, IReadOnlyList<StreamFormat> streams, List<BufferedPacket> packets, long startUs, long endUs)
    {
        _owner = owner;
        Streams = streams;
        _packets = packets;
        StartTimeUs = startUs;
        EndTimeUs = endUs;
    }

    public IReadOnlyList<StreamFormat> Streams { get; }
    public IReadOnlyList<BufferedPacket> Packets => _packets ?? throw new ObjectDisposedException(nameof(ReplaySnapshot));
    public long StartTimeUs { get; }
    public long EndTimeUs { get; }
    public double DurationSeconds => (EndTimeUs - StartTimeUs) / 1_000_000.0;

    public void Dispose()
    {
        var p = Interlocked.Exchange(ref _packets, null);
        if (p != null) _owner.ReleaseSnapshot(p);
    }
}
