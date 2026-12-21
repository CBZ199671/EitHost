using EitHost.Core.Analysis;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Demodulation;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed record RealtimeRoiCallbacks(
    Func<string, bool> IsDisplayedSet,
    Func<RealtimeRunState, bool> ShouldUpdatePreview,
    Func<RealtimeRunState, bool> ShouldUpdateTemporal,
    Action<string, string> PublishReadiness,
    Action RequestPreviewFlush,
    Action RaiseSaveCanExecute,
    Func<RealtimeNeutralRoiSample, RealtimeRunState, Task> PersistTrustedNeutralEvidence,
    Action<string> Diagnostic,
    Action<string>? ReportHistoryFailure = null);

internal sealed class RealtimeRoiController
{
    internal const int SeriesLimit = 2000;
    private static readonly int BaselineFrameCount = new FixedRoiTemporalOptions().BaselineFrameCount;
    private readonly VisualizationWorkspaceViewModel workspace;
    private readonly RealtimePreviewStateStore previewState;
    private readonly RealtimeRoiCallbacks callbacks;

    internal RealtimeRoiController(
        VisualizationWorkspaceViewModel workspace,
        RealtimePreviewStateStore previewState,
        RealtimeRoiCallbacks callbacks)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.previewState = previewState ?? throw new ArgumentNullException(nameof(previewState));
        this.callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
    }

    internal void PublishProvisionalUnavailable(string setLabel)
    {
        PublishUnavailable(setLabel, "ROI：快速预览参考仅供观察；定量曲线等待正式参考稳定。");
    }

    internal void PublishProvisionalUnavailableIfCurrent(
        string setLabel,
        RealtimeRunState state,
        int dynamicGeneration,
        int referenceEpoch)
    {
        const string summary = "ROI：快速预览参考仅供观察；定量曲线等待正式参考稳定。";
        var snapshot = CreateUnavailableSnapshot(summary);
        var displayed = callbacks.IsDisplayedSet(setLabel);
        if (!previewState.TryCommitResultState(
                state,
                dynamicGeneration,
                referenceEpoch,
                () =>
                {
                    previewState.PublishRoi(setLabel, displayed, snapshot);
                    callbacks.PublishReadiness(
                        setLabel,
                        $"ROI 就绪：否 · {summary.Replace("ROI：", string.Empty, StringComparison.Ordinal)}");
                }))
        {
            return;
        }

        callbacks.RequestPreviewFlush();
    }

    internal void PublishUnavailable(string setLabel, string summary)
    {
        var snapshot = CreateUnavailableSnapshot(summary);
        previewState.PublishRoi(setLabel, callbacks.IsDisplayedSet(setLabel), snapshot);
        callbacks.PublishReadiness(
            setLabel,
            $"ROI 就绪：否 · {summary.Replace("ROI：", string.Empty, StringComparison.Ordinal)}");
        callbacks.RequestPreviewFlush();
    }

    private static RealtimeRoiPreviewSnapshot CreateUnavailableSnapshot(string summary) =>
        new(
            null,
            null,
            null,
            [],
            string.Empty,
            string.Empty,
            string.Empty,
            summary,
            FixedRoiTemporalVisualSnapshot.Empty);

    // Emit one explicit break at the first unavailable block of each outage.
    // No zero, baseline or repeated previous reading is an observation.
    internal void MarkMeasurementGap(RealtimeRunState state, RealtimeDemodulatedBlock block)
    {
        var generation = state.DynamicKalmanGeneration;
        var epoch = state.ReferenceEpoch;
        if (state.TryDeferRoiGap(block, generation, epoch)) return;
        MarkReconstructionGap(state, block, generation, epoch, block.MeasurementFlag ?? ContactImagingPolicy.Missing);
    }

    internal void MarkReconstructionGap(RealtimeRunState state, RealtimeDemodulatedBlock block,
        int generation, int epoch, string reason)
    {
        if (epoch <= 0 || state.ReferenceIsProvisional || state.ReferenceInvalidated) return;
        if (!ContactImagingPolicy.IsGap(reason)) reason = ContactImagingPolicy.Missing;
        var time = state.Config is { } config
            ? RealtimeDerivedPersistenceController.CalculateBlockAcquiredAt(config, state, block)
            : block.TimeDivision?.SampleMidpoint ?? DateTimeOffset.UtcNow;
        var label = state.SetLabel;
        var historyRevision = workspace.RoiHistoryRevision;
        var inserted = false;
        previewState.TryCommitResultState(state, generation, epoch, () =>
        {
            if (historyRevision != workspace.RoiHistoryRevision) return;
            previewState.RoiSeriesBySet.TryGetValue(label, out var series);
            previewState.FixedRoiSamplesBySet.TryGetValue(label, out var samples);
            var previous = series?.LastOrDefault();
            var fixedPrevious = samples?.LastOrDefault();
            // An empty selected cell can lag behind the complete grid. Only the
            // latest grid sample can say whether the whole layer has recovered.
            var lastFlag = fixedPrevious is null ? previous?.MeasurementFlag : fixedPrevious.MeasurementFlag;
            if (ContactImagingPolicy.IsGap(lastFlag) ||
                (fixedPrevious?.ReferenceEpoch ?? previous?.ReferenceEpoch) != epoch ||
                block.BlockNumber <= (fixedPrevious?.BlockNumber ?? previous?.BlockNumber ?? 0)) return;

            var index = Math.Max(previous?.FrameIndex ?? 0, fixedPrevious?.FrameIndex ?? 0) + 1;
            if (previous is not null && previous.ReferenceEpoch == epoch &&
                !ContactImagingPolicy.IsGap(previous.MeasurementFlag))
            {
                series!.Add(RoiVisualizationEngine.MissingPoint(previous, index, block.BlockNumber, time, reason));
                if (fixedPrevious is null && series.Count > SeriesLimit)
                {
                    previewState.ArchiveCurvePointUnsafe(
                        label, series[0], callbacks.ReportHistoryFailure ?? callbacks.Diagnostic);
                    series.RemoveAt(0);
                }
            }
            if (fixedPrevious is not null)
            {
                var sample = RoiVisualizationEngine.MissingSample(fixedPrevious, index, block.BlockNumber, time, reason);
                previewState.ArchiveFixedSampleUnsafe(label, sample, callbacks.ReportHistoryFailure ?? callbacks.Diagnostic);
                samples!.Add(sample);
                TrimFixedSamplesUnsafe(label, samples, series);
            }
            inserted = true;
        });
        if (inserted)
        {
            QueueRoiVisualRebuild(state, generation, epoch, historyRevision, defer: false);
            callbacks.PublishReadiness(label, $"ROI 缺口 · {ContactImagingPolicy.Describe(reason)}，恢复后继续记录。");
            callbacks.RequestPreviewFlush();
        }
    }

    internal void PublishMeasurement(
        string setLabel,
        RealtimeReconstructionResult result,
        double qualityWeight,
        RealtimeRunState state,
        int referenceEpoch,
        int dynamicGeneration,
        string referenceLockKind,
        string valueSource = RoiValueSource.InverseReconstruction)
    {
        if (!state.IsReconstructionContextCurrent(dynamicGeneration, referenceEpoch))
        {
            return;
        }

        // The in-flight result belongs to the selection that admitted it, even
        // when projecting the neutral backlog triggers an explicit clear.
        var revision = workspace.RoiHistoryRevision;
        if (!string.Equals(valueSource, RoiValueSource.TrustedNeutral, StringComparison.Ordinal))
        {
            FlushPendingNeutralMeasurements(setLabel, state);
            // HandleNoChangeAsync has already submitted the neutral ROI. The
            // paired solve supplies mesh geometry and a fresh layer only.
            if (result.TimeDivision?.TrustedZeroDifference == true) return;
        }

        if (revision != workspace.RoiHistoryRevision) return;
        var projection = Project(state, result);
        PublishMeasurementCore(setLabel, projection, result.BlockNumber, result.AcquiredAt ?? result.CompletedAt,
            qualityWeight, state, valueSource, referenceEpoch > 0 ? referenceEpoch : null, referenceLockKind,
            revision, dynamicGeneration, result.MeasurementFlag);
    }

    private readonly record struct Projection(
        RoiSelectionSnapshot Selection, RoiConductivityMeasurement? Custom,
        IReadOnlyList<RoiConductivityMeasurement>? Measurements, FixedRoiTemporalSample? Grid);

    private Projection Project(RealtimeRunState state, RealtimeReconstructionResult result)
    {
        var selection = RoiVisualizationEngine.CaptureSelection(workspace);
        var mesh = state.RoiMesh;
        if (mesh is null || !mesh.Matches(result)) state.RoiMesh = mesh = new RealtimeRoiMesh(result);
        if (selection.FixedCell is null)
            return new(selection, mesh.Measure(selection.CustomDefinition!, result.Conductivity), null, null);

        var measurements = mesh.MeasureAll(workspace.FixedRoiGrid, result.Conductivity);
        // The arrays describe this spatial field only. Timing, quality and
        // reference identity are set separately for every recorded observation.
        var grid = FixedRoiTemporalSample.FromMeasurements(0, 0, default, 0, measurements);
        return new(selection, null, measurements, grid);
    }

    private void PublishMeasurementCore(
        string setLabel,
        Projection projection,
        int blockNumber,
        DateTimeOffset capturedAt,
        double qualityWeight,
        RealtimeRunState state,
        string valueSource,
        int? referenceEpoch,
        string referenceLockKind,
        int historyRevision,
        int? expectedDynamicGeneration = null,
        string? measurementFlag = null,
        int? resumeAt = null,
        bool draw = true)
    {
        bool IsCurrentResult() => expectedDynamicGeneration is null ||
            referenceEpoch is { } epoch &&
            state.IsReconstructionContextCurrent(expectedDynamicGeneration.Value, epoch);

        if (!IsCurrentResult() || historyRevision != workspace.RoiHistoryRevision) return;
        var roi = projection.Selection;
        var measurements = projection.Measurements;
        var fixedSample = projection.Grid;
        RoiCurvePoint? SelectedPoint(RoiSelectionSnapshot selection)
        {
            var measurement = selection.FixedCell is { } cell
                ? measurements![RoiVisualizationEngine.GetFixedRoiCellIndex(workspace.FixedRoiGrid, cell.Id)]
                : projection.Custom!;
            return RoiVisualizationEngine.CreateRoiCurvePointFromMeasurement(setLabel, 0, blockNumber,
                capturedAt, qualityWeight, referenceEpoch, referenceLockKind, measurement, selection, valueSource);
        }

        var point = SelectedPoint(roi);
        if (historyRevision != workspace.RoiHistoryRevision) return;
        if (!IsCurrentResult())
        {
            return;
        }

        if (point is null && fixedSample is null)
        {
            if (!draw) return;
            var displayed = callbacks.IsDisplayedSet(setLabel);
            if (!previewState.TryCommitResultState(
                    state,
                    expectedDynamicGeneration,
                    referenceEpoch,
                    () =>
                    {
                        if (historyRevision != workspace.RoiHistoryRevision ||
                            roi.Revision != workspace.RoiDefinitionRevision) return;
                        state.QueueRoiPreview(null, defer: false, callbacks.Diagnostic);
                        previewState.PublishRoi(
                            setLabel,
                            displayed,
                            new RealtimeRoiPreviewSnapshot(
                                null,
                                null,
                                null,
                                [],
                                string.Empty,
                                string.Empty,
                                string.Empty,
                                "ROI：当前选区没有命中重构单元。",
                                FixedRoiTemporalVisualSnapshot.Empty));
                        callbacks.PublishReadiness(setLabel, "ROI 就绪：是 · 当前参考 epoch 正常发布");
                    }))
            {
                return;
            }

            callbacks.RequestPreviewFlush();
            return;
        }

        var shouldUpdatePreview = draw && callbacks.ShouldUpdatePreview(state);
        var drawNow = shouldUpdatePreview && (fixedSample is null || callbacks.ShouldUpdateTemporal(state));
        var revisionCurrent = true;
        if (!previewState.TryCommitResultState(
                state,
                expectedDynamicGeneration,
                referenceEpoch,
                () =>
                {
                    if (historyRevision != workspace.RoiHistoryRevision)
                    {
                        revisionCurrent = false;
                        return;
                    }
                    if (roi.Revision != workspace.RoiDefinitionRevision)
                    {
                        // A click within the fixed grid changes only which cell is
                        // shown. A clear, grid-mode change or custom edit invalidates it.
                        var current = RoiVisualizationEngine.CaptureSelection(workspace);
                        if (measurements is null || current.FixedCell is null ||
                            historyRevision != workspace.RoiHistoryRevision)
                        {
                            revisionCurrent = false;
                            return;
                        }
                        roi = current;
                        point = SelectedPoint(roi);
                    }

                    var series = previewState.RoiSeriesBySet.TryGetValue(setLabel, out var existing)
                        ? existing
                        : previewState.RoiSeriesBySet[setLabel] = [];
                    var lastSeriesFrameIndex = series.Count == 0 ? 0 : series[^1].FrameIndex;
                    var lastFixedFrameIndex = previewState.FixedRoiSamplesBySet.TryGetValue(setLabel, out var priorSamples) &&
                        priorSamples.Count > 0
                            ? priorSamples[^1].FrameIndex
                            : 0;
                    var nextFrameIndex = Math.Max(resumeAt ?? 1, Math.Max(lastSeriesFrameIndex, lastFixedFrameIndex) + 1);
                    if (point is not null)
                    {
                        point = point with { FrameIndex = nextFrameIndex, MeasurementFlag = measurementFlag };
                        series.Add(point);
                        previewState.RoiNoiseAnchorsBySet.TryGetValue(setLabel, out var anchor);
                        RoiVisualizationEngine.ApplyRealtimeRoiFilteringUnsafe(series, anchor);
                        point = series[^1];
                        if (point is { NoiseBandReady: true, MeasurementFlag: null })
                            previewState.RoiNoiseAnchorsBySet[setLabel] = point;
                    }

                    if (fixedSample is null && series.Count > SeriesLimit)
                    {
                        previewState.ArchiveCurvePointUnsafe(setLabel, series[0],
                            callbacks.ReportHistoryFailure ?? callbacks.Diagnostic);
                        series.RemoveAt(0);
                    }

                    if (fixedSample is not null)
                    {
                        var samples = previewState.FixedRoiSamplesBySet.TryGetValue(setLabel, out var existingSamples)
                            ? existingSamples
                            : previewState.FixedRoiSamplesBySet[setLabel] = [];
                        fixedSample = fixedSample with
                        {
                            FrameIndex = nextFrameIndex, BlockNumber = blockNumber, CapturedAt = capturedAt,
                            QualityWeight = double.IsFinite(qualityWeight) ? qualityWeight : 0,
                            ReferenceEpoch = referenceEpoch, ReferenceLockKind = referenceLockKind,
                            MeasurementFlag = measurementFlag, TrustedNeutral = valueSource == RoiValueSource.TrustedNeutral
                        };
                        previewState.ArchiveFixedSampleUnsafe(setLabel, fixedSample,
                            callbacks.ReportHistoryFailure ?? callbacks.Diagnostic);
                        samples.Add(fixedSample);
                        TrimFixedSamplesUnsafe(setLabel, samples, series);
                    }
                }))
        {
            return;
        }
        if (!draw || !revisionCurrent || !IsCurrentResult()) return;
        QueueRoiVisualRebuild(state, expectedDynamicGeneration, referenceEpoch, historyRevision, defer: !drawNow);
    }

    internal static RealtimeNeutralRoiSample CaptureNeutral(RealtimeDemodulatedBlock block, RealtimeRunState state)
    {
        var (epoch, kind) = state.CaptureReferenceIdentity();
        return new RealtimeNeutralRoiSample(
            block.BlockNumber,
            block.QualityWeight,
            state.Config is { } config
                ? RealtimeDerivedPersistenceController.CalculateBlockAcquiredAt(config, state, block)
                : block.TimeDivision?.SampleMidpoint ?? DateTimeOffset.UtcNow,
            epoch > 0 ? epoch : null,
            kind,
            block.StartSampleIndex,
            block.EndSampleIndex);
    }

    internal async Task PublishNeutralAsync(
        string setLabel,
        RealtimeDemodulatedBlock block,
        RealtimeRunState state)
    {
        // A relock may occur during write admission. Live and replay must share
        // the identity of this observation, including when geometry arrives later.
        var historyRevision = workspace.RoiHistoryRevision;
        var sample = CaptureNeutral(block, state);
        await callbacks.PersistTrustedNeutralEvidence(sample, state).ConfigureAwait(false);
        lock (state.PendingNeutralRoiGate)
        {
            if (state.NeutralIntakeClosed || historyRevision != workspace.RoiHistoryRevision) return;
            var geometry = state.RoiGeometry;
            if (geometry is null || geometry.CellConnectivity.GetLength(0) == 0)
            {
                var queue = state.PendingNeutralRoiSamples;
                if (state.PendingNeutralRevision != historyRevision)
                {
                    queue.Clear();
                    state.PendingNeutralRevision = historyRevision;
                }
                state.FlushRemainingNeutral ??= () => FlushPendingNeutralMeasurements(setLabel, state);
                queue.Enqueue(sample);
                if (queue.Count > SeriesLimit)
                {
                    var older = queue.Dequeue();
                    previewState.TryCommitResultState(state, null, null, () =>
                    {
                        if (historyRevision != workspace.RoiHistoryRevision) return;
                        if (!previewState.DeferredNeutralBySet.TryGetValue(setLabel, out var archive))
                            previewState.DeferredNeutralBySet[setLabel] = archive =
                                new(callbacks.ReportHistoryFailure ?? callbacks.Diagnostic);
                        archive.Append(older);
                    });
                }
                return;
            }

            FlushPendingNeutralMeasurements(setLabel, state);
            var projection = ProjectNeutral(sample, state, geometry);
            PublishNeutralMeasurement(setLabel, sample, state, projection, historyRevision);
        }
    }

    private void FlushPendingNeutralMeasurements(string setLabel, RealtimeRunState state)
    {
        lock (state.PendingNeutralRoiGate)
        {
            var queue = state.PendingNeutralRoiSamples;
            if (queue.Count == 0) return;
            var revision = state.PendingNeutralRevision;
            if (revision != workspace.RoiHistoryRevision)
            {
                queue.Clear();
                state.FlushRemainingNeutral = null;
                return;
            }
            var geometry = state.RoiGeometry;
            if (geometry is null || geometry.CellConnectivity.GetLength(0) == 0)
            {
                if (state.NeutralIntakeClosed)
                    callbacks.Diagnostic($"{setLabel} ROI 尚无网格，未将中性观测转换为分区测量。");
                return;
            }

            DeferredNeutralHistory? earlier;
            lock (previewState.Gate) previewState.DeferredNeutralBySet.TryGetValue(setLabel, out earlier);
            // Only reproject the bounded display window and its initial baseline.
            // Older points stay compressed until an export actually needs them.
            state.FlushRemainingNeutral = null;
            var projection = ProjectNeutral(queue.Peek(), state, geometry);
            if (projection.Grid is null && projection.Custom?.HasValue != true)
            {
                // No spatial measurement exists for this selection. Do not use
                // a later, unrelated inversion as the archived unit-field template.
                if (earlier is not null)
                {
                    lock (previewState.Gate)
                    {
                        if (previewState.DeferredNeutralBySet.TryGetValue(setLabel, out var archive) &&
                            ReferenceEquals(archive, earlier))
                        {
                            previewState.DeferredNeutralBySet.Remove(setLabel);
                            archive.Dispose();
                        }
                    }
                }
                var last = queue.Last();
                queue.Clear();
                PublishNeutralMeasurement(setLabel, last, state, projection, revision);
                return;
            }
            if (earlier is not null)
            {
                foreach (var initial in earlier.Initial)
                    PublishNeutralMeasurement(setLabel, initial, state, projection, revision, draw: false);
            }
            int? resumeAt = earlier?.Count + 1;
            while (queue.TryDequeue(out var pending))
            {
                if (revision != workspace.RoiHistoryRevision) { queue.Clear(); break; }
                PublishNeutralMeasurement(setLabel, pending, state, projection, revision, resumeAt, draw: queue.Count == 0);
                resumeAt = null;
            }
        }
    }

    private Projection ProjectNeutral(RealtimeNeutralRoiSample sample, RealtimeRunState state, RealtimeRoiGeometry geometry)
    {
        var valueCount = string.Equals(
            geometry.MeshIndexMetadata.ParameterEntity,
            ReconstructionParameterEntity.Node,
            StringComparison.Ordinal)
                ? geometry.NodeCoords.GetLength(0)
                : geometry.CellConnectivity.GetLength(0);

        var neutralValues = state.NeutralRoiValues;
        if (neutralValues?.Length != valueCount)
        {
            neutralValues = new double[valueCount];
            Array.Fill(neutralValues, 1.0);
            state.NeutralRoiValues = neutralValues;
        }
        var neutral = new RealtimeReconstructionResult(
            sample.BlockNumber,
            string.Empty,
            neutralValues,
            geometry.NodeCoords,
            geometry.CellConnectivity,
            sample.ObservedAt,
            TimeSpan.Zero,
            OutputPersisted: false,
            ReconstructionScaleStatus: ReconstructionScale.ModelRelative,
            ReconstructionScaleProvenance: ReconstructionScale.NormalizedModelProvenance,
            MeshIndexMetadata: geometry.MeshIndexMetadata);
        return Project(state, neutral);
    }

    private void PublishNeutralMeasurement(string setLabel, RealtimeNeutralRoiSample sample, RealtimeRunState state,
        Projection projection, int historyRevision, int? resumeAt = null, bool draw = true)
    {
        PublishMeasurementCore(setLabel, projection, sample.BlockNumber, sample.ObservedAt, sample.QualityWeight,
            state, RoiValueSource.TrustedNeutral, sample.ReferenceEpoch, sample.ReferenceLockKind,
            historyRevision, resumeAt: resumeAt, draw: draw);
    }

    private void QueueRoiVisualRebuild(RealtimeRunState state, int? generation, int? epoch, int historyRevision, bool defer)
    {
        // Coalesce only the rendering. Every observation has already entered its
        // history. The worker copies the current window only when it will draw it.
        // A queued neutral observation may belong to a former reference. Keep
        // its original identity in history but never repaint a newer reference.
        generation ??= state.DynamicKalmanGeneration;
        state.QueueRoiPreview(token => RenderLatestRoi(state, generation, epoch, historyRevision, token),
            defer, callbacks.Diagnostic);
    }

    private void RenderLatestRoi(RealtimeRunState state, int? generation, int? epoch,
        int historyRevision, CancellationToken token)
    {
        var label = state.SetLabel;
        if (token.IsCancellationRequested || historyRevision != workspace.RoiHistoryRevision) return;
        var roi = RoiVisualizationEngine.CaptureSelection(workspace);
        var ring = workspace.FixedRoiAngularRingNumber;
        var mode = workspace.FixedRoiTemporalMapMode;
        var grid = workspace.FixedRoiGrid;
        var canvas = workspace.RoiImageCanvasSize;
        FixedRoiTemporalSample[] samples = [];
        RoiCurvePoint[] series = [];
        RoiCurvePoint? latest;
        lock (previewState.Gate)
        {
            previewState.RoiSeriesBySet.TryGetValue(label, out var points);
            latest = points?.LastOrDefault();
            if (roi.FixedCell is not null)
            {
                if (!previewState.FixedRoiSamplesBySet.TryGetValue(label, out var history) || history.Count == 0) return;
                samples = [.. history];
            }
            else
            {
                if (points is null || latest is null || latest.RoiSelection.Revision != roi.Revision) return;
                series = [.. points];
            }
        }

        var fixedSample = samples.LastOrDefault();
        if (epoch is { } expected && (fixedSample?.ReferenceEpoch ?? latest?.ReferenceEpoch) != expected) return;
        var block = fixedSample?.BlockNumber ?? latest!.BlockNumber;
        var flag = fixedSample is null ? latest!.MeasurementFlag : fixedSample.MeasurementFlag;
        var gap = ContactImagingPolicy.IsGap(flag);
        var notice = flag is null ? "" : $" · {ContactImagingPolicy.Describe(flag)}" + (gap ? "" : " · 仅供观察");
        var readiness = gap ? $"ROI 缺口 · {ContactImagingPolicy.Describe(flag)}，恢复后继续记录。"
            : flag is not null ? $"ROI 已标记{notice}" : "ROI 就绪：是 · 当前参考 epoch 正常发布";
        RealtimeRoiPreviewSnapshot snapshot;
        FixedRoiTemporalAnalysis? analysis = null;
        if (roi.FixedCell is { } cell && fixedSample is not null)
        {
            var cellIndex = RoiVisualizationEngine.GetFixedRoiCellIndex(grid, cell.Id);
            var count = fixedSample.SelectedMeshCellCounts[cellIndex];
            var value = fixedSample.MeanConductivity[cellIndex];
            var source = fixedSample.TrustedNeutral ? RoiValueSource.TrustedNeutral : RoiValueSource.InverseReconstruction;
            var selectedText = gap ? "本帧缺测" : count == 0 ? "选中区无重构单元"
                : $"{RoiVisualizationEngine.FormatRoiValueSourceLabel(source)} {value:F4} · {count} 单元";
            analysis = RoiVisualizationEngine.AnalyzeLatestFixedRoiEpoch(grid, samples,
                state.FixedRoiWindow ??= new FixedRoiTemporalAnalyzer.RollingWindow());
            var visual = FixedRoiTemporalVisualization.Build(grid, analysis, cell, analysis.Frames.Count - 1,
                ring, mode, canvas, VisualizationGeometry.PaddingFor(canvas));
            snapshot = new(null, null, null, [], string.Empty, string.Empty, string.Empty,
                $"ROI 实时：{samples.Length} 帧 · block {block} · {selectedText}{notice}", visual);
        }
        else
        {
            var chart = RoiVisualizationEngine.BuildRoiCurveChart(series);
            var selectedText = gap ? "本帧缺测"
                : $"{RoiVisualizationEngine.FormatRoiValueSourceLabel(latest!.ValueSource)} {latest.MeanConductivity:F4} · {latest.SelectedCellCount} 单元";
            var metrics = gap ? "" : RoiVisualizationEngine.FormatRoiFilterCountSummary(series) +
                RoiVisualizationEngine.FormatRoiNoiseSummary(series);
            snapshot = new(chart.Geometry, chart.RawGeometry, chart.NoiseBandGeometry, chart.Markers,
                chart.AxisStart, chart.AxisMiddle, chart.AxisEnd,
                $"ROI 实时：{series.Length} 帧 · block {block} · {selectedText}{notice}{metrics}",
                FixedRoiTemporalVisualSnapshot.Empty, chart.Observation);
        }

        var published = false;
        var displayed = callbacks.IsDisplayedSet(label);
        previewState.TryCommitResultState(state, generation, epoch, () =>
        {
            if (token.IsCancellationRequested || historyRevision != workspace.RoiHistoryRevision ||
                roi.Revision != workspace.RoiDefinitionRevision ||
                (analysis is not null && (ring != workspace.FixedRoiAngularRingNumber ||
                    mode != workspace.FixedRoiTemporalMapMode))) return;
            if (analysis is not null) UpdatePinnedFramesUnsafe(label, samples, analysis);
            previewState.PublishRoi(label, displayed, snapshot);
            callbacks.PublishReadiness(label, readiness);
            published = true;
        });
        if (!published) return;
        callbacks.RaiseSaveCanExecute();
        callbacks.RequestPreviewFlush();
    }

    private void TrimFixedSamplesUnsafe(string setLabel, List<FixedRoiTemporalSample> samples, List<RoiCurvePoint>? series)
    {
        var last = samples[^1];
        if (!previewState.FixedRoiPinnedFramesBySet.TryGetValue(setLabel, out var pins) ||
            samples.Count < 2 || samples[^2].ReferenceEpoch != last.ReferenceEpoch ||
            samples[^2].ReferenceLockKind != last.ReferenceLockKind)
        {
            previewState.FixedRoiPinnedFramesBySet[setLabel] = pins = new();
        }

        // Arrival frames, map baseline and trusted neutral calibration have
        // independent budgets. An early event cannot consume a baseline slot.
        var pinned = pins.Frames;
        if (pins.BaselineCount < BaselineFrameCount && FixedRoiTemporalAnalyzer.IsBaselineCandidate(last))
        {
            pinned.Add(last.FrameIndex);
            pins.BaselineCount++;
        }
        if (pins.NeutralCount < RoiVisualizationEngine.NoiseWarmupSampleCount &&
            RoiVisualizationEngine.CanWarmUpNoiseModel(last))
        {
            pinned.Add(last.FrameIndex);
            pins.NeutralCount++;
        }

        while (samples.Count > SeriesLimit)
        {
            var removeIndex = samples.FindIndex(sample => !pinned.Contains(sample.FrameIndex));
            if (removeIndex < 0)
            {
                removeIndex = Math.Min(BaselineFrameCount, samples.Count - 1);
            }

            // Map and selected curve must evict the very same frame. Some
            // regions contain no mesh cells and therefore have fewer points.
            if (series is { Count: > 0 })
            {
                var id = samples[removeIndex].FrameIndex;
                var pointIndex = removeIndex < series.Count && series[removeIndex].FrameIndex == id
                    ? removeIndex : series.FindIndex(point => point.FrameIndex == id);
                if (pointIndex >= 0) series.RemoveAt(pointIndex);
            }
            samples.RemoveAt(removeIndex);
        }

        PrunePinnedFrames(samples, pinned);
    }

    private void UpdatePinnedFramesUnsafe(
        string setLabel,
        IReadOnlyList<FixedRoiTemporalSample> samples,
        FixedRoiTemporalAnalysis analysis)
    {
        if (!previewState.FixedRoiPinnedFramesBySet.TryGetValue(setLabel, out var pins) ||
            !previewState.FixedRoiSamplesBySet.TryGetValue(setLabel, out var current) || current.Count == 0 ||
            current[^1].ReferenceEpoch != samples[^1].ReferenceEpoch ||
            current[^1].ReferenceLockKind != samples[^1].ReferenceLockKind) return;
        var pinned = pins.Frames;
        foreach (var cell in analysis.Cells)
        {
            if (cell.ArrivalSeriesIndex is not { } arrivalIndex)
            {
                continue;
            }

            for (var offset = 0; offset < analysis.Options.ArrivalConsecutiveFrames; offset++)
            {
                var seriesIndex = arrivalIndex + offset;
                if (seriesIndex < analysis.Frames.Count)
                {
                    pinned.Add(analysis.Frames[seriesIndex].FrameIndex);
                }
            }
        }

        PrunePinnedFrames(current, pinned);
    }

    private static void PrunePinnedFrames(
        IReadOnlyList<FixedRoiTemporalSample> samples,
        HashSet<int> pinned)
    {
        if (pinned.Count <= SeriesLimit)
        {
            return;
        }

        pinned.IntersectWith(samples.Select(sample => sample.FrameIndex));
    }
}
