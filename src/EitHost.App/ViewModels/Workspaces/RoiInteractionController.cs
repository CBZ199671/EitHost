using System.IO;
using System.Text;
using EitHost.Core.Analysis;
using EitHost.Core.Concurrency;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed record RoiInteractionCallbacks(
    Func<string?> SelectedSetLabel,
    Func<string, bool> IsDisplayedSet,
    Func<string, string, string, string?> PromptSaveFile,
    Action<string> PublishStatus,
    Action<string> LogExport,
    Action<Action> PostToUi);

internal sealed class RoiInteractionController : IDisposable
{
    private const string FixedNominalMode = "fixed_nominal";
    private readonly VisualizationWorkspaceViewModel workspace;
    private readonly RealtimePreviewStateStore previewState;
    private readonly RealtimePreviewController preview;
    private readonly ReplayVisualizationController replay;
    private readonly string dataRootPath;
    private readonly string sessionDirectory;
    private readonly RoiInteractionCallbacks callbacks;
    private readonly LatestOnlyAsyncWorker<RoiInteractionRebuildRequest> rebuildWorker;
    private long rebuildVersion;
    private bool pendingCurveRebuild;

    internal RoiInteractionController(
        VisualizationWorkspaceViewModel workspace,
        RealtimePreviewStateStore previewState,
        RealtimePreviewController preview,
        ReplayVisualizationController replay,
        string dataRootPath,
        string sessionDirectory,
        RoiInteractionCallbacks callbacks)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.previewState = previewState ?? throw new ArgumentNullException(nameof(previewState));
        this.preview = preview ?? throw new ArgumentNullException(nameof(preview));
        this.replay = replay ?? throw new ArgumentNullException(nameof(replay));
        this.dataRootPath = Path.GetFullPath(dataRootPath);
        this.sessionDirectory = Path.GetFullPath(sessionDirectory);
        this.callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
        rebuildWorker = new LatestOnlyAsyncWorker<RoiInteractionRebuildRequest>(
            ProcessRebuildAsync,
            ex => callbacks.PublishStatus($"ROI 交互重建失败：{ex.Message}"));
    }

    internal void HandleDefinitionChanged(bool fixedCellChanged)
    {
        if (fixedCellChanged)
        {
            RebuildFixedSelection();
            return;
        }

        Clear(resetSummary: false);
        replay.InvalidateRoi();
    }

    internal void RebuildFixedSelection()
    {
        QueueRebuild(includeCurve: true);
    }

    internal void RebuildTemporalViews()
    {
        QueueRebuild(includeCurve: false);
    }

    private void QueueRebuild(bool includeCurve)
    {
        // Coalescing a ring/map redraw must not discard a pending cell selection.
        pendingCurveRebuild |= includeCurve;
        var roi = RoiVisualizationEngine.CaptureSelection(workspace) with
        {
            CanvasSize = workspace.RoiImageCanvasSize
        };
        var version = Interlocked.Increment(ref rebuildVersion);
        rebuildWorker.TryPost(new RoiInteractionRebuildRequest(
            version,
            pendingCurveRebuild,
            roi,
            workspace.FixedRoiGrid,
            workspace.SelectedFixedRoiCell,
            workspace.FixedRoiAngularRingNumber,
            workspace.FixedRoiTemporalMapMode));
    }

    private ValueTask ProcessRebuildAsync(RoiInteractionRebuildRequest request, CancellationToken cancellationToken)
    {
        (string SetLabel, List<FixedRoiTemporalSample> History, FixedRoiTemporalSample[] Samples)[] realtimeSamples;
        lock (previewState.Gate)
        {
            realtimeSamples = previewState.FixedRoiSamplesBySet
                .Where(item => item.Value.Count > 0)
                .Select(item => (item.Key, item.Value, item.Value.ToArray()))
                .ToArray();
        }

        var rebuilt = new List<RebuiltRoi>();
        foreach (var item in realtimeSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Version != Volatile.Read(ref rebuildVersion)) return ValueTask.CompletedTask;
            var analysis = RoiVisualizationEngine.AnalyzeLatestFixedRoiEpoch(request.Grid, item.Samples);
            var series = request.IncludeCurve
                ? RoiVisualizationEngine.CreateFixedRoiCurveSeries(
                    request.Grid,
                    item.SetLabel,
                    item.Samples,
                    request.Roi, applyRealtimeFiltering: true)
                : [];
            RoiCurveChart? chart = request.IncludeCurve
                ? RoiVisualizationEngine.BuildRoiCurveChart(series)
                : null;
            var visual = FixedRoiTemporalVisualization.Build(
                request.Grid,
                analysis,
                request.SelectedCell,
                analysis.Frames.Count - 1,
                request.RingNumber,
                request.MapMode,
                request.Roi.CanvasSize,
                VisualizationGeometry.PaddingFor(request.Roi.CanvasSize));
            rebuilt.Add(new RebuiltRoi(
                item.SetLabel,
                item.History,
                item.Samples[^1].FrameIndex,
                series,
                new RealtimeRoiPreviewSnapshot(
                    chart?.Geometry,
                    chart?.RawGeometry,
                    chart?.NoiseBandGeometry,
                    chart?.Markers ?? [],
                    chart?.AxisStart ?? string.Empty,
                    chart?.AxisMiddle ?? string.Empty,
                    chart?.AxisEnd ?? string.Empty,
                    request.IncludeCurve ? RoiVisualizationEngine.FormatRoiSeriesSummary("ROI 实时", series) : string.Empty,
                    visual,
                    chart?.Observation)));
        }

        if (request.Version == Volatile.Read(ref rebuildVersion) && !cancellationToken.IsCancellationRequested)
            callbacks.PostToUi(() => ApplyRebuild(request, rebuilt));
        return ValueTask.CompletedTask;
    }

    private void ApplyRebuild(
        RoiInteractionRebuildRequest request,
        IReadOnlyList<RebuiltRoi> rebuilt)
    {
        if (request.Version != Volatile.Read(ref rebuildVersion) ||
            request.Roi.Revision != workspace.RoiDefinitionRevision)
        {
            return;
        }

        pendingCurveRebuild = false;
        lock (previewState.Gate)
        {
            foreach (var item in rebuilt)
            {
                if (!previewState.FixedRoiSamplesBySet.TryGetValue(item.SetLabel, out var history) ||
                    !ReferenceEquals(history, item.History))
                {
                    continue;
                }

                var cache = previewState.GetOrCreateUnsafe(item.SetLabel);
                if (history.Count == 0) continue;
                var advanced = history[^1].FrameIndex != item.LastFrameIndex;
                if (request.IncludeCurve)
                {
                    if (advanced)
                    {
                        // The rolling window keeps baseline and arrival frames.
                        // Matching only by count drops those and revives evicted points.
                        var cursor = 0;
                        item.Series.RemoveAll(point =>
                        {
                            while (cursor < history.Count && history[cursor].FrameIndex < point.FrameIndex) cursor++;
                            return cursor == history.Count || history[cursor].FrameIndex != point.FrameIndex;
                        });
                        if (previewState.RoiSeriesBySet.TryGetValue(item.SetLabel, out var current))
                        {
                            foreach (var point in current)
                            {
                                if (point.FrameIndex <= item.LastFrameIndex ||
                                    point.RoiSelection.Revision != request.Roi.Revision) continue;
                                item.Series.Add(point);
                                RoiVisualizationEngine.ApplyRealtimeRoiFilteringUnsafe(item.Series);
                            }
                        }
                    }
                    previewState.RoiSeriesBySet[item.SetLabel] = item.Series;
                    if (item.Series.FindLast(point => point.NoiseBandReady && point.MeasurementFlag is null) is { } anchor)
                        previewState.RoiNoiseAnchorsBySet[item.SetLabel] = anchor;
                    else
                        previewState.RoiNoiseAnchorsBySet.Remove(item.SetLabel);

                    if (advanced) continue; // A fresher drawing is already queued.
                    cache.Roi = item.Snapshot;
                }
                else if (advanced) continue;
                else if (cache.Roi is { } existing)
                {
                    cache.Roi = existing with { FixedTemporal = item.Snapshot.FixedTemporal };
                }

                if (callbacks.IsDisplayedSet(item.SetLabel))
                {
                    previewState.PendingRoiUnsafe = cache.Roi;
                }
            }
        }

        if (request.IncludeCurve)
        {
            replay.QueueFixedSelectionRebuild();
        }
        else
        {
            replay.QueueTemporalViewRebuild();
        }

        workspace.SaveRoiCurveCommand.RaiseCanExecuteChanged();
        preview.RequestFlush();
    }

    public void Dispose()
    {
        Interlocked.Increment(ref rebuildVersion);
        rebuildWorker.Cancel();
        previewState.ClearAllRoi();
        rebuildWorker.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed record RebuiltRoi(
        string SetLabel,
        List<FixedRoiTemporalSample> History,
        int LastFrameIndex,
        List<RoiCurvePoint> Series,
        RealtimeRoiPreviewSnapshot Snapshot);

    private sealed record RoiInteractionRebuildRequest(
        long Version,
        bool IncludeCurve,
        RoiSelectionSnapshot Roi,
        FixedRoiGrid Grid,
        FixedRoiCell SelectedCell,
        int RingNumber,
        string MapMode);

    internal async Task SaveAsync(object? sourcePage)
    {
        try
        {
            var fromReplay = sourcePage is "replay" || sourcePage is null && HasReplayData();
            var replayAnalyses = fromReplay && workspace.RoiMode == FixedNominalMode
                ? replay.FixedRoiAnalyses.ToArray()
                : [];
            var currentLabel = callbacks.SelectedSetLabel() ?? "realtime";
            using var fixedSnapshot = !fromReplay && workspace.RoiMode == FixedNominalMode
                ? previewState.CaptureFixed(currentLabel) : null;
            if (replayAnalyses.Length > 0 || fixedSnapshot is { Count: > 0 })
            {
                var isReplay = replayAnalyses.Length > 0;
                var label = isReplay ? replay.ReplaySetLabel : currentLabel;
                var source = isReplay ? replay.ReplayExportSource : label;
                var grid = workspace.FixedRoiGrid;
                var lane = isReplay ? replay.ReplayLane : null;
                var revision = isReplay ? replay.ReplayRevisionId : null;
                if (callbacks.PromptSaveFile(CreateDefaultPath(source), "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*", ".csv") is not { } path)
                {
                    return;
                }

                var rows = await Task.Run(() =>
                {
                    var frames = isReplay
                        ? RoiCsvExporter.FromAnalyses(replayAnalyses)
                        : FixedRoiTemporalAnalyzer.ForExport(grid, fixedSnapshot!.Read);
                    WriteCsvAtomic(path, output =>
                        RoiCsvExporter.WriteFixedTemporal(output, grid, label, frames, lane, revision));
                    var count = isReplay ? replayAnalyses.Sum(item => item.Frames.Count) : fixedSnapshot!.Count;
                    return (long)count * grid.Cells.Count;
                }).ConfigureAwait(true);
                callbacks.PublishStatus($"固定 ROI 时空长表已保存：{path}");
                callbacks.LogExport($"{DateTime.Now:HH:mm:ss} fixed ROI temporal CSV saved {rows} rows {path}");
                return;
            }

            var replayCurve = fromReplay ? replay.RoiSeries.ToArray() : [];
            var isReplayCurve = fromReplay;
            using var curveSnapshot = isReplayCurve ? null : previewState.CaptureCurve(currentLabel);
            var curveSource = isReplayCurve ? replay.ReplayExportSource : currentLabel;
            var curveCount = isReplayCurve ? replayCurve.Length : curveSnapshot?.Count ?? 0;
            if (curveCount == 0)
            {
                callbacks.PublishStatus("当前没有可保存的 ROI 曲线。");
                return;
            }

            var curveLane = isReplayCurve ? replay.ReplayLane : null;
            var curveRevision = isReplayCurve ? replay.ReplayRevisionId : null;
            if (callbacks.PromptSaveFile(CreateDefaultPath(curveSource), "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*", ".csv") is not { } csvPath)
            {
                return;
            }

            await Task.Run(() => WriteCsvAtomic(csvPath, output => RoiCsvExporter.WriteCurve(
                output, isReplayCurve ? replayCurve : curveSnapshot!.Read(), curveLane, curveRevision)))
                .ConfigureAwait(true);
            callbacks.PublishStatus($"ROI 曲线已保存：{csvPath}");
            callbacks.LogExport($"{DateTime.Now:HH:mm:ss} ROI curve saved {curveCount} rows {csvPath}");
        }
        catch (Exception ex)
        {
            callbacks.PublishStatus($"ROI 导出失败：{ex.Message}");
            callbacks.LogExport($"{DateTime.Now:HH:mm:ss} ROI export failed {ex.Message}");
        }
    }

    private bool HasReplayData() => workspace.RoiMode == FixedNominalMode
        ? replay.FixedRoiAnalyses.Count > 0
        : replay.RoiSeries.Count > 0;

    internal bool CanSave(object? sourcePage)
    {
        if (sourcePage is "replay") return HasReplayData();
        if (sourcePage is null && HasReplayData()) return true;
        if (callbacks.SelectedSetLabel() is not { Length: > 0 } label) return false;
        lock (previewState.Gate)
        {
            return workspace.RoiMode == FixedNominalMode
                ? previewState.FixedRoiSamplesBySet.TryGetValue(label, out var samples) && samples.Count > 0
                : previewState.RoiSeriesBySet.TryGetValue(label, out var curve) && curve.Count > 0;
        }
    }

    internal void Clear()
    {
        workspace.InvalidateRoiRevision();
        Clear(resetSummary: true);
    }

    private void Clear(bool resetSummary)
    {
        Interlocked.Increment(ref rebuildVersion);
        pendingCurveRebuild = false;
        previewState.ClearAllRoi();
        workspace.RealtimeRoiCurveGeometry = null;
        workspace.RealtimeRoiRawCurveGeometry = null;
        workspace.RealtimeRoiNoiseBandGeometry = null;
        workspace.RealtimeRoiMarkers = [];
        workspace.RealtimeRoiObservation = null;
        workspace.RealtimeRoiAxisStart = string.Empty;
        workspace.RealtimeRoiAxisMiddle = string.Empty;
        workspace.RealtimeRoiAxisEnd = string.Empty;
        workspace.RealtimeFixedRoiTemporal = FixedRoiTemporalVisualSnapshot.Empty;
        workspace.RealtimeRoiSummary = resetSummary
            ? "ROI：实时曲线已清空，等待下一帧。"
            : "ROI：选区已更新，等待下一帧。";
        workspace.SaveRoiCurveCommand.RaiseCanExecuteChanged();
    }

    internal static void WriteCsvAtomic(string path, Action<TextWriter> write)
    {
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".EitHost.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var output = new StreamWriter(stream, Encoding.UTF8, bufferSize: 64 * 1024);
                write(output);
            }
            File.Move(temporary, destination, overwrite: true);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }
    }

    private string CreateDefaultPath(string source)
    {
        var directory = Directory.Exists(sessionDirectory) ? sessionDirectory : dataRootPath;
        var invalid = Path.GetInvalidFileNameChars();
        var safe = string.Concat(source.Select(character => invalid.Contains(character) ? '_' : character));
        return Path.Combine(
            directory,
            $"roi_curve_{(string.IsNullOrWhiteSpace(safe) ? "unnamed" : safe)}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
    }
}
