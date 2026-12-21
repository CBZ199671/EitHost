using EitHost.Core.Application.Experiments;
using System.Text.Encodings.Web;
using System.Text.Json;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Hardware.Usb2070;
using EitHost.Core.Reconstruction;
using EitHost.Core.Storage.Catalog;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed record ExperimentRunLifecycleCallbacks(
    Action<string> Diagnostic,
    Action<Guid, string> BeginDiagnosticMirror,
    Action<Guid> EndDiagnosticMirror,
    Action<Guid, string> RunDiagnostic,
    Action RefreshRuns,
    Action<string> PublishStatus,
    Action<string> PublishCatchUpProgress,
    Action<Guid>? OfflinePublished = null);

internal sealed class ExperimentRunLifecycleController
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private readonly DataRootLayout dataLayout;
    private readonly ExperimentCatalog experimentCatalog;
    private readonly ExperimentDemodCatchUpService demodCatchUpService;
    private readonly ExperimentOfflineCompleteService offlineCompleteService;
    private readonly ExperimentRunOperationGate operationGate;
    private readonly Guid sessionId;
    private readonly ExperimentRunLifecycleCallbacks callbacks;
    private readonly object catchUpGate = new();
    private readonly HashSet<Guid> queuedCatchUpRuns = [];
    private readonly SemaphoreSlim offlineCompleteGate = new(1, 1);
    private CancellationTokenSource? catchUpCancellation;
    private Task catchUpTask = Task.CompletedTask;
    private bool shuttingDown;

    internal bool IsCatchUpRunning
    {
        get
        {
            lock (catchUpGate)
            {
                return queuedCatchUpRuns.Count > 0;
            }
        }
    }

    /// <summary>
    /// Requests that the manual offline-complete job stops after its current block. Its staged
    /// revision remains resumable and is never exposed as a published replay lane.
    /// </summary>
    internal void CancelCatchUp()
    {
        CancellationTokenSource? active;
        lock (catchUpGate)
        {
            active = catchUpCancellation;
        }

        try { active?.Cancel(); }
        catch (ObjectDisposedException) { /* The job finished while cancellation was being requested. */ }
    }

    internal Task StopForShutdownAsync()
    {
        Task drain;
        lock (catchUpGate)
        {
            shuttingDown = true;
            drain = catchUpTask;
        }

        CancelCatchUp();
        return drain;
    }

    internal ExperimentRunLifecycleController(
        DataRootLayout dataLayout,
        ExperimentCatalog experimentCatalog,
        ExperimentDemodCatchUpService demodCatchUpService,
        ExperimentOfflineCompleteService offlineCompleteService,
        ExperimentRunOperationGate operationGate,
        Guid sessionId,
        ExperimentRunLifecycleCallbacks callbacks)
    {
        this.dataLayout = dataLayout ?? throw new ArgumentNullException(nameof(dataLayout));
        this.experimentCatalog = experimentCatalog ?? throw new ArgumentNullException(nameof(experimentCatalog));
        this.demodCatchUpService = demodCatchUpService ?? throw new ArgumentNullException(nameof(demodCatchUpService));
        this.offlineCompleteService = offlineCompleteService ?? throw new ArgumentNullException(nameof(offlineCompleteService));
        this.operationGate = operationGate ?? throw new ArgumentNullException(nameof(operationGate));
        this.sessionId = sessionId;
        this.callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
    }

    internal void RegisterConfig(RealtimeImagingRunConfig config, RealtimeRunState state)
    {
        if (!config.PersistAllDemodulatedBlocks || state.ContactOperatingFingerprint is null)
        {
            return;
        }

        var match = state.AdaptiveContactProfileMatch;
        var runConfig = new ExperimentRunConfigRecord(
            config.ImagingRunId,
            config.ReconstructionRoute,
            config.DifferenceLambda,
            config.CustomLambdaEnabled,
            config.MeshSize,
            config.DacSettings.ActualFrequencyHz,
            state.ExecutionReceipt?.CalculateEffectiveChannelCycles(config.DacSettings.ActualFrequencyHz)
                ?? config.ExcitationSettings.ChannelCycles,
            config.AcquisitionSettings.SampleRateHz,
            config.DifferenceOrientation,
            ReconstructionScale.ModelRelative,
            EcdCwrReferenceScalePolicy.UsesCommonScaleNormalization(config.ReferenceScalePolicy)
                ? ReconstructionScale.CommonScaleNormalizedRelativeProvenance
                : ReconstructionScale.NormalizedModelProvenance,
            config.ReferenceScalePolicy,
            JsonSerializer.Serialize(state.ContactOperatingFingerprint, JsonOptions),
            match?.Profile?.ProfileId,
            RealtimeContactDiagnosticController.CreateAdaptiveContactThresholdMode(match),
            config.DacSettings.FrequencyHz,
            config.DacSettings.ActualFrequencyHz,
            config.DacSettings.FrequencyTuningWord,
            state.ExecutionReceipt?.RequestedTimeUs,
            state.ExecutionReceipt?.EffectiveTimeUs,
            (int)config.AcquisitionSettings.Range,
            Usb2070VoltageScale.GetFullSpanVolts(config.AcquisitionSettings.Range),
            Usb2070VoltageScale.GetLsbVolts(config.AcquisitionSettings.Range));
        experimentCatalog.SaveRunConfig(runConfig);
        experimentCatalog.SavePipelineManifest(ReconstructionPipelineManifestFactory.CreateRecording(
            config,
            state,
            runConfig,
            DateTimeOffset.UtcNow));
    }

    internal void BeginRun(RealtimeImagingRunConfig config, RealtimeRunState state)
    {
        if (!config.PersistImagingFrames && !config.PersistRawAcquisitionHdf5)
        {
            return;
        }

        var startedAt = DateTimeOffset.UtcNow;
        var runDirectory = dataLayout.GetRunRelativeDirectory(config.ImagingRunId, startedAt);
        dataLayout.EnsureRunDirectory(config.ImagingRunId, startedAt);
        experimentCatalog.BeginRun(ExperimentRunRecord.CreateRecording(
            config.ImagingRunId,
            sessionId,
            config.SetLabel,
            startedAt,
            config.StoragePolicy.Value,
            runDirectory));
        state.ExperimentCatalogRunStarted = true;
        state.ExperimentStartedAt = startedAt;
        if (config.TimeDivisionGroup is { } group)
        {
            experimentCatalog.RegisterPseudo3dMember(config.ImagingRunId, group.SessionId, group.GetSlot(config.SetLabel));
            callbacks.RefreshRuns();
        }
        callbacks.BeginDiagnosticMirror(config.ImagingRunId, runDirectory);
        callbacks.Diagnostic(
            $"{config.SetLabel} experiment begin id={config.ImagingRunId:D} directory={runDirectory}");
    }

    internal void CompleteRun(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        Exception? failure)
    {
        if (!state.ExperimentCatalogRunStarted)
        {
            return;
        }

        try
        {
            if (state.InterruptedBySleep)
            {
                callbacks.Diagnostic($"{config.SetLabel} system sleep interrupted acquisition id={config.ImagingRunId:D}");
                failure ??= new InvalidOperationException("系统睡眠中断采集，请检查设备并重新开始采集。");
            }
            var coverage = experimentCatalog.GetCoverage(config.ImagingRunId);
            var rawStatus = !config.PersistRawAcquisitionHdf5
                ? "not_requested"
                : failure is not null || state.RunCoordinator.Snapshot.UsbOverflowCount > 0
                    ? "incomplete"
                    : coverage.RawSampleRows == 0
                        ? "empty"
                        : coverage.RawSampleRows == state.TotalRawSamples ? "complete" : "incomplete";
            var demodStatus = !config.PersistAllDemodulatedBlocks
                ? "not_requested"
                : coverage.DemodFailedCount > 0 || state.DemodPersistenceFailures > 0 ||
                  state.RunCoordinator.Snapshot.UsbOverflowCount > 0
                    ? "incomplete"
                    : state.PipelineDroppedSampleRows == 0 && state.PipelineDroppedBlocks == 0 &&
                      coverage.DemodReadyCount == state.BlocksProcessed
                        ? "complete"
                        : "pending";
            var reconstructionStatus = !config.PersistImagingFrames
                ? config.PersistAllDemodulatedBlocks ? "pending" : "not_requested"
                : coverage.ReconstructionFailedCount > 0
                    ? "incomplete"
                    : coverage.ReconstructionReadyCount > 0 && coverage.ReconstructionPendingCount == 0
                        ? "complete"
                        : coverage.ReconstructionReadyCount > 0
                            ? "partial"
                            : "pending";
            experimentCatalog.SetRunStageStatuses(
                config.ImagingRunId,
                rawStatus,
                demodStatus,
                reconstructionStatus);
            FinalizePipelineManifest(config);
            var failureMessage = failure?.Message ?? (state.DemodPersistenceFailures > 0
                ? $"{state.DemodPersistenceFailures} 个解调块保存失败。"
                : null);
            experimentCatalog.EndRun(
                config.ImagingRunId,
                DateTimeOffset.UtcNow,
                failureMessage is null ? ExperimentCatalog.CompletedStatus : ExperimentCatalog.FailedStatus,
                failureMessage);
            state.ExperimentCatalogRunStarted = false;
            callbacks.Diagnostic(
                $"{config.SetLabel} experiment end id={config.ImagingRunId:D} " +
                $"status={(failureMessage is null ? ExperimentCatalog.CompletedStatus : ExperimentCatalog.FailedStatus)} " +
                $"raw={rawStatus} demod={demodStatus} reconstruction={reconstructionStatus} " +
                $"raw_rows_saved={coverage.RawSampleRows} raw_rows_received={state.TotalRawSamples} " +
                $"demod_blocks_saved={coverage.DemodReadyCount} demod_blocks_processed={state.BlocksProcessed}");
            callbacks.RefreshRuns();
        }
        catch (Exception ex)
        {
            callbacks.Diagnostic(
                $"{config.SetLabel} experiment end catalog failed id={config.ImagingRunId:D}: {ex.Message}");
        }
        finally
        {
            callbacks.EndDiagnosticMirror(config.ImagingRunId);
        }
    }

    private void FinalizePipelineManifest(RealtimeImagingRunConfig config)
    {
        try
        {
            var recording = experimentCatalog.GetPipelineManifest(config.ImagingRunId);
            if (recording is null)
            {
                return;
            }

            var finalized = ReconstructionPipelineManifestFactory.Finalize(
                recording,
                experimentCatalog,
                dataLayout,
                DateTimeOffset.UtcNow);
            experimentCatalog.SavePipelineManifest(finalized);
            callbacks.Diagnostic(
                $"{config.SetLabel} pipeline manifest {finalized.Status} fingerprint={finalized.AlgorithmFingerprint}" +
                (string.IsNullOrWhiteSpace(finalized.UnavailableReason)
                    ? string.Empty
                    : $" reason={finalized.UnavailableReason}"));
        }
        catch (Exception ex)
        {
            callbacks.Diagnostic(
                $"{config.SetLabel} pipeline manifest finalization failed: {ex.Message}; offline-complete disabled");
        }
    }

    internal void QueueCatchUp(Guid experimentRunId, string setLabel, string reason)
    {
        IDisposable operationLease;
        lock (catchUpGate)
        {
            if (shuttingDown || !catchUpTask.IsCompleted || !queuedCatchUpRuns.Add(experimentRunId))
            {
                return;
            }

            try
            {
                operationLease = operationGate.Enter(
                    experimentRunId,
                    ExperimentRunOperation.OfflineCatchUp);
            }
            catch (ExperimentRunOperationConflictException ex)
            {
                queuedCatchUpRuns.Remove(experimentRunId);
                callbacks.PublishStatus(
                    $"{setLabel} 离线追赶暂未启动：实验正在执行 {ex.ActiveOperation} 操作。");
                return;
            }

            catchUpTask = RunCatchUpAsync(experimentRunId, setLabel, reason, operationLease);
        }
    }

    internal OfflineCompletePreflight PreflightOfflineComplete(Guid experimentRunId) =>
        offlineCompleteService.Preflight(experimentRunId);

    internal OfflineRevisionDeletionReport DeleteOfflineCompleteRevision(
        Guid experimentRunId,
        string revisionId)
    {
        using var operationLease = operationGate.Enter(
            experimentRunId,
            ExperimentRunOperation.Delete);
        return offlineCompleteService.DeleteRevision(experimentRunId, revisionId);
    }

    private async Task RunCatchUpAsync(
        Guid experimentRunId,
        string setLabel,
        string reason,
        IDisposable operationLease)
    {
        using var cancellation = new CancellationTokenSource();
        lock (catchUpGate)
        {
            catchUpCancellation = cancellation;
        }

        // The callback already dispatches to the UI. A second asynchronous hop can
        // deliver an old progress update after the final idle notification.
        var progress = new CatchUpProgress(
            update => callbacks.PublishCatchUpProgress(DescribeProgress(setLabel, update)));
        try
        {
            if (UsePublishedOfflineComplete(experimentRunId, setLabel))
            {
                return;
            }
            callbacks.PublishCatchUpProgress($"{setLabel} 离线完整重算：正在补齐原始解调…");
            var report = await Task
                .Run(
                    () => demodCatchUpService.Run(experimentRunId, progress, cancellation.Token),
                    cancellation.Token)
                .ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (report.RecoveredBlockCount != 0 ||
                !string.Equals(report.DemodStatus, "complete", StringComparison.Ordinal) ||
                !experimentCatalog.GetOfflinePipelineReadiness(experimentRunId).Available)
            {
                RefreshPipelineManifestInputs(experimentRunId, setLabel);
            }
            if (UsePublishedOfflineComplete(experimentRunId, setLabel))
            {
                return;
            }
            var preflight = offlineCompleteService.Preflight(experimentRunId);
            if (!preflight.CanStart)
            {
                callbacks.RunDiagnostic(
                    experimentRunId,
                    $"{setLabel} offline-complete unavailable {reason} run={experimentRunId:D}: {preflight.Reason}");
                callbacks.RefreshRuns();
                callbacks.PublishStatus($"{setLabel} 无法等价生成离线完整回放：{preflight.Reason}");
                return;
            }

            OfflineCompleteReport reconstructionReport;
            await offlineCompleteGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                reconstructionReport = await offlineCompleteService
                    .RunAsync(experimentRunId, progress, cancellation.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                offlineCompleteGate.Release();
            }

            callbacks.RunDiagnostic(
                experimentRunId,
                $"{setLabel} catch-up {reason} run={experimentRunId:D} recovered={report.RecoveredBlockCount} " +
                $"skipped={report.SkippedBlockCount} discardedRows={report.DiscardedRawRows} " +
                $"pendingRows={report.PendingRawRows} failures={report.FailedBlockCount} " +
                $"missingSegments={report.MissingSegmentCount} status={report.DemodStatus}; " +
                $"offlineRevision={reconstructionReport.RevisionId} published={reconstructionReport.Published} " +
                $"reconstructed={reconstructionReport.ReconstructedCount} neutral={reconstructionReport.NeutralCount} " +
                $"excluded={reconstructionReport.ExcludedCount} status={reconstructionReport.Status}");
            callbacks.RefreshRuns();
            if (reconstructionReport.Published) callbacks.OfflinePublished?.Invoke(experimentRunId);
            callbacks.PublishStatus(
                report.PendingRawRows == 0 &&
                report.FailedBlockCount == 0 &&
                reconstructionReport.Published
                    ? $"{setLabel} 离线完整版本已发布：解调补齐 {report.RecoveredBlockCount} 块；" +
                      $"重构 {reconstructionReport.ReconstructedCount} 帧，中性 {reconstructionReport.NeutralCount} 帧，" +
                      $"排除 {reconstructionReport.ExcludedCount} 帧。"
                    : $"{setLabel} 离线完整重算未发布：{reconstructionReport.UnavailableReason ?? reconstructionReport.Status}");
        }
        catch (OperationCanceledException)
        {
            callbacks.RunDiagnostic(
                experimentRunId,
                $"{setLabel} catch-up canceled {reason} run={experimentRunId:D}");
            callbacks.PublishStatus(
                $"{setLabel} 离线完整重算已取消；暂存 revision 未发布，可稍后继续。");
        }
        catch (Exception ex)
        {
            callbacks.RunDiagnostic(
                experimentRunId,
                $"{setLabel} catch-up failed {reason} run={experimentRunId:D}: {ex}");
            callbacks.PublishStatus($"{setLabel} 离线完整重算失败：{ex.Message}");
        }
        finally
        {
            lock (catchUpGate)
            {
                queuedCatchUpRuns.Remove(experimentRunId);
                if (ReferenceEquals(catchUpCancellation, cancellation))
                {
                    catchUpCancellation = null;
                }
            }

            operationLease.Dispose();
            callbacks.PublishCatchUpProgress(string.Empty);
        }
    }

    internal bool UsePublishedOfflineComplete(Guid experimentRunId, string setLabel)
    {
        var preflight = offlineCompleteService.Preflight(experimentRunId);
        if (preflight.PublishedRevisionId is not { } revisionId)
        {
            return false;
        }

        callbacks.RunDiagnostic(experimentRunId,
            $"{setLabel} offline-complete reused run={experimentRunId:D} revision={revisionId}");
        callbacks.RefreshRuns();
        callbacks.OfflinePublished?.Invoke(experimentRunId);
        callbacks.PublishStatus($"{setLabel} 离线结果已就绪。请点击下方“离线回放”查看。");
        return true;
    }

    private sealed class CatchUpProgress(Action<ExperimentCatchUpProgress> report) : IProgress<ExperimentCatchUpProgress>
    {
        public void Report(ExperimentCatchUpProgress value) => report(value);
    }

    private static string DescribeProgress(string setLabel, ExperimentCatchUpProgress update)
    {
        var phase = update.Phase switch
        {
            ExperimentCatchUpPhase.Demodulating => "补解调",
            ExperimentCatchUpPhase.Preparing => "准备重构输入",
            _ => "完整重构"
        };
        var unit = update.Phase == ExperimentCatchUpPhase.Demodulating ? "段" : "块";
        return update.TotalUnits <= 0
            ? $"{setLabel} 离线完整重算 · {phase}：无待处理{unit}。"
            : $"{setLabel} 离线完整重算 · {phase} {update.CompletedUnits}/{update.TotalUnits} {unit}" +
              $"（{update.CompletedFraction:P0}）";
    }

    private void RefreshPipelineManifestInputs(Guid experimentRunId, string setLabel)
    {
        var current = experimentCatalog.GetPipelineManifest(experimentRunId);
        if (current is null)
        {
            return;
        }

        var refreshed = ReconstructionPipelineManifestFactory.Finalize(
            current,
            experimentCatalog,
            dataLayout,
            DateTimeOffset.UtcNow);
        experimentCatalog.SavePipelineManifest(refreshed);
        callbacks.Diagnostic(
            $"{setLabel} pipeline manifest refreshed after manual demod status={refreshed.Status}" +
            (string.IsNullOrWhiteSpace(refreshed.UnavailableReason)
                ? string.Empty
                : $" reason={refreshed.UnavailableReason}"));
    }
}
