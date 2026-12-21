using System.Globalization;
using System.Diagnostics;
using EitHost.Core.Demodulation;
using EitHost.Core.Diagnostics;
using EitHost.Core.Diagnostics.Baseline;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Reconstruction;
using EitHost.Core.Reconstruction.Neural;

namespace EitHost.App.ViewModels.Workspaces;

internal delegate void PublishRealtimeQualityAxesCallback(
    string setLabel,
    string? dataQuality = null,
    string? referenceMode = null,
    string? reconstructionQuality = null,
    string? roiReadiness = null);

internal sealed record RealtimeBlockPresentationCallbacks(
    Action<string> Diagnostic,
    Action<string> QueueLog,
    Action<string> PublishStatus,
    PublishRealtimeQualityAxesCallback PublishQualityAxes,
    Action<string, string> PublishReferenceSummary,
    Action<string, string> PublishReconstructionActivity,
    Action<string, string> PublishBaselineSummary,
    Action<string, RealtimeSignalPreviewSource, string> PublishSignalPreview,
    Action ReferenceCommandsChanged,
    Func<RealtimeImagingRunConfig, RealtimeRunState, string> CreateReferenceModeStatus,
    Func<string, RealtimeRunState, string> ComposeSummary,
    Action<RealtimeRunState, RealtimeDemodulatedBlock>? MarkMeasurementGap = null);

internal sealed class RealtimeBlockConsumerController
{
    internal const string MissingInputNotice = "无有效测量，图像和曲线暂停更新。采集仍在继续，请检查激励和电极接触。";
    private const double RealtimeProvisionalReferenceImageQualityCap = 0.55;
    private static readonly TimeSpan DemodPreviewInterval = TimeSpan.FromMilliseconds(125);
    private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(250);
    private readonly RealtimeDerivedPersistenceController derivedPersistence;
    private readonly RealtimeTimingGateController timingGate;
    private readonly RealtimeReconstructionController reconstruction;
    private readonly RealtimeTemporalAnalysisController temporalAnalysis;
    private readonly RealtimeReferenceLifecycleController referenceLifecycle;
    private readonly RealtimeContactDiagnosticController contactDiagnostics;
    private readonly RealtimeContactCalibrationController contactCalibration;
    private readonly RealtimePreviewController preview;
    private readonly Action<RealtimeImagingRunConfig, RealtimeRunState, RealtimeDemodulatedBlock> updatePairingSelfCheck;
    private readonly RealtimeBlockPresentationCallbacks presentation;
    private readonly EcdCwrDegradedDemodulationSelector degradedSelector = new();

    internal Action<RealtimeImagingRunConfig, RealtimeRunState, RealtimeDemodulatedBlock, bool>? CalibrationObserver { get; set; }

    internal RealtimeBlockConsumerController(
        RealtimeDerivedPersistenceController derivedPersistence,
        RealtimeTimingGateController timingGate,
        RealtimeReconstructionController reconstruction,
        RealtimeTemporalAnalysisController temporalAnalysis,
        RealtimeReferenceLifecycleController referenceLifecycle,
        RealtimeContactDiagnosticController contactDiagnostics,
        RealtimeContactCalibrationController contactCalibration,
        RealtimePreviewController preview,
        Action<RealtimeImagingRunConfig, RealtimeRunState, RealtimeDemodulatedBlock> updatePairingSelfCheck,
        RealtimeBlockPresentationCallbacks presentation)
    {
        this.derivedPersistence = derivedPersistence ?? throw new ArgumentNullException(nameof(derivedPersistence));
        this.timingGate = timingGate ?? throw new ArgumentNullException(nameof(timingGate));
        this.reconstruction = reconstruction ?? throw new ArgumentNullException(nameof(reconstruction));
        this.temporalAnalysis = temporalAnalysis;
        this.referenceLifecycle = referenceLifecycle;
        this.contactDiagnostics = contactDiagnostics;
        this.contactCalibration = contactCalibration;
        this.preview = preview;
        this.updatePairingSelfCheck = updatePairingSelfCheck;
        this.presentation = presentation ?? throw new ArgumentNullException(nameof(presentation));
    }

    internal Task ConsumeAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulationPipeline pipeline,
        CancellationToken cancellationToken) =>
        ConsumeCoreAsync(config, state, pipeline.ReadBlocksAsync(), cancellationToken, pipeline);

    internal Task ConsumeAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        IAsyncEnumerable<RealtimeDemodulatedBlock> blocks,
        CancellationToken cancellationToken) => ConsumeCoreAsync(config, state, blocks, cancellationToken, null);

    private async Task ConsumeCoreAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        IAsyncEnumerable<RealtimeDemodulatedBlock> blocks,
        CancellationToken cancellationToken,
        RealtimeDemodulationPipeline? pipeline)
    {
        var neuralRoute = NeuralRoutes.IsNeural(config.ReconstructionRoute);
        var readToken = config.PersistAllDemodulatedBlocks ? CancellationToken.None : cancellationToken;
        RealtimeDemodulatedBlock? gapForReplay = null;
        var previousGapEpoch = -1;
        void MarkGap(RealtimeDemodulatedBlock rejected)
        {
            gapForReplay = rejected.MeasurementFlag == ContactImagingPolicy.GlobalSpike
                ? rejected : rejected with { MeasurementFlag = ContactImagingPolicy.Missing };
            presentation.MarkMeasurementGap?.Invoke(state, gapForReplay);
        }
        Action<RealtimeDemodulatedBlock> markGap = MarkGap;
        await foreach (var acquiredBlock in blocks.WithCancellation(readToken).ConfigureAwait(false))
        {
            gapForReplay = null;
            var block = acquiredBlock;
            state.BlocksProcessed++;
            RealtimeFrameDiagnosticPackage? diagnosticPackage = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                temporalAnalysis.ApplyPendingDiscontinuities(config, state);
                if (!timingGate.AllowsProcessing(config, state, block))
                {
                    block = block with { MeasurementFlag = ContactImagingPolicy.Missing };
                    MarkGap(block);
                    continue;
                }
                var recoveredFromLowQuality = block.IsHighQuality && state.ConsecutiveLowQualityBlocks > 0;
                if (block.IsHighQuality)
                {
                    state.ConsecutiveLowQualityBlocks = 0;
                }
                else
                {
                    state.ConsecutiveLowQualityBlocks++;
                }

                preview.TryPublishDemodAlignedRaw(config, state, block);

                if (state.BlocksProcessed == 1 || state.BlocksProcessed % 100 == 0)
                {
                    presentation.Diagnostic(
                        $"{config.SetLabel} demod block={block.BlockNumber} accepted={block.AcceptedFrameCount}/{config.FramesPerBlock} high={block.IsHighQuality} rejects={FormatRejectReasonSummary(block)}");
                }

                var contactResult = contactDiagnostics.UpdateDiagnostics(config, state, block);
                var startupForFrame = referenceLifecycle.ResolveStartupReferenceForFrame(config, state, contactResult);
                var baselineIntegrity = RealtimeReferenceLifecycleController.AnalyzeBaseline(state, block);
                var unavailable = config.EnableOutlierDetection && contactResult is null;
                var contactFlag = ContactImagingPolicy.Flag(contactResult);
                var flag = ContactImagingPolicy.Flag(contactResult, startupForFrame)
                    ?? (!block.IsHighQuality ? ContactImagingPolicy.Partial :
                        baselineIntegrity?.DemodStateChanged == true ? ContactImagingPolicy.DemodChanged :
                        unavailable ? ContactImagingPolicy.DiagnosticUnavailable : null);
                if (block.IsHighQuality && !HasUsableMeasurement(config, block, block.MeanAmplitude208, null))
                    flag = ContactImagingPolicy.Missing;
                if (flag is not null) block = block with { MeasurementFlag = flag };
                var preReferenceContactClean = IsPreReferenceContactCleanForReference(contactResult);
                var qualifiedForReference = block.IsHighQuality && preReferenceContactClean &&
                    contactFlag is null && !unavailable && flag != ContactImagingPolicy.Missing &&
                    block.TimeDivision is not { Qualified: false };
                CalibrationObserver?.Invoke(config, state, block, qualifiedForReference);
                var continueProvisionalTarget = ShouldContinueProvisionalTargetReconstruction(
                    state.ReferenceIsProvisional,
                    preReferenceContactClean,
                    block.IsHighQuality);
                if (!preReferenceContactClean)
                {
                    state.ReferenceCandidateFrames.Clear();
                    Volatile.Write(ref state.ReferenceCandidateStrictGreenCount, 0);
                    Interlocked.Exchange(ref state.ManualReferenceLockRequested, 0);
                    state.ContactCalibrationFrames.Clear();
                    state.ReferenceStationarity.Reset();
                    state.LatestReferenceStationarity = null;
                    if (!state.ReferenceIsProvisional)
                    {
                        state.RobustReference = null;
                    }
                }
                else if (state.StartupDegradedReference is null)
                {
                    state.StartupDegradedReferenceAccumulator.Reset();
                    RealtimeReferenceLifecycleController.ResetStartupProgress(state);
                }

                if (qualifiedForReference)
                {
                    // V380/V383: candidate history continues while the old formal
                    // epoch keeps reconstructing, so relock preparation never pauses ROI.
                    await referenceLifecycle.AccumulateCandidatesAsync(config, state, block).ConfigureAwait(false);
                }
                else
                {
                    if (state.MarkReferenceCandidateContinuityBreak())
                    {
                        presentation.ReferenceCommandsChanged();
                    }
                }

                EcdCwrWaveformTemplateDisplayPackage? templateDisplayPackage = null;
                if (block.IsHighQuality)
                {
                    state.HighQualityBlocks++;
                    state.ConsecutivePairingMismatchBlocks = 0;
                    if (state.ReferenceVoltage208 is not null &&
                        !state.ReferenceIsProvisional &&
                        state.StartupDegradedReference is null &&
                        state.ExportableContactCalibration is null && qualifiedForReference)
                    {
                        contactCalibration.UpdateAccumulator(config, state, block, contactResult);
                    }
                    templateDisplayPackage = contactCalibration.BuildTemplateDisplayPackage(config, state, block);
                }
                else
                {
                    state.LowQualityBlocks++;
                    updatePairingSelfCheck(config, state, block);
                }

                presentation.PublishQualityAxes(
                    config.SetLabel,
                    dataQuality: CreateRealtimeDataQualityStatus(block, contactResult),
                    referenceMode: presentation.CreateReferenceModeStatus(config, state));

                if (qualifiedForReference
                    && referenceLifecycle.CommitPreparedSwitch(config, state, block))
                {
                    // The boundary block was diagnosed using the old reference. Do not
                    // mix it into the new epoch; the next valid block starts fresh.
                    continue;
                }

                if (recoveredFromLowQuality)
                {
                    presentation.Diagnostic($"{config.SetLabel} demod recovered block={block.BlockNumber} without restart");
                    presentation.QueueLog(
                        $"{DateTime.Now:HH:mm:ss} {config.SetLabel} 解调已自动恢复 block {block.BlockNumber}");
                    presentation.PublishStatus($"{config.SetLabel} 解调已自动恢复：采集持续运行，无需重启。");
                }

                contactResult = contactDiagnostics.ResolveImagingContact(config, state, block, contactResult);
                var compensatedContactResult = config.EnableOutlierCompensation && !state.ReferenceIsProvisional
                    ? contactResult
                    : null;
                var activeContactWeights = startupForFrame?.MeasurementWeight208 ??
                    compensatedContactResult?.MeasurementWeight208;
                var activeWeightPolicy = startupForFrame?.WeightPolicyVersion ??
                    compensatedContactResult?.WeightPolicyVersion;
                EcdCwrDegradedDemodulationSelection? degradedSelection = null;
                if (!block.IsHighQuality &&
                    block.UniformIntegrationStable &&
                    state.ReferenceVoltage208 is { Length: RealtimeReconstructionRequest.BoundaryVoltageCount } degradedReference &&
                    !state.ReferenceResetRequested)
                {
                    degradedSelection = degradedSelector.Select(
                        block,
                        degradedReference,
                        state.BoundaryNoiseModel?.PrecisionWeight208 is { } precision
                            ? activeContactWeights is null ? precision : CombineMeasurementWeights(activeContactWeights, precision)
                            : activeContactWeights, requirePhase: config.RequiresBoundaryPhasors);
                }

                if (!neuralRoute && block.IsHighQuality && state.ReferenceVoltage208 is not null &&
                    !HasUsableMeasurement(config, block, block.MeanAmplitude208, activeContactWeights,
                        state.BoundaryNoiseModel?.PrecisionWeight208))
                    block = block with { MeasurementFlag = ContactImagingPolicy.Missing };

                if (baselineIntegrity is not null &&
                    (block.BlockNumber % 5 == 0 ||
                     !string.Equals(
                         state.LastBaselineClassification,
                         baselineIntegrity.StorageClassification,
                         StringComparison.Ordinal)))
                {
                    state.LastBaselineClassification = baselineIntegrity.StorageClassification;
                    presentation.PublishBaselineSummary(
                        config.SetLabel,
                        baselineIntegrity.ToChineseSummary(state.ReferenceEpoch));
                }

                if (config.PersistImagingFrames)
                {
                    diagnosticPackage = RealtimeFrameDiagnosticFactory.Create(
                        config,
                        state,
                        block,
                        degradedSelection,
                        contactResult,
                        activeContactWeights,
                        activeWeightPolicy,
                        templateDisplayPackage,
                        RealtimeContactDiagnosticSerializer.SerializeTemplateDisplayPackage(templateDisplayPackage),
                        baselineIntegrity,
                        RealtimeContactDiagnosticSerializer.SerializeCandidateDiagnosticWithAdaptiveTrace(contactResult, state),
                        RealtimeReferenceLifecycleController.CreateReferenceStatus(state),
                        values => RealtimeReferenceLifecycleController.TryEstimateCommonScale(state, values,
                            degradedSelection?.MeasurementWeight208 ?? activeContactWeights));

                }

                if (ShouldUpdateRealtimeDemodPreview(state))
                {
                    if (pipeline is not null)
                    {
                        state.PipelineDroppedBlocks = pipeline.DroppedBlockCount;
                        state.PipelineDroppedSampleRows = pipeline.DroppedSampleRows;
                        state.PipelineSampleGaps = pipeline.DiscontinuityCount;
                        state.PipelineUsbOverflows = pipeline.OverflowCount;
                        state.PipelineQueuedSamples = pipeline.QueuedSampleChunkCount;
                        state.PipelineQueueHighWater = pipeline.SampleQueueHighWaterMark;
                        state.PipelineCadenceRefreshRejected = pipeline.CadenceRefreshRejectedCount;
                    }
                    UpdateRealtimeDemodulationStability(state, block);
                    presentation.PublishSignalPreview(
                        config.SetLabel,
                        CreateRealtimeSignalPreviewSource(state, block, config.FramesPerBlock, config.DifferenceOrientation),
                        presentation.ComposeSummary(config.SetLabel, state));
                }

                if (block.UniformIntegrationStable &&
                    state.ReferenceVoltage208 is null && block.MeasurementFlag != ContactImagingPolicy.Missing &&
                    !preReferenceContactClean)
                {
                    var startupFaultReference = referenceLifecycle.TryLockStartupDegradedReference(
                        config,
                        state,
                        block,
                        contactResult);
                    if (startupFaultReference is not null)
                    {
                        var degradedCapturedBlock = block.BlockNumber;
                        if (config.PersistAllDemodulatedBlocks)
                        {
                            derivedPersistence.PersistReferenceEpoch(
                                config,
                                state,
                                startupFaultReference.RobustReference);
                        }

                        presentation.Diagnostic(
                            $"{config.SetLabel} startup degraded reference locked block={degradedCapturedBlock} faults={string.Join(',', startupFaultReference.FaultElectrodes)} frames={startupFaultReference.RobustReference.FrameCount}");
                        presentation.QueueLog(
                            $"{DateTime.Now:HH:mm:ss} {config.SetLabel} startup degraded reference block {degradedCapturedBlock} faults=[{string.Join(',', startupFaultReference.FaultElectrodes)}] frames={startupFaultReference.RobustReference.FrameCount}");
                        presentation.ReferenceCommandsChanged();
                        continue;
                    }
                }

                if (!block.IsHighQuality)
                {
                    state.BoundaryChangeGate?.Reset();
                    RealtimeTemporalAnalysisController.ResetWindow(state);
                    if (ShouldUpdateRealtimeStatus(state))
                    {
                        var lowBlock = block.BlockNumber;
                        var accepted = block.AcceptedFrameCount;
                        var rejectSummary = FormatRejectReasonSummary(block);
                        var diagnosticCount = block.DiagnosticAverage?.FiniteMeasurementCount ?? 0;
                        var trustedCount = degradedSelection?.TrustedMeasurementCount
                            ?? block.TrustedPartialAverage?.FiniteMeasurementCount
                            ?? 0;
                        var degradedStatus = degradedSelection?.Status
                            ?? $"等待已锁定参考后评估健康通道：健康 {trustedCount}/208，诊断 {diagnosticCount}/208";
                        presentation.PublishReconstructionActivity(
                            config.SetLabel,
                            $"诊断解调（低置信）block {lowBlock}：strict {accepted}/{config.FramesPerBlock} · {degradedStatus} · rejects={rejectSummary}");
                        presentation.QueueLog(
                            $"{DateTime.Now:HH:mm:ss} {config.SetLabel} diagnostic demod block {lowBlock} strict={accepted}/{config.FramesPerBlock} trusted={trustedCount}/208 diagnostic={diagnosticCount}/208 rejects={rejectSummary}");
                        presentation.PublishStatus(
                            $"{config.SetLabel} 采集运行；诊断解调（低置信）：strict {accepted}/{config.FramesPerBlock}，健康 {trustedCount}/208，诊断 {diagnosticCount}/208。");
                    }

                    TryScheduleDegradedRealtimeReconstruction(
                        config,
                        state,
                        block,
                        degradedSelection,
                        contactResult,
                        markGap,
                        cancellationToken);
                    continue;
                }

                var target = block.MeanAmplitude208;
                if (state.ReferenceVoltage208 is null ||
                    state.ReferenceIsProvisional ||
                    state.ReferenceResetRequested)
                {
                    if (state.ReferenceVoltage208 is null || state.ReferenceResetRequested)
                    {
                        RealtimeTemporalAnalysisController.ResetWindow(state);
                    }

                    if (!preReferenceContactClean && !continueProvisionalTarget)
                    {
                        if (ShouldUpdateRealtimeStatus(state))
                        {
                            var candidates = contactResult!.States
                                .Select((contactState, electrode) => (contactState, electrode))
                                .Where(item => item.contactState != ElectrodeContactState.Green)
                                .Select(item => item.electrode + 1)
                                .ToArray();
                            presentation.PublishReferenceSummary(
                                config.SetLabel,
                                $"参考预热：等待稳定故障集合确诊或恢复全绿；当前电极 [{string.Join(',', candidates)}]。");
                        }

                        continue;
                    }

                    if (continueProvisionalTarget && ShouldUpdateRealtimeStatus(state))
                    {
                        presentation.PublishReferenceSummary(
                            config.SetLabel,
                            $"快速预览参考 e{state.ReferenceEpoch} 保持不变；当前非全绿结果仅作诊断，" +
                            (neuralRoute
                                ? "神经网络等待正式复数参考，请检查电极接触。"
                                : "低置信目标重构继续，正式参考升级暂停。"));
                    }

                    EcdCwrRobustReference? lockedReference = null;
                    var referenceAction = qualifiedForReference
                        ? referenceLifecycle.TryLockReference(
                            config,
                            state,
                            block,
                            out lockedReference)
                        : EcdCwrReferenceLockAction.None;
                    if (referenceAction == EcdCwrReferenceLockAction.None &&
                        state.ReferenceVoltage208 is null)
                    {
                        continue;
                    }

                    if (referenceAction != EcdCwrReferenceLockAction.None)
                    {
                        var capturedBlock = block.BlockNumber;
                        var referenceFrames = lockedReference?.FrameCount ?? 0;
                        var referenceInputFrames = state.ActiveReferenceWindow?.FrameCount ?? referenceFrames;
                        var referenceRejectedFrames = lockedReference?.RejectedFrameCount ?? 0;
                        if (config.PersistAllDemodulatedBlocks && lockedReference is not null)
                        {
                            derivedPersistence.PersistReferenceEpoch(config, state, lockedReference);
                        }

                        var provisional = referenceAction == EcdCwrReferenceLockAction.LockProvisional;
                        var formal = referenceAction == EcdCwrReferenceLockAction.LockFormal;
                        var userSelected = referenceAction == EcdCwrReferenceLockAction.LockUserSelected;
                        var stage = provisional
                            ? "provisional preview"
                            : userSelected
                                ? "user selected"
                                : "formal";
                        presentation.Diagnostic(
                            $"{config.SetLabel} {stage} robust reference locked epoch={state.ReferenceEpoch} block={capturedBlock} frames={referenceFrames}");
                        presentation.PublishReferenceSummary(
                            config.SetLabel,
                            provisional
                                ? neuralRoute
                                    ? $"参考准备中：已收集 {referenceFrames} 个全绿帧；神经网络等待正式复数参考，正式参考继续后台验证。"
                                    : $"快速预览参考 e{state.ReferenceEpoch}：已用 {referenceFrames} 个全绿帧锁定；低置信成像立即启动，正式参考继续后台验证。"
                                : userSelected
                                    ? $"用户锁定参考 e{state.ReferenceEpoch}：点击前自动/高级所选区间输入 {referenceInputFrames} 帧，" +
                                      $"稳健保留 {referenceFrames} 帧，剔除 {lockedReference!.RejectedFrameCount} 帧；" +
                                      $"对象慢变与稳定性仅作提示，正常置信度成像与 ROI 已启用。"
                                : formal
                                    ? $"正式参考 e{state.ReferenceEpoch}：形状稳定性已通过，已用 {referenceFrames} 个稳定全绿帧升级；公共尺度归一化相对成像已启用，绝对电导率仍未标定。"
                                    : throw new InvalidOperationException("Unexpected realtime reference transition."));
                        presentation.PublishQualityAxes(
                            config.SetLabel,
                            referenceMode: presentation.CreateReferenceModeStatus(config, state),
                            reconstructionQuality: state.ReferenceIsProvisional
                                ? neuralRoute ? "重构质量：等待正式复数参考" : "重构质量：快速预览 · 参考模式临时"
                                : "重构质量：等待新参考后的首个目标",
                            roiReadiness: state.ReferenceIsProvisional
                                ? "ROI 就绪：否 · 快速预览参考"
                                : "ROI 就绪：待下一次成功重构");
                        presentation.QueueLog(
                            $"{DateTime.Now:HH:mm:ss} {config.SetLabel} {stage} robust Huber reference epoch {state.ReferenceEpoch} block {capturedBlock} input={referenceInputFrames} retained={referenceFrames} rejected={referenceRejectedFrames}");
                        presentation.ReferenceCommandsChanged();
                        continue;
                    }
                }

                // Run after reference maintenance so automatic/manual reference locks
                // remain available while complex reconstruction waits for eligible input.
                if (reconstruction.TryDeferComplexReconstruction(config, state,
                        diagnosticOnly: false))
                    continue;

                // A backend circuit breaker pauses only inverse reconstruction. Clean
                // acquisition data must still advance reference stationarity and honor
                // a queued manual/formal reference lock so the operator can recover.
                if (state.ReconstructionSuspended && block.MeasurementFlag != ContactImagingPolicy.Missing)
                    TryResumeReconstruction(config, state, cancellationToken);
                if (state.ReconstructionSuspended)
                {
                    RealtimeTemporalAnalysisController.ResetWindow(state);
                    state.SkippedReconstructionBlocks++;
                    if (ShouldUpdateRealtimeStatus(state))
                    {
                        var skippedBlock = block.BlockNumber;
                        presentation.PublishReconstructionActivity(config.SetLabel, $"重构状态：已暂停 · 采集/解调及参考稳定性继续 · 跳过 block {skippedBlock}");
                    }

                    continue;
                }

                // A zero mask means there is no usable inverse input. Do not let
                // the solver or the neutral ROI path present it as conductivity 1.
                var reconstructionTarget = block.MeasurementFlag == ContactImagingPolicy.Missing
                    ? null : NormalizeRealtimeTargetIfEnabled(state, target, activeContactWeights);
                if (reconstructionTarget is null)
                {
                    block = block with { MeasurementFlag = ContactImagingPolicy.Missing };
                    RealtimeTemporalAnalysisController.ResetWindow(state);
                    state.BoundaryChangeGate?.Reset();
                    state.SkippedReconstructionBlocks++;
                    if (!state.MissingMeasurementWeights)
                    {
                        MarkMissingMeasurement(state, block, markGap);
                        presentation.Diagnostic($"{config.SetLabel} no usable measurement weights block={block.BlockNumber} epoch={state.ReferenceEpoch}");
                        presentation.QueueLog($"{DateTime.Now:HH:mm:ss} {config.SetLabel} {MissingInputNotice}");
                        presentation.PublishStatus($"{config.SetLabel} {MissingInputNotice}");
                    }
                    preview.PublishContactSummary(config.SetLabel, MissingInputNotice);
                    presentation.PublishReconstructionActivity(config.SetLabel,
                        $"重构状态：无有效测量 · block {block.BlockNumber} · 采集继续，有效后自动恢复");
                    continue;
                }
                if (state.MissingMeasurementWeights)
                {
                    state.MissingMeasurementWeights = false;
                    preview.PublishContactSummary(config.SetLabel, contactResult?.Summary ?? "接触状态等待更新。");
                    presentation.Diagnostic($"{config.SetLabel} measurement weights recovered block={block.BlockNumber}");
                }

                var temporalSelection = temporalAnalysis.CreateSelection(
                    config,
                    state,
                    block,
                    reconstructionTarget,
                    contactResult,
                    templateDisplayPackage,
                    startupForFrame);
                if (temporalSelection is null)
                {
                    if (ShouldUpdateRealtimeStatus(state))
                    {
                        var continuity = state.SampleContinuity.Snapshot();
                        var waitingStatus = state.SampleContinuityRecoveryPending
                            ? $"采样连续性恢复：等待连续高质量块 {state.TemporalWindow.Count}/5（显示延迟 2 块）" +
                              $" · gap={continuity.TotalDiscontinuities} · 丢行={continuity.TotalMissingSampleRows}"
                            : $"时序去毛刺：等待连续高质量块 {state.TemporalWindow.Count}/5（显示延迟 2 块）";
                        presentation.PublishReconstructionActivity(
                            config.SetLabel,
                            waitingStatus);
                    }

                    continue;
                }

                if (state.SampleContinuityRecoveryPending)
                {
                    state.SampleContinuityRecoveryPending = false;
                    var continuity = state.SampleContinuity.Snapshot();
                    presentation.Diagnostic(
                        $"{config.SetLabel} sample continuity recovered block={temporalSelection.Block.BlockNumber} " +
                        $"after centered5; totalGaps={continuity.TotalDiscontinuities} " +
                        $"totalMissingRows={continuity.TotalMissingSampleRows} usbOverflows={continuity.TotalUsbOverflows}");
                    presentation.QueueLog(
                        $"{DateTime.Now:HH:mm:ss} {config.SetLabel} 采样连续性已恢复，5 个连续高质量块后恢复逆问题重构");
                }

                EcdCwrBoundaryChangeDecision? boundaryChangeDecision = null;
                if (!neuralRoute &&
                    state.BoundaryNoiseModel is { } boundaryNoiseModel &&
                    state.BoundaryChangeGate is { } boundaryChangeGate)
                {
                    // A contact alarm cannot certify a no-change frame. Let the
                    // measured center go to the solver, never publish a synthetic 1.
                    if (temporalSelection.Block.MeasurementFlag is null)
                        boundaryChangeDecision = EvaluateBoundaryChange(
                            config, state, temporalSelection.Block, temporalSelection.Target, boundaryChangeGate);
                    else
                    {
                        boundaryChangeGate.Reset();
                        state.LastBoundaryEvaluation = null;
                    }
                    if (config.UsesTimeDivisionPhysics && boundaryChangeDecision is { } change &&
                        (temporalSelection.Block.BlockNumber <= state.ReferenceBlockNumber + 3 ||
                         temporalSelection.Block.BlockNumber % 100 == 0))
                        presentation.Diagnostic(
                            $"{config.SetLabel} TDM boundary epoch={state.ReferenceEpoch} block={temporalSelection.Block.BlockNumber} " +
                            $"action={change.Action} component={change.Component} score={change.GlobalScore:G6} threshold={change.Threshold:G6} excursions={change.ExcursionCount}");
                    temporalSelection = temporalSelection with
                    {
                        MeasurementWeights = CombineMeasurementWeights(
                            temporalSelection.MeasurementWeights,
                            boundaryNoiseModel.PrecisionWeight208),
                        WeightPolicyVersion = $"{temporalSelection.WeightPolicyVersion}+boundary-noise-precision-v1"
                    };
                }

                if (temporalSelection.TemporalResult?.IsGlobalIsolatedSpike == true)
                {
                    state.BoundaryChangeGate?.Reset();
                    state.SkippedReconstructionBlocks++;
                    MarkGap(temporalSelection.Block with { MeasurementFlag = ContactImagingPolicy.GlobalSpike });
                    var isolatedCount = temporalSelection.TemporalResult.IsolatedChannelCount;
                    presentation.PublishReconstructionActivity(
                        config.SetLabel,
                        $"时序去毛刺：block {temporalSelection.Block.BlockNumber} 为孤立全局尖峰（{isolatedCount}/208），保持上一幅图。");
                    presentation.Diagnostic(
                        $"{config.SetLabel} temporal global spike block={temporalSelection.Block.BlockNumber} isolated={isolatedCount}/208");
                    continue;
                }

                if (!neuralRoute && !HasUsableMeasurement(config, temporalSelection.Block,
                    temporalSelection.Target, temporalSelection.MeasurementWeights))
                {
                    state.SkippedReconstructionBlocks++;
                    state.BoundaryChangeGate?.Reset();
                    state.DynamicKalmanResetPending = true;
                    MarkGap(temporalSelection.Block);
                    presentation.PublishReconstructionActivity(config.SetLabel,
                        $"重构状态：时序筛选后无有效测量 · block {temporalSelection.Block.BlockNumber} · 采集继续");
                    continue;
                }

                var boundaryDisposition = boundaryChangeDecision is null
                    ? null
                    : EcdCwrBoundaryChangeReconstructionDisposition.FromDecision(boundaryChangeDecision,
                        requireCurrentNeutralLayer: config.TimeDivisionGroup is not null);
                if (boundaryDisposition is { RenderNeutralTrustedImage: true } &&
                    boundaryChangeDecision is { } noChangeDecision)
                {
                    await temporalAnalysis.HandleNoChangeAsync(config, state, temporalSelection, noChangeDecision)
                        .ConfigureAwait(false);
                    temporalSelection = temporalSelection with
                    {
                        Target = boundaryDisposition.CreateTrustedTarget(state.ReferenceVoltage208!, temporalSelection.Target)
                    };
                    if (!boundaryDisposition.ScheduleInverseReconstruction)
                    {
                        state.SkippedReconstructionBlocks++;
                        continue;
                    }
                }
                else if (state.BoundaryNoChangeActive)
                {
                    state.BoundaryNoChangeActive = false;
                    state.AdvanceDynamicKalmanGeneration();
                    state.ImageRasterCache.ResetColorScale();
                }
                if (state.ReconstructionTask is { IsCompleted: false })
                {
                    state.SkippedReconstructionBlocks++;
                    if (ShouldUpdateRealtimeStatus(state))
                    {
                        var busyBlock = temporalSelection.Block.BlockNumber;
                        presentation.PublishReconstructionActivity(config.SetLabel, $"重构状态：后端忙 · 跳过 block {busyBlock}");
                    }

                    continue;
                }

                var reference = state.ReferenceVoltage208!.ToArray();
                var selectedBlock = temporalSelection.Block;
                var scheduledBlock = selectedBlock.BlockNumber;
                var startupDegradedReference = state.StartupDegradedReference;
                var provisionalPreview = state.ReferenceIsProvisional;
                var degradedDemodulation = startupDegradedReference is not null || provisionalPreview;
                var timeout = RealtimeReconstructionController.GetRequestTimeout(
                    Volatile.Read(ref state.ReconstructionFrames),
                    config.EnableDynamicKalman &&
                    !degradedDemodulation &&
                    state.DynamicKalmanResetPending,
                    Volatile.Read(ref state.BackendSessionWarmupPending), config.ReconstructionRoute);
                var isWarmup = timeout == RealtimeReconstructionController.WarmupTimeout;
                if (ShouldLogRealtimeBlockMilestone(scheduledBlock))
                {
                    var timeoutLabel = isWarmup
                        ? "manual-cancel-only"
                        : FormattableString.Invariant($"{timeout.TotalSeconds:F0}s");
                    presentation.Diagnostic(
                        $"{config.SetLabel} schedule reconstruction block={scheduledBlock} timeout={timeoutLabel}");
                }

                if (ShouldUpdateRealtimeStatus(state))
                {
                    var commonScaleStatus = state.ReferenceUsesCommonScaleNormalization &&
                        state.LatestCommonScaleNormalizationFactor is { } commonScale
                            ? $" · 公共尺度 α={commonScale:F6}"
                            : string.Empty;
                    presentation.PublishReconstructionActivity(config.SetLabel, isWarmup
                        ? $"重构状态：首次编译预热 · 不设自动超时，可随时停止{commonScaleStatus}"
                        : $"重构状态：连续运行 · {config.ReconstructionRoute}{commonScaleStatus}");
                }

                if (!state.TryScheduleReconstruction(
                        () => reconstruction.ExecuteAsync(
                            config,
                            state,
                            selectedBlock,
                            reference,
                            temporalSelection.Target,
                            temporalSelection.MeasurementWeights,
                            temporalSelection.WeightPolicyVersion,
                            boundaryDisposition is not { HoldDynamicState: true } &&
                                temporalSelection.TemporalResult?.IsolatedChannelCount > 0,
                            temporalSelection.ContactResult,
                            temporalSelection.TemplateDisplayPackage,
                            boundaryChangeDecision,
                            degradedDemodulation,
                            // A fit to the measured voltages cannot clear a contact
                            // alarm. Use the centered frame's evidence, not the newest slot.
                            imageQualityCap: provisionalPreview || (selectedBlock.MeasurementFlag is not null && startupDegradedReference is null)
                                ? RealtimeProvisionalReferenceImageQualityCap
                                : startupDegradedReference?.ImageQualityCap,
                            degradedStatus: provisionalPreview
                                ? "快速预览参考：正式稳定性仍在后台验证"
                                : startupDegradedReference is null
                                    ? null
                                    : ContactImagingPolicy.Describe(selectedBlock.MeasurementFlag),
                            publishRoiMeasurement: !provisionalPreview,
                            cancellationToken: cancellationToken),
                        out var scheduledReconstruction))
                {
                    state.SkippedReconstructionBlocks++;
                    continue;
                }

            }
            catch (OperationCanceledException) when (config.PersistAllDemodulatedBlocks &&
                (cancellationToken.IsCancellationRequested || state.IsStopRequested))
            {
                // Drain already demodulated blocks even when preview and reconstruction stop.
            }
            finally
            {
                // Freeze both stages at their producer; the writer never stitches mutable work together.
                await derivedPersistence.PersistDemodulatedBlockAsync(
                    config, state, block, diagnosticPackage).ConfigureAwait(false);
                if (gapForReplay is not null && previousGapEpoch != state.ReferenceEpoch)
                    await derivedPersistence.QueueMeasurementGapAsync(config, state, gapForReplay).ConfigureAwait(false);
                previousGapEpoch = gapForReplay is null ? -1 : state.ReferenceEpoch;
            }
        }
    }

    private void TryResumeReconstruction(
        RealtimeImagingRunConfig config, RealtimeRunState state, CancellationToken cancellationToken)
    {
        if (state.IsStopRequested || cancellationToken.IsCancellationRequested ||
            !state.TryResumeAfterTransientFailure(Environment.TickCount64)) return;
        RealtimeTemporalAnalysisController.ResetWindow(state);
        state.BoundaryChangeGate?.Reset();
        state.LastBoundaryEvaluation = null;
        presentation.QueueLog($"{DateTime.Now:HH:mm:ss} {config.SetLabel} 使用新采样自动重试重构，沿用参考 e{state.ReferenceEpoch}。");
    }

    private static bool HasUsableMeasurement(RealtimeImagingRunConfig config, RealtimeDemodulatedBlock block,
        IReadOnlyList<double> target, IReadOnlyList<double>? weights, IReadOnlyList<double>? precision = null) =>
        ContactImagingPolicy.HasUsableSignal(target, weights, precision,
            config.RequiresBoundaryPhasors ? block.MeanReal208 : null,
            config.RequiresBoundaryPhasors ? block.MeanImaginary208 : null,
            requireCoverage: ContactImagingPolicy.RequiresCoverage(block.MeasurementFlag));

    private static void MarkMissingMeasurement(RealtimeRunState state, RealtimeDemodulatedBlock block,
        Action<RealtimeDemodulatedBlock> markGap)
    {
        if (state.ReferenceVoltage208 is null || state.MissingMeasurementWeights) return;
        state.MissingMeasurementWeights = true;
        state.AdvanceDynamicKalmanGeneration();
        state.BoundaryNoChangeActive = false;
        markGap(block);
    }

    private void TryScheduleDegradedRealtimeReconstruction(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        EcdCwrDegradedDemodulationSelection? selection,
        ElectrodeContactDiagnosticResult? contactResult,
        Action<RealtimeDemodulatedBlock> markGap,
        CancellationToken cancellationToken)
    {
        if (selection is null || !selection.CanReconstruct ||
            block.TimeDivision is { Qualified: false } || NeuralRoutes.IsNeural(config.ReconstructionRoute) ||
            !ContactImagingPolicy.HasUsableSignal(selection.TargetVoltage208, selection.MeasurementWeight208))
        {
            MarkMissingMeasurement(state, block, markGap);
            state.SkippedReconstructionBlocks++;
            return;
        }

        if (state.ReconstructionSuspended) TryResumeReconstruction(config, state, cancellationToken);
        if (state.ReconstructionSuspended ||
            state.ReferenceVoltage208 is not { Length: RealtimeReconstructionRequest.BoundaryVoltageCount } reference)
        {
            state.SkippedReconstructionBlocks++;
            return;
        }

        if (state.ReconstructionTask is { IsCompleted: false })
        {
            state.SkippedReconstructionBlocks++;
            return;
        }

        var normalizedTarget = NormalizeRealtimeTargetIfEnabled(state, selection.TargetVoltage208,
            selection.MeasurementWeight208);
        if (normalizedTarget is null)
        {
            MarkMissingMeasurement(state, block, markGap);
            state.SkippedReconstructionBlocks++;
            return;
        }

        BoundaryVoltagePhasors? partialPhasors = null;
        if (config.RequiresBoundaryPhasors)
        {
            try
            {
                partialPhasors = BoundaryVoltagePhasors.FromTrustedPartial(
                    block.TrustedPartialAverage, selection, state.ReferenceReal208, state.ReferenceImaginary208,
                    normalizedTarget, config.PhaseCalibration);
            }
            catch (ArgumentException ex)
            {
                if (ShouldUpdateRealtimeStatus(state))
                    presentation.Diagnostic($"{config.SetLabel} partial phase unavailable block={block.BlockNumber}: {ex.Message}");
            }
            if (partialPhasors is null) MarkMissingMeasurement(state, block, markGap);
            if (reconstruction.TryDeferComplexReconstruction(config, state, diagnosticOnly: partialPhasors is null))
                return;
        }

        state.MissingMeasurementWeights = false;
        var weightPolicyVersion = state.ReferenceUsesCommonScaleNormalization
            ? $"{selection.WeightPolicyVersion}+{EcdCwrCommonScaleNormalizer.PolicyVersion}"
            : selection.WeightPolicyVersion;

        // V256: diagnostic fallback never enters the persistent Kalman state.
        state.DynamicKalmanResetPending = true;
        presentation.Diagnostic(
            $"{config.SetLabel} schedule degraded reconstruction block={block.BlockNumber} trusted={selection.TrustedMeasurementCount}/208 effective={selection.EffectiveMeasurementCount}/208 rows={selection.TrustedStimulationCount}/16");
        if (!state.TryScheduleReconstruction(
                () => reconstruction.ExecuteAsync(
                    config,
                    state,
                    block,
                    reference.ToArray(),
                    normalizedTarget,
                    selection.MeasurementWeight208,
                    weightPolicyVersion,
                    temporalInnovationCandidate: false,
                    contactResult: contactResult,
                    templateDisplayPackage: null,
                    boundaryChangeDecision: null,
                    degradedDemodulation: true,
                    imageQualityCap: Math.Min(selection.ImageQualityCap, RealtimeProvisionalReferenceImageQualityCap),
                    degradedStatus: selection.Status,
                    publishRoiMeasurement: !state.ReferenceIsProvisional,
                    cancellationToken: cancellationToken,
                    partialPhasors: partialPhasors),
                out var scheduledReconstruction))
        {
            state.SkippedReconstructionBlocks++;
            return;
        }

    }



    internal static bool IsPreReferenceContactCleanForReference(ElectrodeContactDiagnosticResult? contactResult) =>
        contactResult is null || !contactResult.PreReferenceOnly ||
        contactResult.States.All(state => state == ElectrodeContactState.Green);

    internal static bool ShouldContinueProvisionalTargetReconstruction(
        bool referenceIsProvisional,
        bool preReferenceContactClean,
        bool blockIsHighQuality) =>
        referenceIsProvisional && !preReferenceContactClean && blockIsHighQuality;

    internal static EcdCwrBoundaryChangeDecision? EvaluateBoundaryChange(
        RealtimeImagingRunConfig config, RealtimeRunState state, RealtimeDemodulatedBlock block,
        double[] target, EcdCwrBoundaryChangeGate gate)
    {
        // Count actual consecutive observations, even when a centered window
        // or a skipped block meant that the gate was not called for a while.
        var previous = state.LastBoundaryEvaluation;
        state.LastBoundaryEvaluation = null;
        if (previous is not { } last || last.BlockNumber != block.BlockNumber - 1 ||
            ((last.Stamp is not null || block.TimeDivision is not null) &&
             !Pseudo3dTimeDivisionContract.AreConsecutiveAcquisitions(last.Stamp, block.TimeDivision)))
            gate.Reset();
        EcdCwrBoundaryChangeDecision decision;
        if (config.PhysicsComplexPrecision is null)
        {
            decision = gate.Evaluate(target);
        }
        // Never substitute an amplitude-only decision for missing phase evidence.
        else if (!gate.SupportsComplex || state.ReferenceReal208 is null || state.ReferenceImaginary208 is null)
        {
            gate.Reset();
            return null;
        }
        else
        {
            // Reference noise is learned before phase calibration. Use the same
            // centered block, temporal repairs and normalization as the solver.
            var measured = BoundaryVoltagePhasors.ForPhysics(state.ReferenceReal208, state.ReferenceImaginary208,
                block.MeanReal208, block.MeanImaginary208, block.MeanAmplitude208, target);
            decision = gate.EvaluateComplex(target, measured.TargetReal, measured.TargetImaginary);
        }
        state.LastBoundaryEvaluation = (block.BlockNumber, block.TimeDivision);
        if (config.UsesTimeDivisionPhysics && block.TimeDivision is { Qualified: true } &&
            state.ReferenceEpoch > 0 && Volatile.Read(ref state.ConfirmedBoundaryEpoch) == state.ReferenceEpoch &&
            decision.Action != EcdCwrBoundaryChangeAction.Change)
            return decision with { IsMeasuredContinuation = true };
        return decision;
    }

    private static double[]? NormalizeRealtimeTargetIfEnabled(
        RealtimeRunState state,
        IReadOnlyList<double> target,
        IReadOnlyList<double>? weights)
    {
        if (!state.ReferenceUsesCommonScaleNormalization ||
            state.ReferenceVoltage208 is not { Length: RealtimeReconstructionRequest.BoundaryVoltageCount })
        {
            state.LatestCommonScaleNormalizationFactor = null;
            return target.ToArray();
        }

        state.LatestCommonScaleNormalizationFactor = null;
        if (RealtimeReferenceLifecycleController.TryEstimateCommonScale(state, target, weights) is not { } scale)
            return null;
        var normalized = target.Select(value => value / scale).ToArray();
        if (normalized.Any(value => !double.IsFinite(value))) return null;
        state.LatestCommonScaleNormalizationFactor = scale;
        return normalized;
    }

    private static double[] CombineMeasurementWeights(
        IReadOnlyList<double> first,
        IReadOnlyList<double> second)
    {
        if (first.Count != RealtimeReconstructionRequest.BoundaryVoltageCount ||
            second.Count != RealtimeReconstructionRequest.BoundaryVoltageCount)
        {
            throw new ArgumentException("Realtime measurement weights must both contain 208 values.");
        }

        var combined = new double[first.Count];
        for (var index = 0; index < combined.Length; index++)
        {
            combined[index] = Math.Min(first[index], second[index]);
        }

        return combined;
    }

    private static bool ShouldUpdateRealtimeDemodPreview(RealtimeRunState state) =>
        ShouldUpdateUi(ref state.LastDemodPreviewTicks, DemodPreviewInterval);

    private static bool ShouldUpdateRealtimeStatus(RealtimeRunState state) =>
        ShouldUpdateUi(ref state.LastStatusTicks, StatusInterval);

    private static bool ShouldUpdateUi(ref long lastTicks, TimeSpan interval)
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

    private static bool ShouldLogRealtimeBlockMilestone(int blockNumber) =>
        blockNumber <= 5 || blockNumber % 100 == 0;

    private static string CreateRealtimeDataQualityStatus(
        RealtimeDemodulatedBlock block,
        ElectrodeContactDiagnosticResult? contactResult)
    {
        if (!block.UniformIntegrationStable)
        {
            return "数据质量：不可用 · 解调积分不稳定";
        }

        if (!block.IsHighQuality)
        {
            return $"数据质量：受限 · strict {block.AcceptedFrameCount} · rejects {block.RejectedFrameCount}";
        }

        if (block.MeasurementFlag is not null)
            return $"数据质量：受限 · {ContactImagingPolicy.Describe(block.MeasurementFlag)} · 已标记";
        var contact = contactResult is null
            ? "接触未评估"
            : contactResult.States.All(state => state == ElectrodeContactState.Green)
                ? "接触全绿"
                : $"接触告警 {contactResult.RedLikeElectrodeCount}";
        return $"数据质量：可信 · strict {block.AcceptedFrameCount} · {contact}";
    }

    private static string FormatRejectReasonSummary(RealtimeDemodulatedBlock block)
    {
        if (!block.UniformIntegrationStable)
        {
            return FormattableString.Invariant(
                $"UniformIntegrationUnstable={block.UniformIntegrationInstability:G4}");
        }

        var rejectedWindows = block.Frames
            .SelectMany(frame => frame.WindowQualities)
            .Where(quality => quality.Rejected)
            .ToArray();
        if (rejectedWindows.Length == 0)
        {
            return "0";
        }

        var reasonSummary = string.Join(",", rejectedWindows
            .GroupBy(quality => quality.RejectReason)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key.ToString())
            .Select(group => $"{group.Key}={group.Count()}"));
        var firstRejected = rejectedWindows[0];
        var top3 = firstRejected.Top3Channels.Length == 0
            ? "-"
            : string.Join("/", firstRejected.Top3Channels.Select(channel =>
                (channel + 1).ToString(CultureInfo.InvariantCulture)));
        return FormattableString.Invariant(
            $"{reasonSummary}; first w{firstRejected.WindowIndex + 1} exp={firstRejected.ExpectedReferenceChannel + 1} top1={firstRejected.DetectedTop1Channel + 1} top3={top3} pbg={firstRejected.PeakToBackgroundRatio:G3}");
    }

    private static RealtimeSignalPreviewSource CreateRealtimeSignalPreviewSource(
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        int framesPerBlock,
        string differenceOrientation)
    {
        var diagnosticAverage = !block.IsHighQuality ? block.DiagnosticAverage : null;
        var useDiagnosticAverage = diagnosticAverage is { FiniteMeasurementCount: > 0 };
        return new RealtimeSignalPreviewSource(
            block.BlockNumber,
            block.AcceptedFrameCount,
            framesPerBlock,
            block.QualityWeight,
            useDiagnosticAverage ? diagnosticAverage!.FlattenAmplitudesRowMajor() : block.MeanAmplitude208,
            useDiagnosticAverage ? diagnosticAverage!.FlattenRealRowMajor() : block.MeanReal208,
            useDiagnosticAverage ? diagnosticAverage!.FlattenImaginaryRowMajor() : block.MeanImaginary208,
            state.ReferenceVoltage208?.ToArray(),
            differenceOrientation,
            DiagnosticMode: useDiagnosticAverage,
            TrustedMeasurementCount: block.TrustedPartialAverage?.FiniteMeasurementCount ?? block.TrustedMeasurementCount,
            DiagnosticMeasurementCount: block.DiagnosticAverage?.FiniteMeasurementCount ?? block.DiagnosticMeasurementCount,
            RejectSummary: useDiagnosticAverage ? FormatRejectReasonSummary(block) : null,
            ReferenceIsProvisional: state.ReferenceIsProvisional,
            StepStability: state.LatestDemodulationStepStability);
    }

    private static void UpdateRealtimeDemodulationStability(
        RealtimeRunState state,
        RealtimeDemodulatedBlock block)
    {
        if (!block.IsHighQuality)
        {
            state.PreviousDemodulationReal208 = null;
            state.PreviousDemodulationImaginary208 = null;
            state.PreviousDemodulationBlockNumber = 0;
            state.LatestDemodulationStepStability = null;
            return;
        }

        var currentReal = block.MeanReal208;
        var currentImaginary = block.MeanImaginary208;
        state.LatestDemodulationStepStability =
            state.PreviousDemodulationReal208 is { } previousReal &&
            state.PreviousDemodulationImaginary208 is { } previousImaginary &&
            block.BlockNumber == state.PreviousDemodulationBlockNumber + 1
                ? RealtimeDemodulationStabilityAnalyzer.AnalyzeStep(
                    previousReal,
                    previousImaginary,
                    currentReal,
                    currentImaginary)
                : null;
        state.PreviousDemodulationReal208 = currentReal;
        state.PreviousDemodulationImaginary208 = currentImaginary;
        state.PreviousDemodulationBlockNumber = block.BlockNumber;
    }
}
