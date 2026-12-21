using System.Diagnostics;
using EitHost.Core.Acquisition;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Demodulation;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Hardware.Usb2070;
using EitHost.Core.Reconstruction;
using static EitHost.App.ViewModels.RealtimeVisualizationProjection;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed record RealtimePreviewCallbacks(
    Func<string, bool> IsDisplayedSet,
    Func<string> SignalViewMode,
    Func<string> DemodDisplayMode,
    Func<string> ImagePolarity,
    Func<double> ImageGain,
    Action ReferencePresentationChanged,
    Action<string> AddDiagnostic,
    Func<bool>? AuxiliaryVisible = null);

internal sealed class RealtimePreviewController
{
    private const int CoalescedLogLimit = 32;
    private static readonly TimeSpan PreviewInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DemodPreviewInterval = TimeSpan.FromMilliseconds(125);
    private static readonly TimeSpan BoundaryFitPreviewInterval = TimeSpan.FromMilliseconds(125);
    private static readonly TimeSpan ImagePreviewInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RoiPreviewInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FixedRoiTemporalInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(250);

    private readonly VisualizationWorkspaceViewModel workspace;

    /// <summary>Rasterise at the surface the operator is actually looking at.</summary>
    private int ImageRenderPixelSize =>
        VisualizationGeometry.ClampImagePixelSize(workspace.RoiImageCanvasSize);
    private readonly RealtimePreviewStateStore stateStore;
    private readonly RealtimePreviewCallbacks callbacks;

    internal RealtimePreviewController(
        VisualizationWorkspaceViewModel workspace,
        RealtimePreviewStateStore stateStore,
        RealtimePreviewCallbacks callbacks)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        this.callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
    }

    internal void StartPump() => workspace.RealtimePreviewPump.Start();

    internal void StopPump() => workspace.RealtimePreviewPump.Stop();

    internal void RequestFlush() => workspace.RealtimePreviewPump.RequestFlush();

    internal void PublishPseudo3d(Pseudo3dVisualizationPresentation presentation)
    {
        stateStore.PublishPseudo3d(presentation);
        RequestFlush();
    }

    internal void Clear(string? setLabel = null, Guid? nextRunId = null)
    {
        stateStore.Clear(
            setLabel,
            string.IsNullOrWhiteSpace(setLabel) || callbacks.IsDisplayedSet(setLabel),
            nextRunId);
    }

    internal void ResetPresentation()
    {
        workspace.RealtimePreviewPresenter.ClearRoi();
        workspace.RealtimeRawWaveStats = "等待采集数据";
        workspace.RealtimeRawYAxisTicks = [];
        workspace.RealtimeDemodStats = "等待解调数据";
        workspace.RealtimePreviewPresenter.ClearDemod();
        workspace.RealtimeBoundaryStats = "等待边界电压";
        workspace.RealtimePreviewPresenter.ClearBoundaryAxis();
        workspace.RealtimeRawChannel1Geometry = null;
        workspace.RealtimeRawChannel2Geometry = null;
        workspace.RealtimeDemodPrimaryGeometry = null;
        workspace.RealtimeDemodSecondaryGeometry = null;
        workspace.RealtimeBoundaryTargetGeometry = null;
        workspace.RealtimeBoundaryReferenceGeometry = null;
        workspace.RealtimeBoundaryTemplateGeometry = null;
    }

    internal static void ResetTimers(RealtimeRunState state)
    {
        Interlocked.Exchange(ref state.LastPreviewTicks, 0);
        Interlocked.Exchange(ref state.LastDemodPreviewTicks, 0);
        Interlocked.Exchange(ref state.LastBoundaryFitPreviewTicks, 0);
        Interlocked.Exchange(ref state.LastImagePreviewTicks, 0);
        Interlocked.Exchange(ref state.LastRoiPreviewTicks, 0);
        Interlocked.Exchange(ref state.LastFixedRoiTemporalTicks, 0);
        Interlocked.Exchange(ref state.LastStatusTicks, 0);
        Interlocked.Exchange(ref state.LastContactAnalysisTicks, 0);
        Interlocked.Exchange(ref state.LastReconstructionScheduleTicks, 0);
        state.ReconstructionCadence.Reset();
        state.ContactDiagnosticsRunCount = 0;
        state.ContactDiagnosticsSkippedCount = 0;
        state.LastContactDiagnosticElapsedMs = 0.0;
        state.MaxContactDiagnosticElapsedMs = 0.0;
    }

    internal static bool ShouldUpdatePreview(RealtimeRunState state) =>
        ShouldUpdate(ref state.LastPreviewTicks, PreviewInterval);

    internal static bool ShouldUpdateDemodPreview(RealtimeRunState state) =>
        ShouldUpdate(ref state.LastDemodPreviewTicks, DemodPreviewInterval);

    internal static bool ShouldUpdateImagePreview(RealtimeRunState state) =>
        TryClaimImagePreviewSlot(ref state.LastImagePreviewTicks, Stopwatch.GetTimestamp());

    internal static bool TryClaimImagePreviewSlot(ref long lastSlotTicks, long now)
    {
        var previous = Interlocked.Read(ref lastSlotTicks);
        var interval = (long)(ImagePreviewInterval.TotalSeconds * Stopwatch.Frequency);
        // Advance a 10 Hz phase rather than restarting a 100 ms stopwatch on every
        // arrival. Otherwise ordinary 98/102 ms jitter discards every second frame.
        // A quarter-slot tolerance admits jitter, but cannot raise sustained FPS.
        if (previous != 0 && now - previous < interval * 3 / 4) return false;
        var next = previous == 0 || now - previous >= interval * 2 ? now : previous + interval;
        return Interlocked.CompareExchange(ref lastSlotTicks, next, previous) == previous;
    }

    internal static bool ShouldUpdateRoiPreview(RealtimeRunState state) =>
        ShouldUpdate(ref state.LastRoiPreviewTicks, RoiPreviewInterval);

    internal static bool ShouldUpdateFixedRoiTemporal(RealtimeRunState state) =>
        ShouldUpdate(ref state.LastFixedRoiTemporalTicks, FixedRoiTemporalInterval);

    internal static bool ShouldUpdateBoundaryFitPreview(RealtimeRunState state) =>
        ShouldUpdate(ref state.LastBoundaryFitPreviewTicks, BoundaryFitPreviewInterval);

    internal static bool ShouldUpdateStatus(RealtimeRunState state) =>
        ShouldUpdate(ref state.LastStatusTicks, StatusInterval);

    internal void PublishImageStats(string setLabel, string stats)
    {
        stateStore.PublishImageStats(setLabel, callbacks.IsDisplayedSet(setLabel), stats);
        RequestFlush();
    }

    internal void PublishReconstructionActivity(string setLabel, string activity)
    {
        stateStore.PublishReconstructionActivity(setLabel, callbacks.IsDisplayedSet(setLabel), activity);
        RequestFlush();
    }

    internal void PublishReconstructionActivityIfCurrent(
        string setLabel,
        string activity,
        RealtimeRunState state,
        int dynamicGeneration,
        int referenceEpoch)
    {
        var displayed = callbacks.IsDisplayedSet(setLabel);
        if (!stateStore.TryCommitResultState(state,
                dynamicGeneration,
                referenceEpoch,
                () => stateStore.PublishReconstructionActivity(setLabel, displayed, activity)))
        {
            return;
        }

        RequestFlush();
    }

    internal void PublishReferenceInvalidated(string setLabel, bool invalidated)
    {
        stateStore.PublishReferenceInvalidated(setLabel, callbacks.IsDisplayedSet(setLabel), invalidated);
        RequestFlush();
    }

    internal void PublishSummary(string setLabel, string summary)
    {
        stateStore.PublishSummary(setLabel, callbacks.IsDisplayedSet(setLabel), summary);
        RequestFlush();
    }

    internal void ClearLowConfidenceImage(string setLabel)
    {
        if (stateStore.ClearLowConfidenceImage(setLabel, callbacks.IsDisplayedSet(setLabel)))
        {
            RequestFlush();
        }
    }

    internal void PublishReferenceNeutralImage(string setLabel, RealtimeRunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var referenceKind = state.ReferenceIsProvisional
            ? "快速预览参考"
            : state.StartupDegradedReference is not null
                ? "降级参考"
                : "正式参考";
        var stats =
            $"{referenceKind} e{state.ReferenceEpoch} 已启用 · 中性基线 ΔV=0 · 等待新参考后的首个目标块";
        PostNeutralImage(
            setLabel,
            state,
            state.LatestContactResult,
            new RealtimeNeutralImagePresentation(stats, $"重构状态：等待参考 e{state.ReferenceEpoch} 后的首个目标",
                "参考已建立 · 等待目标帧"));
    }

    internal void QueueNeutralImage(
        string setLabel,
        RealtimeRunState state,
        ElectrodeContactDiagnosticResult? contactResult,
        RealtimeNeutralImagePresentation neutral)
        => PostNeutralImage(setLabel, state, contactResult, neutral);

    private void PostNeutralImage(string setLabel, RealtimeRunState state,
        ElectrodeContactDiagnosticResult? contactResult, RealtimeNeutralImagePresentation neutral)
    {
        state.ImageRasterCache.ResetColorScale();
        if (!state.QueueVisualization(new RealtimeVisualizationWorkItem(
                null,
                [],
                [],
                contactResult,
                null,
                null,
                0,
                RenderBoundaryFit: false,
                RenderImage: true,
                state.ReferenceEpoch,
                state.DynamicKalmanGeneration,
                NeutralPresentation: neutral,
                NonReplaceable: true)))
        {
            callbacks.AddDiagnostic($"{setLabel} neutral visualization request rejected");
        }
    }

    internal void PublishReferenceSummary(string setLabel, string summary)
    {
        stateStore.PublishReferenceSummary(setLabel, callbacks.IsDisplayedSet(setLabel), summary);
        callbacks.ReferencePresentationChanged();
        RequestFlush();
    }

    internal void PublishBaselineIntegritySummary(string setLabel, string summary)
    {
        stateStore.PublishBaselineIntegritySummary(setLabel, callbacks.IsDisplayedSet(setLabel), summary);
        RequestFlush();
    }

    internal void PublishContactSummary(string setLabel, string summary)
    {
        stateStore.PublishContactSummary(setLabel, callbacks.IsDisplayedSet(setLabel), summary);
        RequestFlush();
    }

    internal void PublishMultiFrequencySummary(string setLabel, string summary)
    {
        stateStore.PublishMultiFrequencySummary(setLabel, callbacks.IsDisplayedSet(setLabel), summary);
        RequestFlush();
    }

    internal void PublishQualityAxes(
        string setLabel,
        string? dataQuality = null,
        string? referenceMode = null,
        string? reconstructionQuality = null,
        string? roiReadiness = null)
    {
        stateStore.PublishQualityAxes(
            setLabel,
            callbacks.IsDisplayedSet(setLabel),
            dataQuality,
            referenceMode,
            reconstructionQuality,
            roiReadiness);
        RequestFlush();
    }

    internal void PublishQualityAxesIfCurrent(
        string setLabel,
        RealtimeRunState state,
        int dynamicGeneration,
        int referenceEpoch,
        string? dataQuality = null,
        string? referenceMode = null,
        string? reconstructionQuality = null,
        string? roiReadiness = null)
    {
        var displayed = callbacks.IsDisplayedSet(setLabel);
        if (!stateStore.TryCommitResultState(state,
                dynamicGeneration,
                referenceEpoch,
                () => stateStore.PublishQualityAxes(
                    setLabel,
                    displayed,
                    dataQuality,
                    referenceMode,
                    reconstructionQuality,
                    roiReadiness)))
        {
            return;
        }

        RequestFlush();
    }

    internal void QueueLog(string line)
    {
        stateStore.QueueLog(line, CoalescedLogLimit);
        RequestFlush();
    }

    internal void PublishRaw(string setLabel, RealtimeRawPreviewSnapshot snapshot)
    {
        stateStore.PublishRaw(setLabel, callbacks.IsDisplayedSet(setLabel), snapshot);
        RequestFlush();
    }

    internal void TryPublishDemodAlignedRaw(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block)
    {
        if (callbacks.AuxiliaryVisible?.Invoke() == false) return;
        if (!ShouldUpdatePreview(state))
        {
            return;
        }

        var selection = RealtimeRawPreviewSelector.Select(
            block,
            config.AcquisitionSettings.SampleRateHz,
            config.DacSettings.ActualFrequencyHz,
            state.ExecutionReceipt?.CalculateEffectiveChannelCycles(config.DacSettings.ActualFrequencyHz)
                ?? config.ExcitationSettings.ChannelCycles,
            config.DemodDiscardLeadingCycles,
            config.DemodDiscardTrailingCycles);
        if (selection is null ||
            state.RawPreviewBuffer is null ||
            !state.RawPreviewBuffer.TryRead(selection.StartSampleIndex, selection.SampleCount, out var rawCounts))
        {
            state.RawPreviewSliceMisses++;
            if (state.RawPreviewSliceMisses == 1 || state.RawPreviewSliceMisses % 100 == 0)
            {
                callbacks.AddDiagnostic(
                    $"{config.SetLabel} aligned raw preview unavailable block={block.BlockNumber} misses={state.RawPreviewSliceMisses}");
            }

            return;
        }

        PublishRaw(config.SetLabel, CreateRealtimeRawSnapshot(rawCounts, config, selection));
    }

    internal RealtimeRawPreviewSnapshot CreateBufferedRawSnapshot(BufferedAcquisitionPreviewData preview)
    {
        var usableValueCount = preview.Values.Length
            - (preview.Values.Length % Usb2070Constants.RequiredMeasurementChannelCount);
        if (usableValueCount < Usb2070Constants.RequiredMeasurementChannelCount)
        {
            return new RealtimeRawPreviewSnapshot(
                null,
                null,
                $"{preview.SetLabel} 同步采集已启动，等待缓冲数据。");
        }

        var matrix = RawAdcMatrix.FromInterleaved(preview.Values, usableValueCount);
        var excitation = preview.Excitation.Excitation;
        var acquisition = preview.Acquisition;
        var windowSamples = CalculateStimulusWindowSamples(
            acquisition.SampleRateHz,
            excitation.FrequencyHz,
            excitation.ChannelCycles);
        var channel1 = ExtractChannelVoltageWindow(matrix, 0, windowSamples, acquisition.Range);
        var range = FindFiniteRange(channel1);
        return new RealtimeRawPreviewSnapshot(
            CreateSeriesGeometry(channel1, range.Min, range.Max),
            null,
            $"{preview.SetLabel} buffer · AD {FormatAdRangeLabel(acquisition.Range)} · CH1 V1-V2 · {channel1.Length}/{windowSamples} pts · 实测 {range.Min:F4}~{range.Max:F4} V",
            RealtimeVisualizationProjection.CreateRangeTicks(range.Min, range.Max));
    }

    internal void RefreshSignalFromCache(string? setLabel)
    {
        var source = stateStore.GetSignalSource(setLabel);
        if (source is null)
        {
            workspace.RealtimePreviewPresenter.ClearDemod();
            workspace.RealtimeDemodStats = callbacks.SignalViewMode() switch
            {
                "reference" => "参考帧 · 未锁定",
                "target" => "目标帧 · 等待采集",
                _ => "等待解调数据"
            };
            return;
        }

        workspace.RealtimePreviewPresenter.ApplyDemod(CreateRealtimeSignalPreviewSnapshot(
            source,
            callbacks.SignalViewMode(),
            callbacks.DemodDisplayMode()));
    }

    internal void PublishSignal(string setLabel, RealtimeSignalPreviewSource source, string summary)
    {
        if (callbacks.AuxiliaryVisible?.Invoke() == false) return;
        stateStore.PublishSignal(
            setLabel,
            callbacks.IsDisplayedSet(setLabel),
            source,
            summary,
            callbacks.SignalViewMode(),
            callbacks.DemodDisplayMode());
        RequestFlush();
    }

    internal void PublishBoundary(string setLabel, RealtimeBoundaryFitPreviewSnapshot snapshot)
    {
        stateStore.PublishBoundary(setLabel, callbacks.IsDisplayedSet(setLabel), snapshot);
        RequestFlush();
    }

    internal void PublishBoundaryUnavailable(string setLabel, string summary)
    {
        PublishBoundary(
            setLabel,
            new RealtimeBoundaryFitPreviewSnapshot(
                null,
                null,
                null,
                summary,
                string.Empty,
                string.Empty,
                string.Empty));
    }

    internal void PublishImage(string setLabel, RealtimeImagePreviewSnapshot snapshot, string? summary)
    {
        stateStore.PublishImage(setLabel, callbacks.IsDisplayedSet(setLabel), snapshot, summary);
        RequestFlush();
    }

    internal void PublishPreReferenceContactDiagnostic(
        string setLabel,
        int blockNumber,
        ElectrodeContactDiagnosticResult result)
    {
        var image = VisualizationRenderer.RenderPreReferenceContactDiagnosticImage(
            result.States,
            ImageRenderPixelSize);
        var yellow = result.States.Count(item => item == ElectrodeContactState.Yellow);
        var red = result.States.Count(item => item == ElectrodeContactState.Red);
        var darkRed = result.States.Count(item => item == ElectrodeContactState.DarkRed);
        var stats = $"启动电极诊断 · block {blockNumber} · 无 qc_ref/v_ref · 仅诊断、未重构 · 红 {red} · 黄 {yellow} · 深红 {darkRed}";
        PublishImage(setLabel, new RealtimeImagePreviewSnapshot(image, stats, LowConfidence: false,
            Notice: "电极诊断 · 正在建立参考"), null);
    }

    internal RealtimePreviewUiUpdate CreateDisplayUpdate(string? setLabel)
    {
        var cache = stateStore.SelectDisplay(setLabel);
        return workspace.RealtimePreviewPresenter.ApplyDisplay(
            cache,
            setLabel,
            callbacks.SignalViewMode(),
            callbacks.DemodDisplayMode());
    }

    internal RealtimePreviewUiUpdate CreatePendingUpdate(
        Func<Guid, bool> hasPendingLivePresentation, Guid? completingRun = null)
    {
        var batch = stateStore.TakePending(hasPendingLivePresentation, completingRun);
        if (batch.LiveImageDeferred) workspace.RealtimePreviewPump.RetryOnNextTick();
        return workspace.RealtimePreviewPresenter.ApplyPending(batch);
    }

    internal void ProcessVisualization(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeVisualizationWorkItem item)
    {
        if (item.NeutralPresentation is { } neutral)
        {
            ProcessNeutralVisualization(config.SetLabel, state, item, neutral);
            return;
        }

        var result = item.Result ?? throw new InvalidOperationException("Reconstruction visualization requires a result.");
        if (!IsVisualizationCurrent(config.SetLabel, state, item, result, "before-render"))
        {
            return;
        }

        if (item.RenderBoundaryFit)
        {
            var boundary = RealtimeVisualizationProjection.CreateRealtimeBoundaryFitPreviewSnapshot(
                result,
                item.Reference,
                item.Target,
                config.DifferenceOrientation,
                item.TemplateDisplayPackage);
            if (!IsVisualizationCurrent(config.SetLabel, state, item, result, "boundary-publish"))
            {
                return;
            }

            if (!PublishBoundaryIfCurrent(config.SetLabel, boundary, state, item))
            {
                return;
            }
        }

        if (!item.RenderImage)
        {
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var showQuietMeasurement = result.TimeDivision?.UnconfirmedMeasuredChange == true;
        var renderNeutral = !showQuietMeasurement &&
            item.BoundaryChangeDecision is { Action: not EcdCwrBoundaryChangeAction.Change };
        var lowConfidence = IsLowConfidence(item.ImageQualityScore, renderNeutral);
        var imagePolarity = VisualizationRenderer.NormalizeRealtimeImagePolarity(callbacks.ImagePolarity());
        var imageGain = Math.Clamp(callbacks.ImageGain(), 0.1, 5.0);
        VisualizationRenderer.RealtimeRenderedImage? rendered = null;
        var components = renderNeutral ? null : state.ImageRasterCache.CreateComponentImages(
            result, imagePolarity, imageGain, item.ContactResult?.States, ImageRenderPixelSize);
        var selectedComponent = components?.Get(workspace.RealtimeImageComponents.WantsImaginary(components.DefaultImaginary));
        var image = renderNeutral
            ? state.ImageRasterCache.RenderNeutral(item.ContactResult?.States, ImageRenderPixelSize)
            : selectedComponent?.Bitmap.Value ?? (rendered = state.ImageRasterCache.RenderWithPresentation(
                result,
                imagePolarity,
                imageGain,
                item.ContactResult?.States,
                ImageRenderPixelSize)).Image;
        if (!IsVisualizationCurrent(config.SetLabel, state, item, result, "image-publish"))
        {
            state.ImageRasterCache.ResetColorScale();
            return;
        }

        var renderMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        state.RenderEwmaMilliseconds = state.RenderEwmaMilliseconds <= 0.0
            ? renderMilliseconds
            : state.RenderEwmaMilliseconds + (0.25 * (renderMilliseconds - state.RenderEwmaMilliseconds));
        var now = Stopwatch.GetTimestamp();
        var previousDisplay = Interlocked.Exchange(ref state.LastDisplayCompletedTicks, now);
        var displayFps = previousDisplay == 0 || now <= previousDisplay
            ? 0.0
            : Stopwatch.Frequency / (double)(now - previousDisplay);
        Interlocked.Increment(ref state.DisplayFrameCount);

        var contactSuffix = item.ImageQualityScore is null
            ? string.Empty
            : lowConfidence
                ? $" · Q={item.ImageQualityScore:F2} 低置信度"
                : $" · Q={item.ImageQualityScore:F2}";
        if (result.WeightedSystemConditionNumber is { } conditionNumber)
        {
            contactSuffix += $" · κ={conditionNumber:G3}";
        }

        if (!string.IsNullOrWhiteSpace(item.DegradedStatus))
        {
            contactSuffix += $" · {item.DegradedStatus}";
        }

        string stats;
        if (renderNeutral)
        {
            var decision = item.BoundaryChangeDecision!;
            var stateText = RealtimeNeutralImagePresentation.Describe(decision);
            stats =
                $"block {result.BlockNumber} · 逆求解已完成 · ΔV {stateText} · " +
                $"score {decision.GlobalScore:F2}/{decision.Threshold:F2} · 3σ通道 {decision.ExcursionCount}/208 · " +
                $"可信显示中性 · backend {result.BackendElapsed.TotalMilliseconds:F0} ms";
        }
        else
        {
            var scaleLabel = ReconstructionScale.ToDisplayLabel(result.ReconstructionScaleStatus);
            var ranges = RealtimeVisualizationProjection.FormatImageRange(result);
            stats = $"block {result.BlockNumber} · {config.ReconstructionRoute} · {scaleLabel} {ranges} · backend {result.BackendElapsed.TotalMilliseconds:F0} ms · render {renderMilliseconds:F0} ms{contactSuffix}";
            if (showQuietMeasurement && item.BoundaryChangeDecision is { } quiet)
                stats += $" · ΔV {RealtimeNeutralImagePresentation.Describe(quiet)} · score {quiet.GlobalScore:F2}/{quiet.Threshold:F2}";
        }

        if (config.EnableDynamicKalman && !renderNeutral)
        {
            stats += result.DynamicKalmanApplied
                ? $" · Kalman {result.DynamicKalmanMode ?? "fast_image"}/{result.DynamicKalmanAction ?? "update"} NIS={result.DynamicKalmanNisPerDof.GetValueOrDefault():F2} K={result.DynamicKalmanGainMean.GetValueOrDefault():F2} solve={result.DynamicKalmanSolveMilliseconds.GetValueOrDefault():F0}ms L={result.DynamicKalmanTotalLatencyFrames}{(result.DynamicKalmanFallback == true ? " fallback" : string.Empty)}"
                : " · Kalman未应用（静态回退）";
        }

        stats += $" · {state.ReconstructionCadence.TargetFramesPerSecond:F1}/{(displayFps > 0.0 ? displayFps : 0.0):F1}fps";
        Volatile.Write(ref state.LastReconImageStatsTicks, Environment.TickCount64);
        var liveCommit = item.PersistedLiveEvidence is { } evidence
            ? new RealtimeLiveFrameCommit(
                evidence,
                new RealtimeImagePresentationEvidence(
                    RendererVersion: "realtime-raster-v3-node-interpolated",
                    Colormap: "blue-white-red-v1",
                    Polarity: imagePolarity,
                    Gain: imageGain,
                    ScaleCenter: rendered?.ColorScale?.Center,
                    ScaleRange: rendered?.ColorScale?.Range,
                    OverlayDisposition: renderNeutral ? "neutral" : "conductivity",
                    LowConfidence: lowConfidence,
                    Stats: stats,
                    MeasurementFlag: result.MeasurementFlag,
                    ContactSummary: item.ContactResult?.Summary,
                    ElectrodeStates: item.ContactResult?.States.Select(s => s.ToString()).ToArray()))
            : null;
        _ = PublishImageIfCurrent(
            config.SetLabel,
            new RealtimeImagePreviewSnapshot(image, stats, lowConfidence, liveCommit, components,
                renderNeutral ? RealtimeNeutralImagePresentation.NoticeFor(item.BoundaryChangeDecision!) :
                    showQuietMeasurement ? "变化未确认 · 显示实测重构" :
                    ContactImagingPolicy.Describe(result.MeasurementFlag) is { Length: > 0 } notice ? notice : null),
            ComposeImagingSummary(config.SetLabel, state),
            state,
            item);
    }

    internal void ProcessNeutralVisualization(
        string setLabel,
        RealtimeRunState state,
        RealtimeVisualizationWorkItem item,
        RealtimeNeutralImagePresentation neutral)
    {
        if (!state.IsReconstructionContextCurrent(item.DynamicGeneration, item.ReferenceEpoch))
        {
            return;
        }

        var neutralImage = state.ImageRasterCache.RenderNeutral(item.ContactResult?.States, ImageRenderPixelSize);
        if (!state.IsReconstructionContextCurrent(item.DynamicGeneration, item.ReferenceEpoch))
        {
            return;
        }

        var displayed = callbacks.IsDisplayedSet(setLabel);
        if (!stateStore.TryCommitResultState(state,
                item.DynamicGeneration,
                item.ReferenceEpoch,
                () =>
                {
                    stateStore.PublishImage(
                        setLabel,
                        displayed,
                        new RealtimeImagePreviewSnapshot(neutralImage, neutral.Stats, LowConfidence: false, Notice: neutral.Notice),
                        null);
                    stateStore.PublishReconstructionActivity(setLabel, displayed, neutral.Activity);
                }))
        {
            return;
        }

        RequestFlush();
    }

    private bool PublishBoundaryIfCurrent(
        string setLabel,
        RealtimeBoundaryFitPreviewSnapshot snapshot,
        RealtimeRunState state,
        RealtimeVisualizationWorkItem item)
    {
        var displayed = callbacks.IsDisplayedSet(setLabel);
        if (!stateStore.TryCommitResultState(state,
                item.DynamicGeneration,
                item.ReferenceEpoch,
                () => stateStore.PublishBoundary(setLabel, displayed, snapshot)))
        {
            return false;
        }

        RequestFlush();
        return true;
    }

    private bool PublishImageIfCurrent(
        string setLabel,
        RealtimeImagePreviewSnapshot snapshot,
        string? summary,
        RealtimeRunState state,
        RealtimeVisualizationWorkItem item)
    {
        var displayed = callbacks.IsDisplayedSet(setLabel);
        if (!stateStore.TryCommitResultState(state,
                item.DynamicGeneration,
                item.ReferenceEpoch,
                () => stateStore.PublishImage(setLabel, displayed, snapshot, summary)))
        {
            return false;
        }

        RequestFlush();
        return true;
    }

    private bool IsVisualizationCurrent(
        string setLabel,
        RealtimeRunState state,
        RealtimeVisualizationWorkItem item,
        RealtimeReconstructionResult result,
        string stage)
    {
        if (state.IsReconstructionContextCurrent(item.DynamicGeneration, item.ReferenceEpoch))
        {
            return true;
        }

        callbacks.AddDiagnostic(
            $"{setLabel} discard stale visualization block={result.BlockNumber} stage={stage} " +
            $"reference-epoch={item.ReferenceEpoch}->{state.ReferenceEpoch} " +
            $"generation={item.DynamicGeneration}->{state.DynamicKalmanGeneration} invalidated={state.ReferenceInvalidated}");
        return false;
    }

    internal static string ComposeImagingSummary(string setLabel, RealtimeRunState state)
    {
        var recon = Volatile.Read(ref state.ReconstructionFrames);
        var degraded = Volatile.Read(ref state.DegradedReconstructionFrames);
        return $"{setLabel} blocks={state.BlocksProcessed}, high={state.HighQualityBlocks}, low={state.LowQualityBlocks}, " +
            $"recon={recon}, degraded={degraded}, skip={state.SkippedReconstructionBlocks}, " +
            $"block-drop={state.PipelineDroppedBlocks}, sample-drop={state.PipelineDroppedSampleRows}, " +
            $"gap={state.PipelineSampleGaps}, usb-over={state.PipelineUsbOverflows}, " +
            $"q={state.PipelineQueuedSamples}/{state.PipelineQueueHighWater}, " +
            $"cad-reject={state.PipelineCadenceRefreshRejected}, " +
            $"diag={state.LastContactDiagnosticElapsedMs:F0}ms/{state.ContactDiagnosticsRunCount}, diag-skip={state.ContactDiagnosticsSkippedCount}";
    }

    internal static int CalculateStimulusWindowSamples(
        int sampleRateHz,
        int excitationFrequencyHz,
        double channelCycles)
    {
        if (sampleRateHz <= 0 || excitationFrequencyHz <= 0 || !double.IsFinite(channelCycles) || channelCycles <= 0)
        {
            return 1;
        }

        return Math.Max(1, (int)Math.Round(sampleRateHz / (double)excitationFrequencyHz * channelCycles));
    }

    private static RealtimeRawPreviewSnapshot CreateRealtimeRawSnapshot(
        IReadOnlyList<ushort> rawCounts,
        RealtimeImagingRunConfig config,
        RealtimeRawPreviewWindow selection)
    {
        var channel1 = rawCounts
            .Select(count => Usb2070VoltageScale.ConvertCountToVoltage(count, config.AcquisitionSettings.Range))
            .ToArray();
        var range = FindFiniteRange(channel1);
        return new RealtimeRawPreviewSnapshot(
            CreateSeriesGeometry(channel1, range.Min, range.Max),
            null,
            $"AD {FormatAdRangeLabel(config.AcquisitionSettings.Range)} · CH1 V1-V2 · " +
            $"激励 E{selection.StimulationChannelOneBased} {(selection.IsDiagnosticOnly ? "诊断" : "稳定")} " +
            $"{channel1.Length}/{selection.NominalSampleCount} pts · " +
            $"裁剪 {selection.LeadingDiscardSamples}/{selection.TrailingDiscardSamples} · " +
            $"实测 {range.Min:F4}~{range.Max:F4} V",
            RealtimeVisualizationProjection.CreateRangeTicks(range.Min, range.Max));
    }

    private static double[] ExtractChannelVoltageWindow(
        ushort[,] matrix,
        int channel,
        int requestedWindowSamples,
        Usb2070AdRange range)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        var rows = matrix.GetLength(0);
        var channels = matrix.GetLength(1);
        if (rows <= 0 || channel < 0 || channel >= channels)
        {
            return [];
        }

        var values = new double[rows];
        for (var row = 0; row < rows; row++)
        {
            values[row] = Usb2070VoltageScale.ConvertCountToVoltage(matrix[row, channel], range);
        }

        var windowSamples = Math.Clamp(requestedWindowSamples, 1, rows);
        if (values.Length <= windowSamples)
        {
            return values;
        }

        var start = values.Length - windowSamples;
        var window = new double[windowSamples];
        Array.Copy(values, start, window, 0, windowSamples);
        return window;
    }

    internal static string FormatAdRangeLabel(Usb2070AdRange range) =>
        range switch
        {
            Usb2070AdRange.Bipolar5V => "±5V(10V)",
            Usb2070AdRange.Bipolar10V => "±10V(20V)",
            Usb2070AdRange.Bipolar2_5V => "±2.5V(5V)",
            Usb2070AdRange.Bipolar6_25V => "±6.25V(12.5V)",
            Usb2070AdRange.Bipolar12_5V => "±12.5V(25V)",
            Usb2070AdRange.Unipolar5V => "0~5V(5V)",
            Usb2070AdRange.Unipolar10V => "0~10V(10V)",
            Usb2070AdRange.Unipolar12_5V => "0~12.5V(12.5V)",
            _ => range.ToString()
        };

    private static bool ShouldUpdate(ref long lastTicks, TimeSpan interval)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref lastTicks);
        var intervalTicks = (long)(interval.TotalSeconds * Stopwatch.Frequency);
        if (previous != 0 && now - previous < intervalTicks)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref lastTicks, now, previous) == previous;
    }
}
