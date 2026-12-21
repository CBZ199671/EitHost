using EitHost.Core.Analysis;
using EitHost.App.ViewModels.Workspaces;

namespace EitHost.App.ViewModels;

internal sealed class RealtimePreviewStateStore
{
    private readonly Dictionary<string, RealtimeDevicePreviewCache> previewBySet =
        new(StringComparer.OrdinalIgnoreCase);
    private RealtimeRawPreviewSnapshot? pendingRaw;
    private RealtimeDemodPreviewSnapshot? pendingDemod;
    private RealtimeBoundaryFitPreviewSnapshot? pendingBoundaryFit;
    private RealtimeImagePreviewSnapshot? pendingImage;
    private RealtimeRoiPreviewSnapshot? pendingRoi;
    private Pseudo3dVisualizationPresentation? pendingPseudo3d;
    private RealtimeSignalPreviewSource? latestSignalSource;
    private string? pendingSummary;
    private string? pendingImageStats;
    private string? pendingReconstructionActivity;
    private string? pendingReferenceSummary;
    private string? pendingBaselineIntegritySummary;
    private string? pendingContactSummary;
    private string? pendingMultiFrequencySummary;
    private string? pendingDataQualityStatus;
    private string? pendingReferenceModeStatus;
    private string? pendingReconstructionQualityStatus;
    private string? pendingRoiReadinessStatus;
    private bool? pendingReferenceInvalidated;
    private readonly List<string> pendingLogLines = [];

    internal object Gate { get; } = new();

    internal IReadOnlyDictionary<string, RealtimeDevicePreviewCache> PreviewBySetUnsafe => previewBySet;

    // A device label can be reused by the next run. Check ownership under the
    // same lock used by Clear and publish, after taking the reference lock.
    internal bool TryCommitResultState(
        RealtimeRunState state,
        int? expectedDynamicGeneration,
        int? referenceEpoch,
        Action commit)
    {
        var committed = false;
        void CommitForCurrentRun()
        {
            lock (Gate)
            {
                if (state.VisualizationClosed || (previewBySet.TryGetValue(state.SetLabel, out var cache) &&
                    cache.ImagingRunId is { } runId && runId != state.Config?.ImagingRunId))
                {
                    return;
                }

                commit();
                committed = true;
            }
        }

        if (expectedDynamicGeneration is { } generation && referenceEpoch is { } epoch)
        {
            state.TryCommitReconstructionState(generation, epoch, CommitForCurrentRun);
        }
        else
        {
            CommitForCurrentRun();
        }

        return committed;
    }

    internal RealtimeRoiPreviewSnapshot? PendingRoiUnsafe
    {
        get => pendingRoi;
        set => pendingRoi = value;
    }

    internal Dictionary<string, List<RoiCurvePoint>> RoiSeriesBySet { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, List<FixedRoiTemporalSample>> FixedRoiSamplesBySet { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal sealed class FixedRoiFramePins
    {
        internal HashSet<int> Frames { get; } = [];
        internal int BaselineCount;
        internal int NeutralCount;
    }

    internal Dictionary<string, FixedRoiFramePins> FixedRoiPinnedFramesBySet { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, RoiCurvePoint> RoiNoiseAnchorsBySet { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RoiSessionHistory<RoiCurvePoint>> pastCurves = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RoiSessionHistory<FixedRoiTemporalSample>> fixedHistories = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, DeferredNeutralHistory> DeferredNeutralBySet { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal void ArchiveCurvePointUnsafe(string label, RoiCurvePoint point, Action<string> report)
    {
        if (!pastCurves.TryGetValue(label, out var history))
            pastCurves[label] = history = new(report);
        history.Append(point);
    }

    internal void ArchiveFixedSampleUnsafe(string label, FixedRoiTemporalSample sample, Action<string> report)
    {
        if (!fixedHistories.TryGetValue(label, out var history))
            fixedHistories[label] = history = new(report);
        history.Append(sample);
    }

    internal RoiHistorySnapshot<RoiCurvePoint>? CaptureCurve(string label)
    {
        lock (Gate)
        {
            if (!RoiSeriesBySet.TryGetValue(label, out var points) || points.Count == 0) return null;
            RoiHistorySnapshot<RoiCurvePoint> recent;
            if (pastCurves.TryGetValue(label, out var history)) recent = history.Capture(points);
            else
            {
                var snapshot = points.ToArray();
                recent = new(() => snapshot, () => { }, snapshot.Length);
            }

            return DeferredNeutralBySet.TryGetValue(label, out var earlier) ? earlier.WithCurveHistory(recent) : recent;
        }
    }

    internal RoiHistorySnapshot<FixedRoiTemporalSample>? CaptureFixed(string label)
    {
        lock (Gate)
        {
            if (fixedHistories.TryGetValue(label, out var history))
            {
                var recent = history.Capture();
                return DeferredNeutralBySet.TryGetValue(label, out var earlier) ? earlier.WithFixedHistory(recent) : recent;
            }
            if (!FixedRoiSamplesBySet.TryGetValue(label, out var samples) || samples.Count == 0) return null;
            var snapshot = samples.ToArray();
            return new(() => snapshot, () => { }, snapshot.Length);
        }
    }

    private void ClearHistoryUnsafe(string? label = null)
    {
        if (!string.IsNullOrWhiteSpace(label))
        {
            RoiNoiseAnchorsBySet.Remove(label);
            if (pastCurves.Remove(label, out var old)) old.Dispose();
            if (fixedHistories.Remove(label, out var fixedHistory)) fixedHistory.Dispose();
            if (DeferredNeutralBySet.Remove(label, out var earlier)) earlier.Dispose();
            return;
        }
        foreach (var history in pastCurves.Values) history.Dispose();
        foreach (var history in fixedHistories.Values) history.Dispose();
        foreach (var history in DeferredNeutralBySet.Values) history.Dispose();
        DeferredNeutralBySet.Clear();
        RoiNoiseAnchorsBySet.Clear();
        pastCurves.Clear();
        fixedHistories.Clear();
    }

    internal RealtimeDevicePreviewCache GetOrCreateUnsafe(string setLabel)
    {
        if (!previewBySet.TryGetValue(setLabel, out var cache))
        {
            cache = new RealtimeDevicePreviewCache();
            previewBySet[setLabel] = cache;
        }

        return cache;
    }

    internal void Clear(string? setLabel, bool clearsDisplayedSet, Guid? nextRunId = null)
    {
        lock (Gate)
        {
            ClearHistoryUnsafe(setLabel);
            if (!string.IsNullOrWhiteSpace(setLabel))
            {
                if (nextRunId is { } runId)
                {
                    previewBySet[setLabel] = new RealtimeDevicePreviewCache { ImagingRunId = runId };
                }
                else
                {
                    previewBySet.Remove(setLabel);
                }
                RoiSeriesBySet.Remove(setLabel);
                FixedRoiSamplesBySet.Remove(setLabel);
                FixedRoiPinnedFramesBySet.Remove(setLabel);
            }
            else
            {
                RoiSeriesBySet.Clear();
                FixedRoiSamplesBySet.Clear();
                FixedRoiPinnedFramesBySet.Clear();
            }

            if (string.IsNullOrWhiteSpace(setLabel) || clearsDisplayedSet)
            {
                ClearPendingUnsafe(clearLogs: true);
                latestSignalSource = null;
            }

            if (string.IsNullOrWhiteSpace(setLabel))
            {
                pendingPseudo3d = null;
            }
        }
    }

    internal void PublishPseudo3d(Pseudo3dVisualizationPresentation presentation)
    {
        lock (Gate)
        {
            pendingPseudo3d = presentation;
        }
    }

    internal void PublishImageStats(string setLabel, bool displayed, string stats)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).ImageStats = stats;
            if (displayed)
            {
                pendingImageStats = stats;
            }
        }
    }

    internal void PublishReconstructionActivity(string setLabel, bool displayed, string activity)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).ReconstructionActivity = activity;
            if (displayed)
            {
                pendingReconstructionActivity = activity;
            }
        }
    }

    internal void PublishReferenceInvalidated(string setLabel, bool displayed, bool invalidated)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).ReferenceInvalidated = invalidated;
            if (displayed)
            {
                pendingReferenceInvalidated = invalidated;
            }
        }
    }

    internal void PublishSummary(string setLabel, bool displayed, string summary)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).Summary = summary;
            if (displayed)
            {
                pendingSummary = summary;
            }
        }
    }

    internal bool ClearLowConfidenceImage(string setLabel, bool displayed)
    {
        lock (Gate)
        {
            var cache = GetOrCreateUnsafe(setLabel);
            if (cache.Image is not { LowConfidence: true } image)
            {
                return false;
            }

            var updated = image with { LowConfidence = false };
            cache.Image = updated;
            if (displayed)
            {
                pendingImage = updated;
            }

            return true;
        }
    }

    internal void PublishReferenceSummary(string setLabel, bool displayed, string summary)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).ReferenceSummary = summary;
            if (displayed)
            {
                pendingReferenceSummary = summary;
            }
        }
    }

    internal void PublishBaselineIntegritySummary(string setLabel, bool displayed, string summary)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).BaselineIntegritySummary = summary;
            if (displayed)
            {
                pendingBaselineIntegritySummary = summary;
            }
        }
    }

    internal void PublishContactSummary(string setLabel, bool displayed, string summary)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).ContactSummary = summary;
            if (displayed)
            {
                pendingContactSummary = summary;
            }
        }
    }

    internal void PublishMultiFrequencySummary(string setLabel, bool displayed, string summary)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).MultiFrequencySummary = summary;
            if (displayed)
            {
                pendingMultiFrequencySummary = summary;
            }
        }
    }

    internal void PublishQualityAxes(
        string setLabel,
        bool displayed,
        string? dataQuality,
        string? referenceMode,
        string? reconstructionQuality,
        string? roiReadiness)
    {
        lock (Gate)
        {
            var cache = GetOrCreateUnsafe(setLabel);
            cache.DataQualityStatus = dataQuality ?? cache.DataQualityStatus;
            cache.ReferenceModeStatus = referenceMode ?? cache.ReferenceModeStatus;
            cache.ReconstructionQualityStatus = reconstructionQuality ?? cache.ReconstructionQualityStatus;
            cache.RoiReadinessStatus = roiReadiness ?? cache.RoiReadinessStatus;
            if (displayed)
            {
                pendingDataQualityStatus = dataQuality;
                pendingReferenceModeStatus = referenceMode;
                pendingReconstructionQualityStatus = reconstructionQuality;
                pendingRoiReadinessStatus = roiReadiness;
            }
        }
    }

    internal void QueueLog(string line, int limit)
    {
        lock (Gate)
        {
            pendingLogLines.Add(line);
            while (pendingLogLines.Count > limit)
            {
                pendingLogLines.RemoveAt(0);
            }
        }
    }

    internal void PublishRaw(string setLabel, bool displayed, RealtimeRawPreviewSnapshot snapshot)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).Raw = snapshot;
            if (displayed)
            {
                pendingRaw = snapshot;
            }
        }
    }

    internal void PublishSignal(
        string setLabel,
        bool displayed,
        RealtimeSignalPreviewSource source,
        string summary,
        string viewMode,
        string demodDisplayMode)
    {
        lock (Gate)
        {
            var cache = GetOrCreateUnsafe(setLabel);
            cache.SignalSource = source;
            cache.Summary = summary;
            if (displayed)
            {
                latestSignalSource = source;
                pendingDemod = RealtimeVisualizationProjection.CreateRealtimeSignalPreviewSnapshot(
                    source,
                    viewMode,
                    demodDisplayMode);
                pendingSummary = summary;
            }
        }
    }

    internal void PublishBoundary(string setLabel, bool displayed, RealtimeBoundaryFitPreviewSnapshot snapshot)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).BoundaryFit = snapshot;
            if (displayed)
            {
                pendingBoundaryFit = snapshot;
            }
        }
    }

    internal void PublishImage(
        string setLabel,
        bool displayed,
        RealtimeImagePreviewSnapshot snapshot,
        string? summary)
    {
        lock (Gate)
        {
            var cache = GetOrCreateUnsafe(setLabel);
            cache.Image = snapshot;
            if (summary is not null)
            {
                cache.Summary = summary;
            }

            if (displayed)
            {
                pendingImage = snapshot;
                if (summary is not null)
                {
                    pendingSummary = summary;
                }
            }
        }
    }

    internal void PublishRoi(string setLabel, bool displayed, RealtimeRoiPreviewSnapshot snapshot)
    {
        lock (Gate)
        {
            GetOrCreateUnsafe(setLabel).Roi = snapshot;
            if (displayed)
            {
                pendingRoi = snapshot;
            }
        }
    }

    internal RealtimeDevicePreviewCache? SelectDisplay(string? setLabel)
    {
        lock (Gate)
        {
            var cache = !string.IsNullOrWhiteSpace(setLabel) && previewBySet.TryGetValue(setLabel, out var existing)
                ? existing.Clone()
                : null;
            latestSignalSource = cache?.SignalSource;
            ClearPendingUnsafe(clearLogs: false);
            return cache;
        }
    }

    internal RealtimeSignalPreviewSource? GetSignalSource(string? setLabel)
    {
        lock (Gate)
        {
            return setLabel is not null && previewBySet.TryGetValue(setLabel, out var cache)
                ? cache.SignalSource
                : latestSignalSource;
        }
    }

    internal RealtimePreviewPendingBatch TakePending(
        Func<Guid, bool>? hasPendingLivePresentation = null, Guid? completingRun = null)
    {
        lock (Gate)
        {
            // Backpressure belongs to one experiment. On its last UI flush the
            // final record must enter the FIFO before its revision is published.
            var heldImage = pendingImage?.LiveFrameCommit?.Frame.ExperimentRunId is { } runId &&
                runId != completingRun && hasPendingLivePresentation?.Invoke(runId) == true
                ? pendingImage : null;
            var batch = new RealtimePreviewPendingBatch(
                pendingRaw,
                pendingDemod,
                pendingBoundaryFit,
                heldImage is null ? pendingImage : null,
                pendingRoi,
                pendingSummary,
                pendingImageStats,
                pendingReconstructionActivity,
                pendingReferenceSummary,
                pendingBaselineIntegritySummary,
                pendingContactSummary,
                pendingMultiFrequencySummary,
                pendingDataQualityStatus,
                pendingReferenceModeStatus,
                pendingReconstructionQualityStatus,
                pendingRoiReadinessStatus,
                pendingReferenceInvalidated,
                pendingLogLines.Count == 0 ? [] : [.. pendingLogLines],
                pendingPseudo3d,
                LiveImageDeferred: heldImage is not null);
            pendingPseudo3d = null;
            ClearPendingUnsafe(clearLogs: true);
            pendingImage = heldImage;
            return batch;
        }
    }

    internal void ClearAllRoi()
    {
        lock (Gate)
        {
            ClearHistoryUnsafe();
            RoiSeriesBySet.Clear();
            FixedRoiSamplesBySet.Clear();
            FixedRoiPinnedFramesBySet.Clear();
            foreach (var cache in previewBySet.Values)
            {
                cache.Roi = null;
            }

            pendingRoi = null;
        }
    }

    private void ClearPendingUnsafe(bool clearLogs)
    {
        pendingRaw = null;
        pendingDemod = null;
        pendingBoundaryFit = null;
        pendingImage = null;
        pendingRoi = null;
        pendingSummary = null;
        pendingImageStats = null;
        pendingReconstructionActivity = null;
        pendingReferenceSummary = null;
        pendingBaselineIntegritySummary = null;
        pendingContactSummary = null;
        pendingMultiFrequencySummary = null;
        pendingDataQualityStatus = null;
        pendingReferenceModeStatus = null;
        pendingReconstructionQualityStatus = null;
        pendingRoiReadinessStatus = null;
        pendingReferenceInvalidated = null;
        if (clearLogs)
        {
            pendingLogLines.Clear();
        }
    }
}

internal sealed record RealtimePreviewPendingBatch(
    RealtimeRawPreviewSnapshot? Raw,
    RealtimeDemodPreviewSnapshot? Demod,
    RealtimeBoundaryFitPreviewSnapshot? BoundaryFit,
    RealtimeImagePreviewSnapshot? Image,
    RealtimeRoiPreviewSnapshot? Roi,
    string? Summary,
    string? ImageStats,
    string? ReconstructionActivity,
    string? ReferenceSummary,
    string? BaselineIntegritySummary,
    string? ContactSummary,
    string? MultiFrequencySummary,
    string? DataQualityStatus,
    string? ReferenceModeStatus,
    string? ReconstructionQualityStatus,
    string? RoiReadinessStatus,
    bool? ReferenceInvalidated,
    IReadOnlyList<string> LogLines,
    Pseudo3dVisualizationPresentation? Pseudo3d = null,
    bool LiveImageDeferred = false);
