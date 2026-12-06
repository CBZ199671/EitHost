using EitHost.Core.Storage.Catalog;
using EitHost.Core.Demodulation;
using EitHost.Core.Acquisition;
using EitHost.Core.Hardware.Usb2070;
using EitHost.Core.Storage.Hdf5;
using PureHDF;
using PureHDF.Selections;
using System.Globalization;

namespace EitHost.Core.Application.Experiments;

public sealed class ExperimentDemodCatchUpService
{
    private readonly DataRootLayout layout;
    private readonly ExperimentCatalog catalog;
    private readonly DerivedArtifactHdf5Writer writer;
    private readonly Hdf5RawDatasetReader rawReader;

    public ExperimentDemodCatchUpService(
        DataRootLayout layout,
        ExperimentCatalog catalog,
        DerivedArtifactHdf5Writer? writer = null,
        Hdf5RawDatasetReader? rawReader = null)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.writer = writer ?? new DerivedArtifactHdf5Writer();
        this.rawReader = rawReader ?? new Hdf5RawDatasetReader();
    }

    /// <summary>
    /// Re-derives every demodulated block the live pipeline did not produce.
    ///
    /// Each block is committed independently, so cancelling between segments leaves the catalog
    /// consistent and the remaining work still marked pending for a later, idempotent retry.
    /// </summary>
    public ExperimentDemodCatchUpReport Run(
        Guid experimentRunId,
        IProgress<ExperimentCatchUpProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Observed before any catalog work so an already-cancelled request is honoured even when
        // the run has nothing to process.
        cancellationToken.ThrowIfCancellationRequested();
        var run = catalog.GetRun(experimentRunId) ?? throw new InvalidOperationException(
            $"Experiment run {experimentRunId:D} does not exist.");
        EnsureTerminalRun(run);
        var segments = catalog.ListRawSegments(experimentRunId)
            .Where(segment => string.Equals(segment.Status, "ready", StringComparison.Ordinal))
            .OrderBy(segment => segment.SegmentSequence)
            .ToArray();
        var existing = catalog.ListProcessingBlocks(experimentRunId).ToList();
        var readyRanges = existing
            .Where(block => string.Equals(block.DemodStatus, "ready", StringComparison.Ordinal))
            .Select(block => (block.SourceStartSampleIndex, block.SourceEndSampleIndex))
            .ToList();
        var exactReadyRanges = readyRanges.ToHashSet();
        var readyRawRows = segments.Sum(segment => segment.SampleRows);
        var readyCoveredRows = CalculateCoveredRows(readyRanges);
        if (string.Equals(run.RawStatus, "complete", StringComparison.Ordinal) &&
            string.Equals(run.DemodStatus, "complete", StringComparison.Ordinal) &&
            segments.Length > 0 && readyRanges.Count > 0 &&
            segments.All(segment => File.Exists(layout.ResolveArtifactPath(segment.ArtifactPath))))
        {
            return new ExperimentDemodCatchUpReport(
                experimentRunId,
                readyRawRows,
                readyCoveredRows,
                0,
                0,
                readyRanges.Count,
                0,
                0,
                "complete",
                Math.Max(0, readyRawRows - readyCoveredRows));
        }
        var usedBlockNumbers = existing.Select(block => block.BlockNumber).ToHashSet();
        var nextBlockNumber = usedBlockNumbers.Count == 0 ? 1 : usedBlockNumbers.Max() + 1;
        RealtimeBlockDemodulator? demodulator = null;
        RealtimeDemodulationSettings? settings = null;
        long expectedNextSample = -1;
        var recoveredBlocks = 0;
        var skippedBlocks = 0;
        var failedBlocks = 0;
        var missingSegments = 0;
        long discardedRawRows = 0;
        long clockAnchorSampleIndex = 0;
        var clockAnchorAt = run.StartedAt;
        var finiteBursts = new HashSet<long>();

        void PersistAvailableBlocks(IEnumerable<RealtimeDemodulatedBlock>? finiteBlocks = null)
        {
            foreach (var replayedBlock in finiteBlocks ?? demodulator!.ProcessAvailableBlocks())
            {
                var range = (replayedBlock.StartSampleIndex, replayedBlock.EndSampleIndex);
                if (exactReadyRanges.Contains(range) ||
                    readyRanges.Any(ready => RangesOverlap(ready, range)))
                {
                    skippedBlocks++;
                    continue;
                }

                var blockNumber = replayedBlock.TimeDivision is { } finiteStamp ? checked((int)finiteStamp.Round) : SelectBlockNumber(
                    replayedBlock,
                    existing,
                    usedBlockNumbers,
                    ref nextBlockNumber);
                var block = replayedBlock with { BlockNumber = blockNumber };
                if (block.TimeDivision is not null && existing.Any(item => item.BlockNumber == blockNumber &&
                    (item.SourceStartSampleIndex != block.StartSampleIndex || item.SourceEndSampleIndex != block.EndSampleIndex)))
                    throw new InvalidDataException("Finite scan round is already assigned to different raw samples.");
                var acquiredAt = block.TimeDivision?.SampleMidpoint ?? clockAnchorAt + TimeSpan.FromSeconds(
                    (block.StartSampleIndex - clockAnchorSampleIndex) / (double)settings!.SampleRateHz);
                var processedAt = DateTimeOffset.UtcNow;
                var outputPath = layout.GetDerivedBlockPath(run.RunDirectory, blockNumber);
                try
                {
                    writer.WriteDemodulatedBlock(
                        outputPath,
                        new DerivedDemodulatedBlockData(
                            experimentRunId,
                            acquiredAt,
                            processedAt,
                            block));
                    var record = new ProcessingBlockCatalogRecord(
                        experimentRunId,
                        blockNumber,
                        block.StartSampleIndex,
                        block.EndSampleIndex,
                        acquiredAt,
                        processedAt,
                        "ready",
                        QualityWeight: block.QualityWeight,
                        AcceptedFrameCount: block.AcceptedFrameCount,
                        RejectedFrameCount: block.RejectedFrameCount);
                    catalog.RecordDemodulatedBlock(
                        record,
                        new DerivedArtifactCatalogRecord(
                            experimentRunId,
                            blockNumber,
                            "demod",
                            layout.ToRelativeArtifactPath(outputPath),
                            DataRootLayout.GetDerivedDatasetPath(blockNumber, "/demod"),
                            processedAt));
                    existing.Add(record);
                    readyRanges.Add(range);
                    exactReadyRanges.Add(range);
                    usedBlockNumbers.Add(blockNumber);
                    recoveredBlocks++;
                }
                catch (Exception ex)
                {
                    failedBlocks++;
                    catalog.RecordDemodulatedBlock(new ProcessingBlockCatalogRecord(
                        experimentRunId,
                        blockNumber,
                        block.StartSampleIndex,
                        block.EndSampleIndex,
                        acquiredAt,
                        processedAt,
                        "failed",
                        ex.Message));
                }
            }
        }

        var processedSegments = 0;
        progress?.Report(new ExperimentCatchUpProgress(
            experimentRunId,
            ExperimentCatchUpPhase.Demodulating,
            0,
            segments.Length));

        foreach (var segment in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processedSegments++;
            var path = layout.ResolveArtifactPath(segment.ArtifactPath);
            if (!File.Exists(path))
            {
                missingSegments++;
                expectedNextSample = -1;
                progress?.Report(new ExperimentCatchUpProgress(
                    experimentRunId,
                    ExperimentCatchUpPhase.Demodulating,
                    processedSegments,
                    segments.Length));
                continue;
            }

            try
            {
                using var file = Hdf5FileAccess.OpenReadWithRetry(path);
                ValidateSegmentIdentity(file, segment);
                var segmentSettings = ReadSettings(file);
                if (demodulator is null || settings is null || !SettingsMatch(settings, segmentSettings))
                {
                    settings = segmentSettings;
                    demodulator = new RealtimeBlockDemodulator(settings);
                    demodulator.ResetForDiscontinuity(segment.StartSampleIndex);
                    if (segment.StartSampleIndex != expectedNextSample && segment.StartSampleIndex > 0)
                    {
                        clockAnchorSampleIndex = segment.StartSampleIndex;
                        clockAnchorAt = segment.CapturedAt;
                    }
                }
                else if (expectedNextSample != segment.StartSampleIndex)
                {
                    demodulator.ResetForDiscontinuity(segment.StartSampleIndex);
                    clockAnchorSampleIndex = segment.StartSampleIndex;
                    clockAnchorAt = segment.CapturedAt;
                }

                var discontinuities = ReadDiscontinuities(file, segment);
                void AppendRange(long startSampleIndex, long endSampleIndex)
                {
                    if (endSampleIndex <= startSampleIndex)
                    {
                        return;
                    }

                    foreach (var chunk in rawReader.ReadRange(
                                 path,
                                 startSampleIndex - segment.StartSampleIndex,
                                 endSampleIndex - startSampleIndex))
                    {
                        demodulator.AppendSamples(chunk.Values);
                        PersistAvailableBlocks();
                    }
                }

                var cursor = segment.StartSampleIndex;
                foreach (var discontinuity in discontinuities)
                {
                    if (Pseudo3dFiniteScanProvenance.Parse(discontinuity.Reason) is { } finite)
                    {
                        if (discontinuity.StartSampleIndex < finite.RawStart || discontinuity.EndSampleIndex > finite.RawEnd)
                            throw new InvalidDataException("Finite scan marker is outside its declared raw burst.");
                        if (finiteBursts.Add(finite.RawStart))
                        {
                            var raw = ReadFiniteRaw(finite, segments, settings, cancellationToken);
                            var replayed = Pseudo3dFiniteScanDemodulator.Demodulate(raw, settings, finite.Window).Block;
                            var midpoint = finite.Stamp.CaptureStartedAt + TimeSpan.FromSeconds(
                                (replayed.StartSampleIndex + replayed.PeakLocations[0] + replayed.EndSampleIndex) / 2.0 / settings.SampleRateHz);
                            var block = replayed with
                            {
                                StartSampleIndex = finite.RawStart + replayed.StartSampleIndex,
                                EndSampleIndex = finite.RawStart + replayed.EndSampleIndex,
                                TimeDivision = finite.Stamp with
                                {
                                    SampleMidpoint = midpoint,
                                    Qualified = replayed.IsHighQuality && finite.Stamp.TimingUncertaintyMilliseconds
                                        is >= 0 and <= Pseudo3dTimingUncertaintyException.MaximumMilliseconds
                                }
                            };
                            PersistAvailableBlocks([block]);
                        }
                        var analysisRows = Math.Max(0, Math.Min(discontinuity.EndSampleIndex, finite.AnalysisEnd) -
                            Math.Max(discontinuity.StartSampleIndex, finite.AnalysisStart));
                        discardedRawRows += discontinuity.EndSampleIndex - discontinuity.StartSampleIndex - analysisRows;
                        demodulator.ResetForDiscontinuity(discontinuity.EndSampleIndex);
                        cursor = discontinuity.EndSampleIndex;
                        continue;
                    }
                    discardedRawRows = checked(
                        discardedRawRows +
                        discontinuity.EndSampleIndex - discontinuity.StartSampleIndex);
                    AppendRange(cursor, discontinuity.StartSampleIndex);
                    demodulator.ResetForDiscontinuity(discontinuity.EndSampleIndex);
                    clockAnchorSampleIndex = discontinuity.EndSampleIndex;
                    clockAnchorAt = discontinuity.DetectedAt;
                    cursor = discontinuity.EndSampleIndex;
                }

                AppendRange(cursor, segment.EndSampleIndex);
                expectedNextSample = segment.EndSampleIndex;
            }
            catch
            {
                failedBlocks++;
                expectedNextSample = -1;
            }

            progress?.Report(new ExperimentCatchUpProgress(
                experimentRunId,
                ExperimentCatchUpPhase.Demodulating,
                processedSegments,
                segments.Length));
        }

        var refreshedBlocks = catalog.ListProcessingBlocks(experimentRunId);
        var rawRows = segments.Sum(segment => segment.SampleRows);
        var coveredRows = CalculateCoveredRows(refreshedBlocks
            .Where(block => string.Equals(block.DemodStatus, "ready", StringComparison.Ordinal))
            .Select(block => (block.SourceStartSampleIndex, block.SourceEndSampleIndex)));
        var pendingRows = Math.Max(0, rawRows - discardedRawRows - coveredRows);
        var demodStatus = failedBlocks > 0 || missingSegments > 0
            ? "incomplete"
            : pendingRows > 0
                ? "partial"
                : "complete";
        var current = catalog.GetRun(experimentRunId)!;
        catalog.SetRunStageStatuses(
            experimentRunId,
            current.RawStatus,
            demodStatus,
            current.ReconstructionStatus);
        return new ExperimentDemodCatchUpReport(
            experimentRunId,
            rawRows,
            coveredRows,
            pendingRows,
            recoveredBlocks,
            skippedBlocks,
            failedBlocks,
            missingSegments,
            demodStatus,
            discardedRawRows);
    }

    private static void EnsureTerminalRun(ExperimentRunRecord run)
    {
        if (run.Status is not (
                ExperimentCatalog.CompletedStatus or
                ExperimentCatalog.InterruptedStatus or
                ExperimentCatalog.FailedStatus))
        {
            throw new InvalidOperationException(
                $"Catch-up requires a terminal experiment run; current status is '{run.Status}'.");
        }
    }

    private ushort[,] ReadFiniteRaw(Pseudo3dFiniteScanProvenance finite, IReadOnlyList<RawSegmentCatalogRecord> segments,
        RealtimeDemodulationSettings settings, CancellationToken cancellationToken)
    {
        var raw = new ushort[checked((int)(finite.RawEnd - finite.RawStart)), 16];
        var cursor = finite.RawStart;
        foreach (var segment in segments.Where(s => s.EndSampleIndex > finite.RawStart && s.StartSampleIndex < finite.RawEnd))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (segment.StartSampleIndex > cursor) throw new InvalidDataException("Finite scan raw crosses a missing segment.");
            var path = layout.ResolveArtifactPath(segment.ArtifactPath);
            using (var file = Hdf5FileAccess.OpenReadWithRetry(path))
            {
                ValidateSegmentIdentity(file, segment);
                if (!SettingsMatch(settings, ReadSettings(file))) throw new InvalidDataException("Finite scan settings change across raw segments.");
            }
            var end = Math.Min(finite.RawEnd, segment.EndSampleIndex);
            foreach (var chunk in rawReader.ReadRange(path, cursor - segment.StartSampleIndex, end - cursor))
            {
                Buffer.BlockCopy(chunk.Values, 0, raw, checked((int)(cursor - finite.RawStart) * 32), chunk.Values.Length * 2);
                cursor += chunk.Values.GetLength(0);
            }
        }
        if (cursor != finite.RawEnd) throw new InvalidDataException("Finite scan raw tail is incomplete.");
        return raw;
    }

    internal static void ValidateSegmentIdentity(IH5Group file, RawSegmentCatalogRecord segment)
    {
        var runId = Guid.Parse(file.Dataset("/metadata/run/experiment_run_id").Read<string>());
        var sequence = file.Dataset("/metadata/run/segment_sequence").Read<int>();
        var start = file.Dataset("/metadata/run/start_sample_index").Read<long>();
        var end = file.Dataset("/metadata/run/end_sample_index").Read<long>();
        // After a forced exit the catalog can already have recovered the ADC extent
        // while the last periodic end_sample_index still describes an earlier flush.
        var endMatches = end == segment.EndSampleIndex;
        if (!endMatches && end >= start && end < segment.EndSampleIndex &&
            file.LinkExists(RawShardHdf5Appender.EventCountPath))
        {
            var dimensions = file.Dataset("/raw/adc_counts").Space.Dimensions;
            endMatches = dimensions.Length == 2 && dimensions[1] == (ulong)segment.ChannelCount &&
                dimensions[0] == (ulong)(segment.EndSampleIndex - start);
        }
        if (runId != segment.ExperimentRunId ||
            sequence != segment.SegmentSequence ||
            start != segment.StartSampleIndex ||
            !endMatches)
        {
            throw new InvalidDataException("Raw segment HDF5 identity does not match catalog metadata.");
        }
    }

    internal static IReadOnlyList<RawAcquisitionDiscontinuityEvent> ReadDiscontinuities(
        IH5Group file,
        RawSegmentCatalogRecord segment)
    {
        var embeddedHasDiscontinuity = file.LinkExists("/metadata/acquisition/has_discontinuity") &&
            file.Dataset("/metadata/acquisition/has_discontinuity").Read<bool>();
        if (embeddedHasDiscontinuity != segment.HasDiscontinuity)
        {
            throw new InvalidDataException(
                "Raw segment discontinuity flag does not match catalog metadata.");
        }

        var committedCount = file.LinkExists(RawShardHdf5Appender.EventCountPath)
            ? file.Dataset(RawShardHdf5Appender.EventCountPath).Read<long>() : (long?)null;
        if (committedCount < 0 || committedCount > int.MaxValue)
            throw new InvalidDataException("Raw event checkpoint count is invalid.");
        if (!embeddedHasDiscontinuity || committedCount == 0)
        {
            return [];
        }

        var hasReasons = file.LinkExists("/metadata/acquisition/overflow_event_reason");
        if (!file.LinkExists("/metadata/acquisition/overflow_events") ||
            !file.LinkExists("/metadata/acquisition/overflow_event_detected_at_utc") ||
            (committedCount.HasValue && !hasReasons))
        {
            throw new InvalidDataException("Raw segment marks a discontinuity but has no overflow event metadata.");
        }

        var rangeColumn = file.Dataset("/metadata/acquisition/overflow_events");
        var rangeDimensions = rangeColumn.Space.Dimensions;
        if (rangeDimensions.Length != 2 || rangeDimensions[1] != 2)
            throw new InvalidDataException("Raw segment overflow event range shape is invalid.");
        var count = checked((int)(committedCount ?? (long)rangeDimensions[0]));
        var ranges = ReadColumn<long[,]>(rangeColumn, [(ulong)count, 2]);
        var detectedAt = ReadColumn<string[]>(file.Dataset("/metadata/acquisition/overflow_event_detected_at_utc"), [(ulong)count]);
        var reasons = hasReasons
            ? ReadColumn<string[]>(file.Dataset("/metadata/acquisition/overflow_event_reason"), [(ulong)count])
            : Enumerable.Repeat(RawAcquisitionDiscontinuityEvent.UsbBufferOverflowReason, count).ToArray();

        var events = new List<RawAcquisitionDiscontinuityEvent>(count);
        long previousEnd = segment.StartSampleIndex;
        for (var index = 0; index < count; index++)
        {
            var start = ranges[index, 0];
            var end = ranges[index, 1];
            if (committedCount.HasValue && start >= segment.EndSampleIndex) break;
            if (committedCount.HasValue) end = Math.Min(end, segment.EndSampleIndex);
            if (start < segment.StartSampleIndex ||
                end > segment.EndSampleIndex ||
                end <= start ||
                start < previousEnd)
            {
                throw new InvalidDataException(
                    "Raw segment overflow event range is outside the segment or overlaps another event.");
            }

            events.Add(new RawAcquisitionDiscontinuityEvent(
                start,
                end,
                DateTimeOffset.Parse(
                    detectedAt[index],
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind),
                reasons[index]));
            previousEnd = end;
        }

        return events;

        T ReadColumn<T>(IH5Dataset column, ulong[] expected)
        {
            var dimensions = column.Space.Dimensions;
            if (dimensions.SequenceEqual(expected)) return column.Read<T>();
            if (!committedCount.HasValue || dimensions.Length != expected.Length || dimensions[0] < expected[0] ||
                (dimensions.Length == 2 && dimensions[1] != expected[1]))
                throw new InvalidDataException("Raw segment overflow event metadata shape is invalid.");
            // A forced exit can leave allocated but unpublished rows after this prefix.
            var prefix = new HyperslabSelection(expected.Length, new ulong[expected.Length], expected);
            return column.Read<T>(fileSelection: prefix, memoryDims: expected);
        }
    }

    private static bool RangesOverlap(
        (long Start, long End) left,
        (long Start, long End) right)
    {
        return left.Start < right.End && right.Start < left.End;
    }

    private static RealtimeDemodulationSettings ReadSettings(IH5Group file)
    {
        var sampleRate = file.Dataset("/metadata/acquisition/sample_rate_hz").Read<int>();
        var frequency = file.LinkExists("/metadata/excitation/actual_frequency_hz")
            ? file.Dataset("/metadata/excitation/actual_frequency_hz").Read<double>()
            : file.Dataset("/metadata/excitation/frequency_hz").Read<int>();
        var channelCycles = file.LinkExists("/metadata/excitation/effective_channel_cycles")
            ? file.Dataset("/metadata/excitation/effective_channel_cycles").Read<double>()
            : file.Dataset("/metadata/excitation/channel_cycles").Read<double>();
        var adRange = (Usb2070AdRange)file.Dataset("/metadata/acquisition/ad_range_code").Read<int>();
        var framesPerBlock = file.LinkExists("/metadata/demodulation/frames_per_block")
            ? file.Dataset("/metadata/demodulation/frames_per_block").Read<int>()
            : 3;
        var minimumAcceptedFrames = file.LinkExists("/metadata/demodulation/minimum_accepted_frames")
            ? file.Dataset("/metadata/demodulation/minimum_accepted_frames").Read<int>()
            : framesPerBlock;
        var discardLeading = file.LinkExists("/metadata/demodulation/discard_leading_cycles")
            ? file.Dataset("/metadata/demodulation/discard_leading_cycles").Read<double>()
            : 0.0;
        var discardTrailing = file.LinkExists("/metadata/demodulation/discard_trailing_cycles")
            ? file.Dataset("/metadata/demodulation/discard_trailing_cycles").Read<double>()
            : 0.0;
        var interference = file.LinkExists("/metadata/demodulation/interference_frequency_hz")
            ? file.Dataset("/metadata/demodulation/interference_frequency_hz").Read<double[]>()
            : [];
        return new RealtimeDemodulationSettings(
            sampleRate,
            frequency,
            channelCycles,
            framesPerBlock: framesPerBlock,
            minimumAcceptedFrames: minimumAcceptedFrames,
            discardLeadingCycles: discardLeading,
            discardTrailingCycles: discardTrailing,
            interferenceFrequencyHz: interference,
            adRange: adRange);
    }

    private static bool SettingsMatch(
        RealtimeDemodulationSettings left,
        RealtimeDemodulationSettings right)
    {
        return left.SampleRateHz == right.SampleRateHz &&
            left.ExcitationFrequencyHz == right.ExcitationFrequencyHz &&
            left.ChannelCycles == right.ChannelCycles &&
            left.FramesPerBlock == right.FramesPerBlock &&
            left.MinimumAcceptedFrames == right.MinimumAcceptedFrames &&
            left.DiscardLeadingCycles == right.DiscardLeadingCycles &&
            left.DiscardTrailingCycles == right.DiscardTrailingCycles &&
            left.AdRange == right.AdRange &&
            left.InterferenceFrequencyHz.SequenceEqual(right.InterferenceFrequencyHz);
    }

    private static int SelectBlockNumber(
        RealtimeDemodulatedBlock block,
        IReadOnlyList<ProcessingBlockCatalogRecord> existing,
        HashSet<int> usedBlockNumbers,
        ref int nextBlockNumber)
    {
        var sameRange = existing.FirstOrDefault(candidate =>
            candidate.SourceStartSampleIndex == block.StartSampleIndex &&
            candidate.SourceEndSampleIndex == block.EndSampleIndex);
        if (sameRange is not null)
        {
            return sameRange.BlockNumber;
        }

        if (usedBlockNumbers.Add(block.BlockNumber))
        {
            return block.BlockNumber;
        }

        while (!usedBlockNumbers.Add(nextBlockNumber))
        {
            nextBlockNumber++;
        }

        return nextBlockNumber++;
    }

    private static long CalculateCoveredRows(IEnumerable<(long Start, long End)> ranges)
    {
        var ordered = ranges.OrderBy(range => range.Start).ThenBy(range => range.End).ToArray();
        if (ordered.Length == 0)
        {
            return 0;
        }

        long total = 0;
        var start = ordered[0].Start;
        var end = ordered[0].End;
        foreach (var range in ordered.Skip(1))
        {
            if (range.Start > end)
            {
                total = checked(total + end - start);
                start = range.Start;
                end = range.End;
            }
            else
            {
                end = Math.Max(end, range.End);
            }
        }

        return checked(total + end - start);
    }
}

public sealed record ExperimentDemodCatchUpReport(
    Guid ExperimentRunId,
    long RawSampleRows,
    long DemodCoveredRows,
    long PendingRawRows,
    int RecoveredBlockCount,
    int SkippedBlockCount,
    int FailedBlockCount,
    int MissingSegmentCount,
    string DemodStatus,
    long DiscardedRawRows = 0);
