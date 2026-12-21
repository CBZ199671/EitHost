using EitHost.Core.Analysis;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Reconstruction;
using EitHost.Core.Storage.Catalog;
using EitHost.Core.Storage.Frames;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed record ReplayRoiProgress(string Phase, int CompletedFrameCount, int TotalFrameCount);

/// <summary>One loaded run, reconstruction revision, frame index and reference history.</summary>
internal sealed class ReplayRoiCalculator(
    IImagingReplaySource runSource,
    ImagingRunDetail detail,
    IReadOnlyList<ImagingFrameIndexEntry> frames,
    IReadOnlyDictionary<int, string> referenceLockKinds,
    Action<string> diagnostic) : IDisposable
{
    private const int CurveLimit = 8;
    private const int PointLimit = 96_000;
    private readonly object lifetime = new();
    private readonly ReplayRoiFrameCache? frameCache = runSource is ReconstructionLaneReplaySource || detail.EndedAt is not null
        ? new(diagnostic) : null;
    private readonly LinkedList<(RoiSelectionSnapshot Key, ReplayRoiCalculationResult Result)> recent = [];
    private int cachedPoints;
    private ReplayRoiTimelineEntry[]? savedTimeline;
    private RoiConductivityAnalyzer.PreparedMesh? mesh;
    private FixedRoiGrid? savedGrid;
    private ReplayRoiCalculationResult? fixedResult;
    private bool active;
    private bool disposed;

    internal ReplayRoiCalculationResult Calculate(RoiSelectionSnapshot roi, FixedRoiGrid grid,
        IProgress<ReplayRoiProgress>? progress, CancellationToken cancellationToken)
    {
        lock (lifetime)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            // The command serializes requests. Disposal may race with its last cancelled read.
            if (active) throw new InvalidOperationException("An ROI calculation is already running.");
            active = true;
        }
        try
        {
            if (frameCache is null) return Compute(roi, grid, progress, cancellationToken);
            if (roi.FixedCell is not null)
            {
                if (ReferenceEquals(grid, savedGrid) && fixedResult is { } saved)
                {
                    var series = RoiVisualizationEngine.CreateFixedRoiCurveSeries(grid, detail.SetLabel, saved.FixedSamples, roi);
                    RoiVisualizationEngine.MarkTrustedNeutralPoints(series, saved.TrustedNeutralBlocks);
                    return saved with { Curve = ReplayRoiCurve.Build(series) };
                }

                var calculated = Compute(roi, grid, progress, cancellationToken);
                savedGrid = grid;
                fixedResult = calculated;
                return calculated;
            }

            // Keep large fixed-grid histories only while that mode is active.
            if (fixedResult?.FixedSamples.Count > 4096) fixedResult = null;
            var key = roi with { Revision = 0 };
            for (var node = recent.First; node is not null; node = node.Next)
            {
                if (node.Value.Key != key) continue;
                recent.Remove(node);
                recent.AddFirst(node);
                var result = node.Value.Result;
                var curve = result.Curve;
                // Frozen chart geometry is independent of the edit counter. Export and
                // segment checks, however, need the current revision on every point.
                if (curve.Series.Count != 0 && curve.Series[0].RoiSelection != roi)
                {
                    var rebound = curve.Series.ConvertAll(p => p with { RoiSelection = roi });
                    result = result with { Curve = curve with { Series = rebound } };
                    node.Value = (key, result);
                }
                return result;
            }

            var current = Compute(roi, grid, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var count = current.Curve.Series.Count;
            if (count is > 0 and <= PointLimit)
            {
                while (recent.Count >= CurveLimit || cachedPoints + count > PointLimit)
                {
                    cachedPoints -= recent.Last!.Value.Result.Curve.Series.Count;
                    recent.RemoveLast();
                }
                cachedPoints += count;
                recent.AddFirst((key, current));
            }
            return current;
        }
        finally
        {
            lock (lifetime)
            {
                active = false;
                if (disposed) frameCache?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            disposed = true;
            if (!active) frameCache?.Dispose();
        }
    }

    private ReplayRoiTimelineEntry[] CreateTimeline()
    {
        var frameBlocks = frames.Select(frame => frame.BlockNumber).ToHashSet();
        var evidenceSource = runSource as ReconstructionLaneReplaySource;
        var allTrustedNeutralEvidence = evidenceSource is not null
            ? evidenceSource.ListRealtimeRoiEvidence()
            : [];
        var trustedNeutralEvidenceByBlock = allTrustedNeutralEvidence.ToDictionary(
            evidence => evidence.SourceBlockNumber);
        return frames
            .Select(frame => new ReplayRoiTimelineEntry(
                frame,
                evidenceSource?.HasPersistedLaneFrame(frame.BlockNumber) != true &&
                trustedNeutralEvidenceByBlock.TryGetValue(frame.BlockNumber, out var evidence)
                    ? evidence
                    : null))
            .Concat(allTrustedNeutralEvidence
                .Where(evidence => !frameBlocks.Contains(evidence.SourceBlockNumber))
                .Select(evidence => new ReplayRoiTimelineEntry(null, evidence)))
            .Concat(evidenceSource is null ? [] : evidenceSource.EnumerateLiveRoiGaps()
                .Where(gap => !frameBlocks.Contains(gap.Block.BlockNumber))
                .Select(gap => new ReplayRoiTimelineEntry(gap.Block, null, gap.Flag)))
            .OrderBy(item => item.CapturedAt)
            .ThenBy(item => item.BlockNumber)
            .ToArray();
    }

    private ReplayRoiFrameValues? ReadFrame(ImagingFrameIndexEntry entry,
        ReconstructionLaneReplaySource.RoiReader? reader, CancellationToken cancellationToken)
    {
        if (frameCache is not null && frameCache.TryRead(entry.BlockNumber, out var cached)) return cached;
        ReplayRoiFrameValues values;
        if (reader is not null)
        {
            if (!entry.HasConductivity || reader.Read(entry.BlockNumber, cancellationToken) is not { } laneFrame)
                return null;
            values = new(laneFrame.Conductivity, laneFrame.ReferenceEpoch, laneFrame.MeasurementFlag,
                entry.CapturedAt, entry.QualityWeight);
        }
        else
        {
            var frame = runSource.GetFrame(detail.ImagingRunId, entry.BlockNumber);
            if (frame?.Conductivity is not { Length: > 0 } conductivity) return null;
            values = new(conductivity, frame.ReferenceEpoch,
                ContactImagingPolicy.FromEvidence(frame.MeasurementFlag, frame.ElectrodeStates),
                frame.CapturedAt, frame.QualityWeight);
        }
        frameCache?.Remember(entry.BlockNumber, values);
        return values;
    }

    private ReplayRoiCalculationResult Compute(RoiSelectionSnapshot roi, FixedRoiGrid grid,
        IProgress<ReplayRoiProgress>? progress, CancellationToken cancellationToken)
    {
        var evidenceSource = runSource as ReconstructionLaneReplaySource;
        var timeline = frameCache is null ? CreateTimeline() : savedTimeline ??= CreateTimeline();
        var trustedNeutralEvidenceCount = timeline.Count(item => item.TrustedNeutralEvidence is not null);
        var points = new List<RoiCurvePoint>(timeline.Length);
        var fixedSamples = new List<FixedRoiTemporalSample>(roi.FixedCell is null ? 0 : timeline.Length);
        var paddingFraction = VisualizationGeometry.ImagePaddingFraction;
        var fixedCellIndex = roi.FixedCell is null ? -1 : RoiVisualizationEngine.GetFixedRoiCellIndex(grid, roi.FixedCell.Id);
        var neutralBlocks = new HashSet<int>();

        var parameterEntity = detail.ReconstructionParameterEntity;
        var neutralConductivity = Array.Empty<double>();
        if (trustedNeutralEvidenceCount > 0)
        {
            parameterEntity = ReconstructionMeshIndexMetadata.FromPersisted(
                detail.MeshIndexSchema,
                detail.ReconstructionParameterEntity,
                detail.LogicalMeshFingerprint,
                detail.OrderedIndexFingerprint,
                detail.MeshCoordinateDecimals,
                detail.MeshCoordinateQuantizationStep).ParameterEntity;
            neutralConductivity = Enumerable.Repeat(
                1.0,
                parameterEntity == ReconstructionParameterEntity.Node
                    ? detail.NodeCoords!.GetLength(0)
                    : detail.CellConnectivity!.GetLength(0)).ToArray();
        }
        IReadOnlyList<RoiConductivityMeasurement>? neutralFixedMeasurements = null;
        mesh ??= new RoiConductivityAnalyzer.PreparedMesh(detail.NodeCoords!, detail.CellConnectivity!, paddingFraction, parameterEntity);
        var measureGrid = fixedCellIndex >= 0 ? mesh.ForGrid(grid) : null;
        var measureRegion = roi.CustomDefinition is { } region ? mesh.ForRegion(region) : null;

        using (var laneReader = evidenceSource?.OpenRoiReader(detail))
        {
            for (var index = 0; index < timeline.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timelineEntry = timeline[index];
                var entry = timelineEntry.Frame;
                var evidence = timelineEntry.TrustedNeutralEvidence;
                double[] conductivity;
                int? referenceEpoch;
                string referenceLockKind;
                DateTimeOffset capturedAt;
                double qualityWeight;
                int blockNumber;
                var valueSource = RoiValueSource.InverseReconstruction;
                string? measurementFlag = null;
                if (evidence is not null)
                {
                    neutralBlocks.Add(evidence.SourceBlockNumber);
                    conductivity = neutralConductivity;
                    referenceEpoch = evidence.ReferenceEpoch;
                    referenceLockKind = evidence.ReferenceLockKind;
                    capturedAt = evidence.AcquiredAt;
                    qualityWeight = evidence.QualityWeight;
                    blockNumber = evidence.SourceBlockNumber;
                    valueSource = RoiValueSource.TrustedNeutral;
                }
                else if (entry is not null && ReadFrame(entry, laneReader, cancellationToken) is { } saved)
                {
                    blockNumber = entry.BlockNumber;
                    conductivity = saved.Conductivity;
                    referenceEpoch = saved.ReferenceEpoch;
                    referenceLockKind = RoiVisualizationEngine.ResolveReferenceLockKind(referenceEpoch, referenceLockKinds);
                    measurementFlag = saved.MeasurementFlag;
                    capturedAt = saved.CapturedAt;
                    qualityWeight = saved.QualityWeight;
                }
                else
                {
                    if (entry is not null && (timelineEntry.GapFlag is not null || evidenceSource?.IsMeasurementGap(entry.BlockNumber) == true))
                    {
                        var reason = timelineEntry.GapFlag ?? ContactImagingPolicy.Missing;
                        if (points.Count > 0 && !ContactImagingPolicy.IsGap(points[^1].MeasurementFlag))
                            points.Add(RoiVisualizationEngine.MissingPoint(points[^1], index + 1, entry.BlockNumber, entry.CapturedAt, reason));
                        if (fixedSamples.Count > 0 && !ContactImagingPolicy.IsGap(fixedSamples[^1].MeasurementFlag))
                            fixedSamples.Add(RoiVisualizationEngine.MissingSample(fixedSamples[^1], index + 1, entry.BlockNumber, entry.CapturedAt, reason));
                    }
                    ReportReplayRoiProgress(progress, "计算", index + 1, timeline.Length);
                    continue;
                }

                if (conductivity.Length == 0) continue;
                RoiConductivityMeasurement measurement;
                if (measureGrid is not null)
                {
                    var measurements = evidence is not null && neutralFixedMeasurements is not null
                        ? neutralFixedMeasurements : measureGrid(conductivity);
                    if (evidence is not null)
                    {
                        neutralFixedMeasurements ??= measurements;
                    }

                    fixedSamples.Add(FixedRoiTemporalSample.FromMeasurements(
                        index + 1,
                        blockNumber,
                        capturedAt,
                        qualityWeight,
                        measurements,
                        referenceEpoch,
                        referenceLockKind,
                        measurementFlag));
                    measurement = measurements[fixedCellIndex];
                }
                else
                {
                    measurement = measureRegion!(conductivity);
                }

                var point = RoiVisualizationEngine.CreateRoiCurvePointFromMeasurement(
                    detail.SetLabel, index + 1, blockNumber, capturedAt, qualityWeight,
                    referenceEpoch, referenceLockKind, measurement, roi, valueSource);
                if (point is not null)
                {
                    points.Add(point with { MeasurementFlag = measurementFlag });
                }

                ReportReplayRoiProgress(progress, "计算", index + 1, timeline.Length);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var analyses = RoiVisualizationEngine.AnalyzeFixedRoiEpochSegments(grid, fixedSamples);
        var positions = new Dictionary<int, (int, int)>(fixedSamples.Count);
        for (var epoch = 0; epoch < analyses.Count; epoch++)
        {
            var analyzedFrames = analyses[epoch].Frames;
            for (var i = 0; i < analyzedFrames.Count; i++)
                positions.TryAdd(analyzedFrames[i].BlockNumber, (epoch, i));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new ReplayRoiCalculationResult(ReplayRoiCurve.Build(points), fixedSamples, analyses, positions, neutralBlocks);
    }

    private static void ReportReplayRoiProgress(
        IProgress<ReplayRoiProgress>? progress,
        string phase,
        int completed,
        int total)
    {
        if (progress is not null && (completed == total || completed % Math.Max(16, total / 200) == 0))
        {
            progress.Report(new ReplayRoiProgress(phase, completed, total));
        }
    }

    private sealed record ReplayRoiTimelineEntry(
        ImagingFrameIndexEntry? Frame,
        RealtimeRoiEvidenceCatalogRecord? TrustedNeutralEvidence,
        string? GapFlag = null)
    {
        internal int BlockNumber => Frame?.BlockNumber
            ?? TrustedNeutralEvidence?.SourceBlockNumber
            ?? throw new InvalidOperationException("Replay ROI timeline entry has no source block.");

        internal DateTimeOffset CapturedAt => Frame?.CapturedAt
            ?? TrustedNeutralEvidence?.AcquiredAt
            ?? throw new InvalidOperationException("Replay ROI timeline entry has no timestamp.");
    }
}
