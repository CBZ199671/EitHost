using System.Buffers;

namespace EitHost.Core.Application.Realtime;

public sealed class RealtimeRawBatch<TContext> : IDisposable
    where TContext : notnull
{
    private ushort[]? values;
    private readonly ArrayPool<ushort>? bufferPool;

    public RealtimeRawBatch(
        TContext context,
        IReadOnlyList<ushort[]> segments,
        int valueCount,
        int segmentSequence,
        long startSampleIndex,
        long endSampleIndex,
        DateTimeOffset capturedAt,
        string reason,
        IReadOnlyList<Storage.Hdf5.RawAcquisitionDiscontinuityEvent> discontinuities)
        : this(context, CombineSegments(segments, valueCount), valueCount, segmentSequence,
            startSampleIndex, endSampleIndex, capturedAt, reason, discontinuities, null)
    {
    }

    public static RealtimeRawBatch<TContext> CopyFromRows(
        TContext context, ushort[,] rows, int segmentSequence, long startSampleIndex,
        long endSampleIndex, DateTimeOffset capturedAt, string reason,
        IReadOnlyList<Storage.Hdf5.RawAcquisitionDiscontinuityEvent> discontinuities)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var pool = ArrayPool<ushort>.Shared;
        var buffer = pool.Rent(rows.Length);
        try
        {
            System.Buffer.BlockCopy(rows, 0, buffer, 0, checked(rows.Length * sizeof(ushort)));
            return new RealtimeRawBatch<TContext>(context, buffer, rows.Length, segmentSequence, startSampleIndex,
                endSampleIndex, capturedAt, reason, discontinuities, pool);
        }
        catch
        {
            pool.Return(buffer);
            throw;
        }
    }

    internal RealtimeRawBatch(
        TContext context,
        ushort[] values,
        int valueCount,
        int segmentSequence,
        long startSampleIndex,
        long endSampleIndex,
        DateTimeOffset capturedAt,
        string reason,
        IReadOnlyList<Storage.Hdf5.RawAcquisitionDiscontinuityEvent> discontinuities,
        ArrayPool<ushort>? bufferPool)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(valueCount);
        ArgumentOutOfRangeException.ThrowIfNegative(segmentSequence);
        ArgumentOutOfRangeException.ThrowIfNegative(startSampleIndex);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentNullException.ThrowIfNull(discontinuities);
        if (values.Length < valueCount)
        {
            throw new ArgumentException("Realtime raw buffer is smaller than value count.", nameof(values));
        }

        Context = context;
        this.values = values;
        this.bufferPool = bufferPool;
        ValueCount = valueCount;
        SegmentSequence = segmentSequence;
        StartSampleIndex = startSampleIndex;
        EndSampleIndex = endSampleIndex;
        CapturedAt = capturedAt;
        Reason = reason.Trim();
        Discontinuities = discontinuities;
    }

    private static ushort[] CombineSegments(IReadOnlyList<ushort[]> segments, int valueCount)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(valueCount);
        if (segments.Sum(segment => segment.Length) != valueCount)
        {
            throw new ArgumentException("Realtime raw segment lengths must equal value count.", nameof(segments));
        }

        if (segments.Count == 1)
        {
            return segments[0];
        }

        var result = new ushort[valueCount];
        var offset = 0;
        foreach (var segment in segments)
        {
            segment.CopyTo(result, offset);
            offset += segment.Length;
        }

        return result;
    }

    public TContext Context { get; }
    public int ValueCount { get; }
    public int SegmentSequence { get; }
    public long StartSampleIndex { get; }
    public long EndSampleIndex { get; }
    public DateTimeOffset CapturedAt { get; }
    public string Reason { get; }
    public IReadOnlyList<Storage.Hdf5.RawAcquisitionDiscontinuityEvent> Discontinuities { get; }

    internal ushort[] Buffer => Volatile.Read(ref values) ?? throw new ObjectDisposedException(nameof(RealtimeRawBatch<TContext>));

    public ushort[] MaterializeValues() => Buffer.AsSpan(0, ValueCount).ToArray();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref values, null) is { } buffer) bufferPool?.Return(buffer);
    }
}

public sealed class RealtimeRawBatchCollector<TContext> : IDisposable
    where TContext : notnull
{
    private readonly TContext context;
    private readonly int channelCount;
    private readonly long flushValueThreshold;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly ArrayPool<ushort> segmentPool;
    private ushort[]? buffer;
    private readonly List<Storage.Hdf5.RawAcquisitionDiscontinuityEvent> discontinuities = [];
    private int valueCount;
    private int nextSegmentSequence;
    private long batchStartSampleIndex;
    private DateTimeOffset batchStartedAt;
    private bool disposed;

    public RealtimeRawBatchCollector(
        TContext context,
        int channelCount,
        long bytesPerValue,
        long flushByteThreshold,
        Func<DateTimeOffset>? utcNow = null,
        ArrayPool<ushort>? segmentPool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerValue);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(flushByteThreshold);
        this.context = context;
        this.channelCount = channelCount;
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        this.segmentPool = segmentPool ?? ArrayPool<ushort>.Shared;
        flushValueThreshold = Math.Max(channelCount, flushByteThreshold / bytesPerValue);
    }

    public RealtimeRawBatch<TContext>? Append(
        ushort[] source,
        int count,
        long startSampleIndex,
        Storage.Hdf5.RawAcquisitionDiscontinuityEvent? discontinuity = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(startSampleIndex);
        if (count <= 0)
        {
            return null;
        }

        if (count > source.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Realtime raw batch count cannot exceed source length.");
        }

        if (count % channelCount != 0)
        {
            throw new ArgumentException("Realtime raw batch must contain complete channel rows.", nameof(count));
        }

        var expectedStart = batchStartSampleIndex + (valueCount / channelCount);
        if (valueCount == 0)
        {
            batchStartSampleIndex = startSampleIndex;
            batchStartedAt = utcNow();
        }
        else if (startSampleIndex != expectedStart)
        {
            throw new InvalidOperationException(
                $"Realtime raw sample discontinuity: expected {expectedStart}, actual {startSampleIndex}.");
        }

        if (discontinuity is not null)
        {
            var readEndSampleIndex = checked(startSampleIndex + count / channelCount);
            if (discontinuity.StartSampleIndex != startSampleIndex ||
                discontinuity.EndSampleIndex != readEndSampleIndex)
            {
                throw new ArgumentException(
                    "Realtime discontinuity must cover exactly the affected USB read.",
                    nameof(discontinuity));
            }
        }

        var requiredLength = checked(valueCount + count);
        if (buffer is null)
        {
            // Leave room for the entire USB read which crosses the flush threshold.
            buffer = segmentPool.Rent(checked((int)Math.Min(int.MaxValue, flushValueThreshold + count)));
        }
        else if (buffer.Length < requiredLength)
        {
            var expanded = segmentPool.Rent(requiredLength);
            buffer.AsSpan(0, valueCount).CopyTo(expanded);
            segmentPool.Return(buffer);
            buffer = expanded;
        }

        source.AsSpan(0, count).CopyTo(buffer.AsSpan(valueCount));
        valueCount = requiredLength;
        if (discontinuity is not null)
        {
            discontinuities.Add(discontinuity);
        }

        return valueCount >= flushValueThreshold ? Detach("threshold") : null;
    }

    public RealtimeRawBatch<TContext>? Detach(string reason)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (valueCount <= 0)
        {
            return null;
        }

        var detached = buffer!;
        var detachedCount = valueCount;
        var capturedAt = batchStartedAt;
        var startSampleIndex = batchStartSampleIndex;
        var endSampleIndex = checked(startSampleIndex + detachedCount / channelCount);
        var segmentSequence = nextSegmentSequence++;
        var detachedDiscontinuities = discontinuities.ToArray();
        buffer = null;
        discontinuities.Clear();
        valueCount = 0;
        batchStartSampleIndex = endSampleIndex;
        return new RealtimeRawBatch<TContext>(
            context,
            detached,
            detachedCount,
            segmentSequence,
            startSampleIndex,
            endSampleIndex,
            capturedAt,
            reason,
            detachedDiscontinuities,
            segmentPool);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (buffer is not null)
        {
            segmentPool.Return(buffer);
        }

        buffer = null;
        discontinuities.Clear();
        valueCount = 0;
    }
}
