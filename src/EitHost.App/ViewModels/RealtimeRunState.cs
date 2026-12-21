using EitHost.Core.Acquisition;
using EitHost.Core.Analysis;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Concurrency;
using EitHost.Core.Demodulation;
using EitHost.Core.Diagnostics;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Domain;
using EitHost.Core.Hardware.Dds;
using EitHost.Core.Hardware.Usb2070;
using EitHost.Core.Reconstruction;
using EitHost.Core.Storage.Frames;
using EitHost.Core.Storage.Hdf5;

namespace EitHost.App.ViewModels;

internal sealed class RealtimeRunState : ReferenceReconstructionCoordinator
{
    private const int ContactCalibrationMaximumFrames = 300;

    public RealtimeRunState(string setLabel)
        : base(setLabel, ContactCalibrationMaximumFrames)
    {
        RunCoordinator = new RealtimeRunCoordinator(setLabel);
    }

    internal RealtimeRunCoordinator RunCoordinator { get; }

    public CancellationTokenSource Cancellation => RunCoordinator.Cancellation;

    public Task? Task { get; set; }

    internal bool IsStopRequested => Cancellation.IsCancellationRequested;

    internal void RequestStop()
    {
        if (IsStopRequested) return;
        try
        {
            if (!RunCoordinator.RequestStop() && !IsStopRequested)
                Cancellation.Cancel();
        }
        catch (ObjectDisposedException) when (RunCoordinator.Snapshot.Phase == RealtimeRunPhase.Disposed)
        {
            // The UI completed this run after a background stop took its snapshot.
        }
    }

    internal RealtimeImagingRunConfig? Config { get; set; }
    internal (int BlockNumber, Pseudo3dAcquisitionStamp? Stamp)? LastBoundaryEvaluation { get; set; }
    // Committed by the reconstruction worker, observed by the acquisition
    // consumer. A new reference epoch starts with its own neutral gate.
    internal int ConfirmedBoundaryEpoch = -1;
    internal int DisplayedPendingChangeCount { get; set; }
    internal Exception? ReportedLoopFailure { get; set; }
    internal volatile bool InterruptedBySleep;
    internal RealtimeDdsCommandChannel? DdsCommands { get; set; }

    internal bool ExperimentCatalogRunStarted { get; set; }

    internal DateTimeOffset ExperimentStartedAt { get; set; }

    internal long TotalRawSamples
    {
        get => RunCoordinator.Snapshot.TotalRawSamples;
        set => RunCoordinator.RecordRawProgress(value);
    }

    internal void RecordAcquisitionDiscontinuity(RawAcquisitionDiscontinuityEvent discontinuity)
    {
        RunCoordinator.RecordAcquisitionDiscontinuity(discontinuity);
    }

    internal DateTimeOffset CalculateAcquiredAt(DateTimeOffset startedAt, long sampleIndex, int sampleRateHz)
    {
        return RunCoordinator.CalculateAcquiredAt(startedAt, sampleIndex, sampleRateHz);
    }

    internal int DemodPersistedBlocks;
    internal int DemodPersistenceFailures;
    internal bool BackendSessionWarmupPending;
    internal string? CanonicalMeshFingerprint;
    internal RealtimeRawRingBuffer? RawRingBuffer { get; set; }
    internal RealtimeRawChannelBuffer? RawPreviewBuffer { get; set; }
    internal Usb2070AcquisitionMetadata? RawRingAcquisitionMetadata { get; set; }
    internal LatestOnlyAsyncWorker<RealtimeVisualizationWorkItem>? VisualizationWorker { get; set; }
    private readonly object visualizationGate = new();
    private RealtimeVisualizationWorkItem? trailingImage;
    private Action<CancellationToken>? trailingRoi;
    private LatestOnlyAsyncWorker<Action<CancellationToken>>? roiWorker;
    internal FixedRoiTemporalAnalyzer.RollingWindow? FixedRoiWindow;
    private bool endingVisuals;
    internal volatile bool VisualizationClosed;

    internal bool QueueVisualization(RealtimeVisualizationWorkItem item)
    {
        lock (visualizationGate)
        {
            if (endingVisuals || VisualizationWorker is not { } worker) return false;
            // Remember just the latest valid result between display slots. A new
            // image or an explicit neutral presentation supersedes that result.
            trailingImage = !item.RenderImage && item.Result is not null ? item : null;
            return (!item.RenderImage && !item.RenderBoundaryFit) || worker.TryPost(item);
        }
    }

    internal void QueueRoiPreview(Action<CancellationToken>? render, bool defer, Action<string> diagnostic)
    {
        lock (visualizationGate)
        {
            if (endingVisuals) return;
            trailingRoi = defer ? render : null;
            if (!defer && render is not null) PostRoiUnsafe(render, diagnostic);
        }
    }

    private void PostRoiUnsafe(Action<CancellationToken> render, Action<string> diagnostic)
    {
        roiWorker ??= new((draw, token) =>
        {
            draw(token);
            return ValueTask.CompletedTask;
        }, ex => diagnostic($"{SetLabel} ROI preview failed: {ex}"));
        roiWorker.TryPost(render);
    }

    internal async Task CompleteVisualizationAsync(Action<string> diagnostic)
    {
        // The last persisted neutral evidence can be what binds the first
        // geometry. Finish those observations before closing the render queues.
        lock (PendingNeutralRoiGate)
        {
            NeutralIntakeClosed = true;
            try { FlushRemainingNeutral?.Invoke(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                diagnostic($"{SetLabel} final neutral ROI projection failed: {ex.Message}");
            }
            finally
            {
                FlushRemainingNeutral = null;
                PendingNeutralRoiSamples.Clear();
            }
        }

        LatestOnlyAsyncWorker<RealtimeVisualizationWorkItem>? images;
        LatestOnlyAsyncWorker<Action<CancellationToken>>? roi;
        lock (visualizationGate)
        {
            endingVisuals = true;
            images = VisualizationWorker;
            VisualizationWorker = null;
            if (trailingImage is { } last)
                images?.TryPost(last with { RenderImage = true });
            trailingImage = null;
            if (trailingRoi is { } final) PostRoiUnsafe(final, diagnostic);
            trailingRoi = null;
            roi = roiWorker;
            roiWorker = null;
        }
        // Drain independently within the existing shutdown window.
        try
        {
            await System.Threading.Tasks.Task.WhenAll(
                DrainVisualizationAsync(images, diagnostic), DrainVisualizationAsync(roi, diagnostic)).ConfigureAwait(false);
        }
        finally
        {
            VisualizationClosed = true;
            FixedRoiWindow = null;
        }
    }

    private async Task DrainVisualizationAsync<T>(LatestOnlyAsyncWorker<T>? worker, Action<string> diagnostic)
    {
        if (worker is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await worker.CompleteAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            worker.Cancel();
            diagnostic($"{SetLabel} visualization worker stop timeout");
            _ = DisposeWorkerAsync();
            return;
        }
        catch (Exception)
        {
            // DisposeAsync observes the same worker failure and releases its resources.
        }
        await DisposeWorkerAsync().ConfigureAwait(false);

        async Task DisposeWorkerAsync()
        {
            try { await worker.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { diagnostic($"{SetLabel} visualization worker cleanup failed: {exception}"); }
        }
    }

    internal VisualizationRenderer.RealtimeImageRasterCache ImageRasterCache { get; } = new();
    internal volatile RealtimeRoiGeometry? RoiGeometry;
    internal volatile RealtimeRoiMesh? RoiMesh;
    internal volatile double[]? NeutralRoiValues;
    internal object PendingNeutralRoiGate { get; } = new();
    internal Queue<RealtimeNeutralRoiSample> PendingNeutralRoiSamples { get; } = new();
    internal int PendingNeutralRevision;
    internal bool NeutralIntakeClosed;
    internal volatile Action? FlushRemainingNeutral;

    // One solve per layer can run while demodulation observes later blocks.
    // Hold at most the first gap behind it, without blocking the acquisition loop.
    private readonly object roiOrderGate = new();
    private (int Block, int Generation, int Epoch)? pendingRoiSolve;
    private RealtimeDemodulatedBlock? deferredRoiGap;

    internal void BeginRoiSolve(int blockNumber, int generation, int epoch)
    {
        lock (roiOrderGate)
            pendingRoiSolve = (blockNumber, generation, epoch);
    }

    internal bool TryDeferRoiGap(RealtimeDemodulatedBlock block, int generation, int epoch)
    {
        lock (roiOrderGate)
        {
            if (pendingRoiSolve is not { } solve || solve.Generation != generation ||
                solve.Epoch != epoch || solve.Block >= block.BlockNumber) return false;
            deferredRoiGap ??= block;
            return true;
        }
    }

    internal RealtimeDemodulatedBlock? EndRoiSolve()
    {
        lock (roiOrderGate)
        {
            var gap = deferredRoiGap;
            pendingRoiSolve = null;
            deferredRoiGap = null;
            return gap;
        }
    }

    internal EcdCwrConsecutiveCenteredWindow<RealtimeTemporalCandidate> TemporalWindow { get; } = new();
    internal RealtimeSampleContinuityMonitor SampleContinuity { get; } = new();
    internal int BlocksProcessed;
    internal int HighQualityBlocks;
    internal int LowQualityBlocks;
    internal int ConsecutiveLowQualityBlocks;
    internal int RawPreviewSliceMisses;
    internal int ConsecutivePairingMismatchBlocks;
    internal bool PairingMismatchWarningRaised;
    internal bool TimingMismatchWarningRaised;
    internal double[]? PreviousDemodulationReal208 { get; set; }
    internal double[]? PreviousDemodulationImaginary208 { get; set; }
    internal int PreviousDemodulationBlockNumber { get; set; }
    internal RealtimeDemodulationStepStability? LatestDemodulationStepStability { get; set; }
    internal long LastPreviewTicks;
    internal long LastDemodPreviewTicks;
    internal long LastBoundaryFitPreviewTicks;
    internal long LastImagePreviewTicks;
    internal long LastRoiPreviewTicks;
    internal long LastFixedRoiTemporalTicks;
    internal long LastStatusTicks;
    internal long LastContactAnalysisTicks;
    internal int SaturatedDriveMask;
    internal TimeDivisionContactContinuity ContactContinuity { get; } = new();
    internal bool ContactPreviewActive;
    internal bool MissingMeasurementWeights;
    internal bool LastDynamicFrameFlagged;
    internal long LastDisplayCompletedTicks;
    internal long DisplayFrameCount;
    internal double RenderEwmaMilliseconds;
    internal long ContactDiagnosticsRunCount;
    internal long ContactDiagnosticsSkippedCount;
    internal double LastContactDiagnosticElapsedMs;
    internal double MaxContactDiagnosticElapsedMs;
    internal long LastContactDiagnosticLogTicks;
    internal long LastSampleDiscontinuityLogTicks;
    internal long UnloggedSampleDiscontinuityCount;
    internal long UnloggedMissingSampleRows;
    internal long UnloggedUsbOverflowCount;
    internal RealtimeSampleDiscontinuity? LatestSampleDiscontinuity;
    internal bool SampleContinuityRecoveryPending;
    internal int LastContactDiagnosticSeverity = -1;
    internal bool ContactDiagnosticSystemEscalationLogged;
    internal bool LastContactDiagnosticWasDegraded;
    internal long PipelineDroppedBlocks;
    internal long PipelineDroppedSampleRows;
    internal long PipelineSampleGaps;
    internal long PipelineUsbOverflows;
    internal int PipelineQueuedSamples;
    internal int PipelineQueueHighWater;
    internal int PipelineCadenceRefreshRejected;
    internal long LastReconImageStatsTicks;
    internal long RawMetricLastTimestamp;
    internal long RawMetricLastAllocatedBytes;

    internal bool IsActive => RunCoordinator.IsActive || Task is { IsCompleted: false };
}

internal sealed record RealtimeTemporalCandidate(
    RealtimeDemodulatedBlock Block,
    double[] Target,
    double[] BaseWeights,
    string BaseWeightPolicyVersion,
    ElectrodeContactDiagnosticResult? ContactResult,
    EcdCwrWaveformTemplateDisplayPackage? TemplateDisplayPackage);

internal sealed record RealtimeImagingRunConfig(
    PairingSummaryItem Pairing,
    string SetLabel,
    string DdsPortName,
    Usb2070Device UsbDevice,
    DdsDacSettings DacSettings,
    DdsExcitationSettings ExcitationSettings,
    byte PgaGain,
    Usb2070AcquisitionSettings AcquisitionSettings,
    int ReadRows,
    int FramesPerBlock,
    int MinimumAcceptedFrames,
    double DemodDiscardLeadingCycles,
    double DemodDiscardTrailingCycles,
    double MeshSize,
    double DifferenceLambda,
    string ReconstructionRoute,
    bool CustomLambdaEnabled,
    string DifferenceOrientation,
    RealtimeStoragePolicy StoragePolicy,
    bool PersistReconstructionResults,
    bool EnableOutlierDetection,
    bool EnableOutlierCompensation,
    bool EnableTemporalDespiking,
    bool EnableDynamicKalman,
    string DynamicKalmanMode,
    string BackendProfile,
    Guid ImagingRunId,
    Hdf5ExcitationMetadata ExcitationMetadata,
    IReadOnlyList<double> InterferenceFrequencyHz,
    bool UseFrequencyDivisionLockIn,
    string ContactSubjectProfile,
    string ContactFirmwareBuildId,
    bool ContactHealthyCalibrationAuthorized,
    string PairingMapSummary,
    string ReferenceScalePolicy)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal Workspaces.Pseudo3dAcquisitionGroup? TimeDivisionGroup { get; init; }
    internal string? PhysicsComplexPrecision { get; init; }
    internal PhysicsPhaseCalibration? PhaseCalibration { get; init; }
    internal PhaseTestSettings PhaseSettings => new(DacSettings.ActualFrequencyHz, AcquisitionSettings.SampleRateHz,
        PgaGain, AcquisitionSettings.Range.ToString(), ExcitationSettings.ChannelCycles);
    internal bool SupportsPhaseStandard => TimeDivisionGroup is null && !UseFrequencyDivisionLockIn &&
        ExcitationSettings.Mode == DdsExcitationMode.Adjacent &&
        AcquisitionSettings.EnabledOneBasedChannels.SequenceEqual(Enumerable.Range(1, 16));
    internal bool RequiresBoundaryPhasors => PhysicsComplexPrecision is not null ||
        EitHost.Core.Reconstruction.Neural.NeuralRoutes.IsNeural(ReconstructionRoute);
    internal bool UsesTimeDivisionPhysics => TimeDivisionGroup is not null &&
        !EitHost.Core.Reconstruction.Neural.NeuralRoutes.IsNeural(ReconstructionRoute);
    public Guid? TimeDivisionSessionId => TimeDivisionGroup?.SessionId;
    public string? TimeDivisionProfile => TimeDivisionGroup is null ? null : Pseudo3dAcquisitionProfile.Version;

    internal bool PersistRawAcquisitionHdf5 => StoragePolicy.PersistContinuousRaw;

    internal bool PersistImagingFrames => StoragePolicy.PersistImagingFrames;
    internal bool RetainBackendExchange => PersistImagingFrames && PersistReconstructionResults;

    internal bool PersistAllDemodulatedBlocks => StoragePolicy.PersistAllDemodulatedBlocks;
}
