using System.Runtime.InteropServices;
using EitHost.Core.Domain;
using EitHost.Core.Hardware.Dds;
using EitHost.Core.Hardware.Usb2070;
using HDF.PInvoke;

namespace EitHost.Core.Storage.Hdf5;

internal sealed record RawShardAppendContext(
    Guid ExperimentRunId,
    Guid SessionId,
    int SegmentSequence,
    long StartSampleIndex,
    long EndSampleIndex,
    DateTimeOffset CapturedAt,
    DeviceRunMetadata Device,
    Hdf5ExcitationMetadata Excitation,
    Usb2070AcquisitionMetadata Acquisition,
    RawSegmentDemodulationMetadata Demodulation,
    IReadOnlyList<RawAcquisitionDiscontinuityEvent> PendingEvents,
    long CommittedEventCount,
    long FrameRows,
    long CapacityRows);

internal sealed class RawShardHdf5Appender
{
    internal const string EventCountPath = "/metadata/acquisition/committed_event_count";
    private const int TargetChunkBytes = 128 * 1024;

    public void Create(
        string filePath,
        RawShardAppendContext context,
        ushort[] values,
        int valueOffset,
        int valueCount)
    {
        Validate(context, values, valueOffset, valueCount);
        var fullPath = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.partial";
        try
        {
            CreateCore(temporaryPath, context, values, valueOffset, valueCount);
            AtomicFileCommitter.MoveWithRetry(temporaryPath, fullPath, overwrite: false);
        }
        finally
        {
            AtomicFileCommitter.DeleteBestEffort(temporaryPath);
        }
    }

    public long Append(
        string filePath,
        RawShardAppendContext context,
        ushort[] values,
        int valueOffset,
        int valueCount)
    {
        using var session = Open(filePath);
        var newRows = Append(session, context, values, valueOffset, valueCount);
        Checkpoint(session, context, newRows);
        return newRows;
    }

    public RawShardHdf5WriteSession Open(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        var file = Hdf5IncrementalStageAppender.OpenFileWithStrongClose(
            access => Hdf5NativeFile.Open(fullPath, H5F.ACC_RDWR, access),
            $"open raw shard '{fullPath}' read-write",
            leaseProbePath: fullPath,
            leaseProbeAccess: FileAccess.ReadWrite);
        return new RawShardHdf5WriteSession(fullPath, file);
    }

    public long Append(
        RawShardHdf5WriteSession session,
        RawShardAppendContext context,
        ushort[] values,
        int valueOffset,
        int valueCount)
    {
        using var nativeCall = Hdf5NativeCallGate.Enter();
        ArgumentNullException.ThrowIfNull(session);
        session.ThrowIfClosed();
        Validate(context, values, valueOffset, valueCount);
        if (context.PendingEvents.Count > 0)
        {
            // Make the timing evidence durable before any of its ADC rows can become visible.
            AppendPendingEvents(session.FileIdentifier, context);
            EnsureSuccess(H5F.flush(session.FileIdentifier, H5F.scope_t.GLOBAL), "flush raw event evidence before ADC");
        }
        return AppendValues(session.FileIdentifier, context, values, valueOffset, valueCount);
    }

    public void Checkpoint(
        RawShardHdf5WriteSession session,
        RawShardAppendContext context,
        long sampleRows)
    {
        using var nativeCall = Hdf5NativeCallGate.Enter();
        ArgumentNullException.ThrowIfNull(session);
        session.ThrowIfClosed();
        ArgumentNullException.ThrowIfNull(context);
        if (sampleRows <= 0 || sampleRows > context.CapacityRows)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRows));
        }

        UpdateMutableMetadata(session.FileIdentifier, context, sampleRows);
        EnsureSuccess(
            H5F.flush(session.FileIdentifier, H5F.scope_t.GLOBAL),
            "checkpoint active raw shard");
    }

    private static void CreateCore(
        string filePath,
        RawShardAppendContext context,
        ushort[] values,
        int valueOffset,
        int valueCount)
    {
        var file = Hdf5IncrementalStageAppender.OpenFileWithStrongClose(
            access => Hdf5NativeFile.Create(filePath, H5F.ACC_TRUNC, H5P.DEFAULT, access),
            $"create raw shard '{filePath}'",
            leaseProbePath: filePath,
            leaseProbeAccess: FileAccess.ReadWrite);
        using var nativeCall = Hdf5NativeCallGate.Enter();
        Exception? primaryException = null;
        try
        {
            Hdf5IncrementalStageAppender.EnsureGroupTree(file, "/raw");
            CreateAdcDataset(file, context, values, valueOffset, valueCount);
            var rows = valueCount / context.Device.MeasurementChannelCount;
            var metadata = new RawShardMetadataView(context, rows);
            Hdf5IncrementalStageAppender.WriteContent(
                file,
                "/metadata",
                RawSegmentHdf5Writer.CreateMetadataGroup(metadata));
            Hdf5IncrementalStageAppender.ReplaceContentValue(file, EventCountPath, 0L);
            AppendPendingEvents(file, context);
            UpdateStorageMetadata(file, context, rows);
            Hdf5IncrementalStageAppender.ReplaceContentValue(file, "/metadata/run/compression_policy", RawCompressionPolicy.Id);
            EnsureSuccess(H5F.flush(file, H5F.scope_t.GLOBAL), "flush new raw shard");
        }
        catch (Exception ex)
        {
            primaryException = ex;
            throw;
        }
        finally
        {
            Hdf5IncrementalStageAppender.CloseFileChecked(
                file,
                $"close new raw shard '{filePath}'",
                primaryException);
        }
    }

    private static void CreateAdcDataset(
        long file,
        RawShardAppendContext context,
        ushort[] values,
        int valueOffset,
        int valueCount)
    {
        var channelCount = context.Device.MeasurementChannelCount;
        var rows = valueCount / channelCount;
        var dimensions = new[] { checked((ulong)rows), checked((ulong)channelCount) };
        var maximum = new[] { checked((ulong)context.CapacityRows), checked((ulong)channelCount) };
        var dataspace = H5S.create_simple(2, dimensions, maximum);
        EnsureValid(dataspace, "create raw shard dataspace");
        var creation = H5P.create(H5P.DATASET_CREATE);
        EnsureValid(creation, "create raw shard dataset properties");
        var dataset = -1L;
        try
        {
            var rowBytes = checked(channelCount * sizeof(ushort));
            var chunkRows = Math.Max(1, TargetChunkBytes / rowBytes);
            EnsureSuccess(
                H5P.set_chunk(
                    creation,
                    2,
                    [checked((ulong)Math.Min(context.CapacityRows, chunkRows)), checked((ulong)channelCount)]),
                "set raw shard chunks");
            if (RawCompressionPolicy.ShouldCompress(values.AsSpan(valueOffset, valueCount)))
            {
                EnsureSuccess(H5P.set_shuffle(creation), "set raw shard shuffle");
                EnsureSuccess(H5P.set_deflate(creation, 1), "set raw shard deflate");
            }
            dataset = H5D.create(
                file,
                "/raw/adc_counts",
                H5T.NATIVE_UINT16,
                dataspace,
                H5P.DEFAULT,
                creation,
                H5P.DEFAULT);
            EnsureValid(dataset, "create raw shard ADC dataset");
            WritePinned(dataset, dataspace, values, valueOffset);
        }
        finally
        {
            if (dataset >= 0)
            {
                H5D.close(dataset);
            }

            H5P.close(creation);
            H5S.close(dataspace);
        }
    }

    private static long AppendValues(
        long file,
        RawShardAppendContext context,
        ushort[] values,
        int valueOffset,
        int valueCount)
    {
        var channelCount = context.Device.MeasurementChannelCount;
        var appendRows = valueCount / channelCount;
        var dataset = H5D.open(file, "/raw/adc_counts");
        EnsureValid(dataset, "open raw shard ADC dataset");
        var oldSpace = -1L;
        var fileSpace = -1L;
        var memorySpace = -1L;
        try
        {
            oldSpace = H5D.get_space(dataset);
            EnsureValid(oldSpace, "get raw shard current dataspace");
            var dimensions = new ulong[2];
            EnsureSuccess(H5S.get_simple_extent_dims(oldSpace, dimensions, null), "read raw shard dimensions");
            if (dimensions[1] != (ulong)channelCount)
            {
                throw new InvalidDataException("Raw shard channel count changed during append.");
            }

            var oldRows = checked((long)dimensions[0]);
            var newRows = checked(oldRows + appendRows);
            if (newRows > context.CapacityRows)
            {
                throw new InvalidDataException("Raw shard append exceeds its 10000-frame capacity.");
            }

            EnsureSuccess(
                H5D.set_extent(dataset, [checked((ulong)newRows), checked((ulong)channelCount)]),
                "extend raw shard ADC dataset");
            fileSpace = H5D.get_space(dataset);
            EnsureValid(fileSpace, "get extended raw shard dataspace");
            EnsureSuccess(
                H5S.select_hyperslab(
                    fileSpace,
                    H5S.seloper_t.SET,
                    [checked((ulong)oldRows), 0],
                    null,
                    [checked((ulong)appendRows), checked((ulong)channelCount)],
                    null),
                "select raw shard append hyperslab");
            memorySpace = H5S.create_simple(
                2,
                [checked((ulong)appendRows), checked((ulong)channelCount)],
                null);
            EnsureValid(memorySpace, "create raw shard append memory space");
            WritePinned(dataset, memorySpace, fileSpace, values, valueOffset);
            return newRows;
        }
        finally
        {
            if (memorySpace >= 0)
            {
                H5S.close(memorySpace);
            }

            if (fileSpace >= 0)
            {
                H5S.close(fileSpace);
            }

            if (oldSpace >= 0)
            {
                H5S.close(oldSpace);
            }

            H5D.close(dataset);
        }
    }

    private static void UpdateMutableMetadata(
        long file,
        RawShardAppendContext context,
        long sampleRows)
    {
        Hdf5IncrementalStageAppender.ReplaceContentValue(
            file,
            "/metadata/run/end_sample_index",
            context.EndSampleIndex);
        Hdf5IncrementalStageAppender.ReplaceContentValue(
            file,
            "/metadata/run/sample_rows",
            sampleRows);
        UpdateStorageMetadata(file, context, sampleRows);
    }

    private static void AppendPendingEvents(long file, RawShardAppendContext context)
    {
        var events = context.PendingEvents;
        if (events.Count == 0) return;
        var ranges = new long[events.Count, 2];
        var timestamps = new string[events.Count];
        var reasons = new string[events.Count];
        for (var i = 0; i < events.Count; i++)
        {
            ranges[i, 0] = events[i].StartSampleIndex;
            ranges[i, 1] = events[i].EndSampleIndex;
            timestamps[i] = events[i].DetectedAt.ToUniversalTime().ToString("O");
            reasons[i] = events[i].Reason;
        }

        var offset = checked((ulong)context.CommittedEventCount);
        const string prefix = "/metadata/acquisition/";
        WriteEventColumn(file, prefix + "overflow_events", H5T.NATIVE_INT64, offset, ranges);
        var stringType = H5T.copy(H5T.C_S1);
        EnsureValid(stringType, "copy raw event string type");
        try
        {
            EnsureSuccess(H5T.set_size(stringType, H5T.VARIABLE), "set variable-length raw event strings");
            EnsureSuccess(H5T.set_cset(stringType, H5T.cset_t.UTF8), "set raw event encoding");
            WriteEventColumn(file, prefix + "overflow_event_detected_at_utc", stringType, offset, timestamps);
            WriteEventColumn(file, prefix + "overflow_event_reason", stringType, offset, reasons);
        }
        finally { H5T.close(stringType); }

        if (offset == 0)
            Hdf5IncrementalStageAppender.ReplaceContentValue(file, prefix + "has_discontinuity", true);
        // Publish the count in place, only after all three columns have been written.
        var marker = H5D.open(file, EventCountPath);
        EnsureValid(marker, "open raw event checkpoint");
        try
        {
            var count = new[] { checked(context.CommittedEventCount + events.Count) };
            var handle = GCHandle.Alloc(count, GCHandleType.Pinned);
            try
            {
                EnsureSuccess(H5D.write(marker, H5T.NATIVE_INT64, H5S.ALL, H5S.ALL, H5P.DEFAULT, handle.AddrOfPinnedObject()),
                    "commit raw event count");
            }
            finally { handle.Free(); }
        }
        finally { H5D.close(marker); }
    }

    // The on-disk paths, shapes and types are unchanged. Use the committed offset so
    // retrying a partially written checkpoint overwrites its tail instead of duplicating it.
    private static void WriteEventColumn(long file, string path, long type, ulong offset, Array values)
    {
        ulong[] count = values.Rank == 2 ? [(ulong)values.GetLength(0), 2] : [(ulong)values.Length];
        ulong[] start = new ulong[count.Length];
        start[0] = offset;
        var exists = H5L.exists(file, path);
        EnsureSuccess(exists, $"locate raw event column '{path}'");
        if (exists == 0 && offset != 0) throw new InvalidDataException($"Missing committed raw event column '{path}'.");
        var dataset = exists > 0 ? H5D.open(file, path) : CreateEventColumn(file, path, type, count);
        EnsureValid(dataset, $"open raw event column '{path}'");
        long currentSpace = -1, fileSpace = -1, memorySpace = -1;
        try
        {
            currentSpace = H5D.get_space(dataset);
            EnsureValid(currentSpace, "get raw event dimensions");
            var dimensions = new ulong[count.Length];
            if (H5S.get_simple_extent_ndims(currentSpace) != count.Length)
                throw new InvalidDataException($"Unexpected raw event rank for '{path}'.");
            EnsureSuccess(H5S.get_simple_extent_dims(currentSpace, dimensions, null), "read raw event dimensions");
            var end = checked(offset + count[0]);
            if ((dimensions[0] != offset && dimensions[0] != end) || (count.Length == 2 && dimensions[1] != 2))
                throw new InvalidDataException($"Inconsistent committed raw event count for '{path}'.");
            dimensions[0] = end;
            EnsureSuccess(H5D.set_extent(dataset, dimensions), "extend raw event column");
            fileSpace = H5D.get_space(dataset);
            EnsureValid(fileSpace, "get extended raw event dimensions");
            EnsureSuccess(H5S.select_hyperslab(fileSpace, H5S.seloper_t.SET, start, null, count, null),
                "select pending raw events");
            memorySpace = H5S.create_simple(count.Length, count, null);
            EnsureValid(memorySpace, "create raw event memory space");
            if (values is string[] text)
                Hdf5IncrementalStageAppender.WriteStringArrayValues(dataset, type, memorySpace, fileSpace, text, path);
            else
            {
                var handle = GCHandle.Alloc(values, GCHandleType.Pinned);
                try
                {
                    EnsureSuccess(H5D.write(dataset, type, memorySpace, fileSpace, H5P.DEFAULT, handle.AddrOfPinnedObject()),
                        "write raw event ranges");
                }
                finally { handle.Free(); }
            }
        }
        finally
        {
            if (memorySpace >= 0) H5S.close(memorySpace);
            if (fileSpace >= 0) H5S.close(fileSpace);
            if (currentSpace >= 0) H5S.close(currentSpace);
            H5D.close(dataset);
        }
    }

    private static long CreateEventColumn(long file, string path, long type, ulong[] shape)
    {
        var dimensions = (ulong[])shape.Clone();
        var maximum = (ulong[])shape.Clone();
        var chunks = (ulong[])shape.Clone();
        dimensions[0] = 0;
        maximum[0] = H5S.UNLIMITED;
        chunks[0] = 64;
        var space = H5S.create_simple(shape.Length, dimensions, maximum);
        EnsureValid(space, "create extendable raw event dimensions");
        var properties = -1L;
        try
        {
            properties = H5P.create(H5P.DATASET_CREATE);
            EnsureValid(properties, "create raw event properties");
            EnsureSuccess(H5P.set_chunk(properties, chunks.Length, chunks), "configure raw event chunks");
            return H5D.create(file, path, type, space, H5P.DEFAULT, properties, H5P.DEFAULT);
        }
        finally
        {
            if (properties >= 0) H5P.close(properties);
            H5S.close(space);
        }
    }

    private static void UpdateStorageMetadata(
        long file,
        RawShardAppendContext context,
        long sampleRows)
    {
        Hdf5IncrementalStageAppender.EnsureGroupTree(file, "/metadata/storage");
        Hdf5IncrementalStageAppender.ReplaceContentValue(
            file,
            "/metadata/storage/contract",
            "raw_shard_v1");
        Hdf5IncrementalStageAppender.ReplaceContentValue(
            file,
            "/metadata/storage/frame_rows",
            context.FrameRows);
        Hdf5IncrementalStageAppender.ReplaceContentValue(
            file,
            "/metadata/storage/frame_capacity",
            10_000L);
        Hdf5IncrementalStageAppender.ReplaceContentValue(
            file,
            "/metadata/storage/capacity_rows",
            context.CapacityRows);
        Hdf5IncrementalStageAppender.ReplaceContentValue(
            file,
            "/metadata/storage/stored_complete_frames",
            sampleRows / context.FrameRows);
    }

    private static void WritePinned(
        long dataset,
        long dataspace,
        ushort[] values,
        int valueOffset) =>
        WritePinned(dataset, dataspace, H5S.ALL, values, valueOffset);

    private static void WritePinned(
        long dataset,
        long memorySpace,
        long fileSpace,
        ushort[] values,
        int valueOffset)
    {
        var handle = GCHandle.Alloc(values, GCHandleType.Pinned);
        try
        {
            var pointer = IntPtr.Add(handle.AddrOfPinnedObject(), checked(valueOffset * sizeof(ushort)));
            EnsureSuccess(
                H5D.write(
                    dataset,
                    H5T.NATIVE_UINT16,
                    memorySpace,
                    fileSpace,
                    H5P.DEFAULT,
                    pointer),
                "write raw shard ADC rows");
        }
        finally
        {
            handle.Free();
        }
    }

    private static void Validate(
        RawShardAppendContext context,
        ushort[] values,
        int valueOffset,
        int valueCount)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentOutOfRangeException.ThrowIfNegative(valueOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(valueCount);
        var channelCount = context.Device.MeasurementChannelCount;
        if (valueOffset > values.Length - valueCount || valueCount % channelCount != 0)
        {
            throw new ArgumentException("Raw shard append must contain complete in-range channel rows.");
        }

        if (context.FrameRows <= 0 || context.CapacityRows != checked(context.FrameRows * 10_000L))
        {
            throw new ArgumentException("Raw shard frame capacity contract is invalid.", nameof(context));
        }
    }

    private static void EnsureValid(long identifier, string operation)
    {
        if (identifier < 0)
        {
            throw CreateFailure(operation);
        }
    }

    private static void EnsureSuccess(int result, string operation)
    {
        if (result < 0)
        {
            throw CreateFailure(operation);
        }
    }

    private static IOException CreateFailure(string operation)
    {
        var nativeStack = Hdf5IncrementalStageAppender.CaptureNativeErrorStack();
        return new IOException(
            string.IsNullOrWhiteSpace(nativeStack)
                ? $"HDF5 operation failed: {operation}."
                : $"HDF5 operation failed: {operation}.{Environment.NewLine}{nativeStack}");
    }

    private sealed class RawShardMetadataView(
        RawShardAppendContext context,
        int sampleRows) : IRawSegmentMetadata
    {
        public Guid ExperimentRunId => context.ExperimentRunId;
        public Guid SessionId => context.SessionId;
        public int SegmentSequence => context.SegmentSequence;
        public long StartSampleIndex => context.StartSampleIndex;
        public long EndSampleIndex => context.EndSampleIndex;
        public DateTimeOffset CapturedAt => context.CapturedAt;
        public DeviceRunMetadata Device => context.Device;
        public Hdf5ExcitationMetadata Excitation => context.Excitation;
        public Usb2070AcquisitionMetadata Acquisition => context.Acquisition;
        public RawSegmentDemodulationMetadata Demodulation => context.Demodulation;
        // The appendable event columns are created separately after the static metadata.
        public IReadOnlyList<RawAcquisitionDiscontinuityEvent> Discontinuities => [];
        public int SampleRows => sampleRows;
        public int ChannelCount => context.Device.MeasurementChannelCount;

    }
}

internal sealed class RawShardHdf5WriteSession : IDisposable
{
    private int closed;

    internal RawShardHdf5WriteSession(string filePath, long fileIdentifier)
    {
        FilePath = filePath;
        FileIdentifier = fileIdentifier;
    }

    internal string FilePath { get; }

    internal long FileIdentifier { get; }

    internal bool IsClosed => Volatile.Read(ref closed) != 0;

    internal void ThrowIfClosed()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
        {
            return;
        }

        using var nativeCall = Hdf5NativeCallGate.Enter();
        Hdf5IncrementalStageAppender.CloseFileChecked(
            FileIdentifier,
            $"close active raw shard '{FilePath}'",
            primaryException: null);
    }
}
