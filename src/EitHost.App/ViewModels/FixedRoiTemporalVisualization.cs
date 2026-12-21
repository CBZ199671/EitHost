using System.Globalization;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EitHost.Core.Analysis;
using EitHost.Core.Diagnostics.ElectrodeContact;

namespace EitHost.App.ViewModels;

public sealed class FixedRoiMapCellVisual : ObservableObject
{
    private Geometry geometry;
    private Brush fill;
    private double opacity;
    private string tooltip;

    public FixedRoiMapCellVisual(
        string cellId,
        Geometry geometry,
        Brush fill,
        double opacity,
        string tooltip)
    {
        CellId = cellId;
        this.geometry = geometry;
        this.fill = fill;
        this.opacity = opacity;
        this.tooltip = tooltip;
    }

    public string CellId { get; }

    public Geometry Geometry => geometry;

    public Brush Fill => fill;

    public double Opacity => opacity;

    public string Tooltip => tooltip;

    internal void Apply(FixedRoiMapCellVisual source)
    {
        ArgumentNullException.ThrowIfNull(source);
        SetProperty(ref geometry, source.Geometry, nameof(Geometry));
        SetProperty(ref fill, source.Fill, nameof(Fill));
        SetProperty(ref opacity, source.Opacity, nameof(Opacity));
        SetProperty(ref tooltip, source.Tooltip, nameof(Tooltip));
    }

    internal void UpdateGeometry(Geometry value) => SetProperty(ref geometry, value, nameof(Geometry));
}

public sealed record FixedRoiContextCurveVisual(
    string Label,
    Geometry Geometry,
    Brush Stroke,
    double StrokeThickness,
    DoubleCollection StrokeDashArray);

public sealed record FixedRoiTemporalVisualSnapshot(
    IReadOnlyList<FixedRoiMapCellVisual> MapCells,
    IReadOnlyList<FixedRoiContextCurveVisual> ContextCurves,
    ImageSource? RadialHeatmap,
    ImageSource? AngularHeatmap,
    Geometry? CentroidTrajectory,
    bool HasCentroid,
    double CentroidLeft,
    double CentroidTop,
    string AxisStart,
    string AxisMiddle,
    string AxisEnd,
    string MetricsSummary,
    string AngularSummary)
{
    public RoiObservationTrace? Observation { get; init; }

    public Visibility CentroidVisibility => HasCentroid ? Visibility.Visible : Visibility.Collapsed;

    public static FixedRoiTemporalVisualSnapshot Empty { get; } = new(
        [],
        [],
        null,
        null,
        null,
        false,
        0.0,
        0.0,
        string.Empty,
        string.Empty,
        string.Empty,
        "固定 ROI 时序：等待至少 10 帧基线与后续重构帧。",
        "周向：等待数据。");
}

public static class FixedRoiTemporalVisualization
{
    public const string ActivityMapMode = "activity";
    public const string ArrivalMapMode = "arrival";
    public const string QualityLegend = "紫色为告警实测，灰色为缺测或无基线";
    public const string AngularLegend = "蓝负、白零、橙正（z ±5） · " + QualityLegend;

    private const int HeatmapMaximumWidth = VisualizationGeometry.HeatmapMaximumWidth;
    private const double CurveCanvasWidth = VisualizationGeometry.DefaultPlotCanvasWidth;
    private const double CurveCanvasHeight = 220.0;
    private static readonly Color NegativeColor = Color.FromRgb(37, 99, 235);
    private static readonly Color PositiveColor = Color.FromRgb(249, 115, 22);
    private static readonly Color NeutralColor = Color.FromRgb(248, 250, 252);
    private static readonly Color MissingColor = Color.FromRgb(100, 116, 139);
    private static readonly Color ObservationColor = Color.FromRgb(139, 80, 200);
    private static readonly ConcurrentDictionary<uint, SolidColorBrush> BrushCache = new();
    private static readonly object MapGeometryCacheGate = new();
    private const int MapGeometryCacheCapacity = 8;
    private static readonly Dictionary<MapGeometryCacheKey, IReadOnlyList<Geometry>> MapGeometryCache = [];
    private static readonly LinkedList<MapGeometryCacheKey> MapGeometryCacheLru = new();

    public static FixedRoiTemporalVisualSnapshot Build(
        FixedRoiGrid grid,
        FixedRoiTemporalAnalysis analysis,
        FixedRoiCell selectedCell,
        int requestedFrameIndex,
        int angularRingNumber,
        string? mapMode,
        double canvasSize,
        double paddingPixels) =>
        Build(grid, analysis, selectedCell, requestedFrameIndex, angularRingNumber, mapMode, canvasSize, paddingPixels, null);

    // One instance per published playback calculation. Only the serial render
    // worker accesses it. Never share mutable WPF map items between frames.
    internal sealed class PlaybackCache
    {
        internal FixedRoiGrid? Grid;
        internal FixedRoiTemporalAnalysis? Analysis;
        internal string? Cell;
        internal int Ring;
        internal IReadOnlyList<FixedRoiContextCurveVisual>? Context;
        internal ImageSource? Radial;
        internal ImageSource? Angular;
        internal RoiObservationTrace? Observation;
    }

    internal static FixedRoiTemporalVisualSnapshot Build(
        FixedRoiGrid grid, FixedRoiTemporalAnalysis analysis, FixedRoiCell selectedCell,
        int requestedFrameIndex, int angularRingNumber, string? mapMode,
        double canvasSize, double paddingPixels, PlaybackCache? cache)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(selectedCell);
        if (analysis.Frames.Count == 0)
        {
            return FixedRoiTemporalVisualSnapshot.Empty;
        }

        var frameIndex = Math.Clamp(requestedFrameIndex, 0, analysis.Frames.Count - 1);
        var frame = analysis.Frames[frameIndex];
        var arrivalMode = string.Equals(mapMode, ArrivalMapMode, StringComparison.OrdinalIgnoreCase);
        var mapCells = BuildMapCells(grid, analysis, frame, arrivalMode, canvasSize, paddingPixels);
        var normalizedRing = Math.Clamp(angularRingNumber, 1, grid.RingCount);
        var sameAnalysis = cache is not null && ReferenceEquals(cache.Grid, grid) &&
            ReferenceEquals(cache.Analysis, analysis);
        var sameCell = sameAnalysis && cache!.Cell == selectedCell.Id;
        var contextCurves = sameCell ? cache!.Context! : BuildContextCurves(grid, analysis, selectedCell);
        var sameRing = sameAnalysis && cache!.Ring == normalizedRing;
        var columns = sameRing ? [] : HeatmapColumns(analysis.Frames);
        var radialHeatmap = sameAnalysis ? cache!.Radial : BuildHeatmap(grid, analysis, columns);
        var angularHeatmap = sameRing ? cache!.Angular :
            BuildHeatmap(grid, analysis, columns, grid.GetRingCells(normalizedRing));
        var trajectory = BuildCentroidTrajectory(
            analysis,
            frameIndex,
            canvasSize,
            paddingPixels,
            out var hasCentroid,
            out var centroidLeft,
            out var centroidTop);
        var axis = FormatTimeAxis(analysis.Frames);
        var selectedIndex = analysis.GetCellIndex(selectedCell.Id);
        var observation = sameCell ? cache!.Observation : RoiObservationTrace.Create(analysis.Frames,
            static f => f.MeasurementFlag, f => f.RawMeanConductivity[selectedIndex], CanConnectFrames, padding: 0);
        if (cache is not null)
        {
            cache.Grid = grid;
            cache.Analysis = analysis;
            cache.Cell = selectedCell.Id;
            cache.Ring = normalizedRing;
            cache.Context = contextCurves;
            cache.Radial = radialHeatmap;
            cache.Angular = angularHeatmap;
            cache.Observation = observation;
        }
        var metrics = FormatMetricsSummary(grid, analysis, frame, selectedCell, arrivalMode);
        var angularSummary = $"第 {normalizedRing} 环 · {grid.GetRingCells(normalizedRing).Count} 区 · 上=S01，向下按逆时针递增";
        return new FixedRoiTemporalVisualSnapshot(
            mapCells,
            contextCurves,
            radialHeatmap,
            angularHeatmap,
            trajectory,
            hasCentroid,
            centroidLeft,
            centroidTop,
            axis.Start,
            axis.Middle,
            axis.End,
            metrics,
            angularSummary)
        {
            Observation = observation
        };
    }

    public static Geometry CreateCellGeometry(
        FixedRoiCell cell,
        double canvasSize,
        double paddingPixels)
    {
        ArgumentNullException.ThrowIfNull(cell);
        var center = new Point(canvasSize / 2.0, canvasSize / 2.0);
        var domainRadius = (canvasSize / 2.0) - paddingPixels;
        var outerRadius = domainRadius * cell.OuterRadiusFraction;
        if (cell.IsCenter)
        {
            return Freeze(new EllipseGeometry(center, outerRadius, outerRadius));
        }

        var innerRadius = domainRadius * cell.InnerRadiusFraction;
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var outerStart = CreatePoint(center, outerRadius, cell.StartAngleRadians);
            var outerEnd = CreatePoint(center, outerRadius, cell.EndAngleRadians);
            var innerEnd = CreatePoint(center, innerRadius, cell.EndAngleRadians);
            var innerStart = CreatePoint(center, innerRadius, cell.StartAngleRadians);
            context.BeginFigure(outerStart, isFilled: true, isClosed: true);
            context.ArcTo(
                outerEnd,
                new Size(outerRadius, outerRadius),
                0.0,
                isLargeArc: false,
                SweepDirection.Counterclockwise,
                isStroked: true,
                isSmoothJoin: false);
            context.LineTo(innerEnd, isStroked: true, isSmoothJoin: false);
            context.ArcTo(
                innerStart,
                new Size(innerRadius, innerRadius),
                0.0,
                isLargeArc: false,
                SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }

        return Freeze(geometry);
    }

    private static IReadOnlyList<FixedRoiMapCellVisual> BuildMapCells(
        FixedRoiGrid grid,
        FixedRoiTemporalAnalysis analysis,
        FixedRoiTemporalFrame frame,
        bool arrivalMode,
        double canvasSize,
        double paddingPixels)
    {
        var maximumArrivalSeconds = 1.0e-9;
        if (arrivalMode)
            foreach (var cell in analysis.Cells)
                if (cell.ArrivalSecondsAfterBaseline is { } seconds)
                    maximumArrivalSeconds = Math.Max(maximumArrivalSeconds, seconds);
        var observing = frame.MeasurementFlag is not null && !ContactImagingPolicy.IsGap(frame.MeasurementFlag);
        var flagText = ContactImagingPolicy.Describe(frame.MeasurementFlag);
        var geometries = GetMapCellGeometries(grid, canvasSize, paddingPixels);
        var visuals = new FixedRoiMapCellVisual[grid.Cells.Count];
        for (var index = 0; index < grid.Cells.Count; index++)
        {
            var cell = grid.Cells[index];
            var summary = analysis.Cells[index];
            Brush fill;
            double opacity;
            if (arrivalMode)
            {
                if (summary.ArrivalSecondsAfterBaseline is { } arrivalSeconds)
                {
                    fill = CreateBrush(Interpolate(NegativeColor, PositiveColor, arrivalSeconds / maximumArrivalSeconds));
                    opacity = cell.IsCenter ? 0.46 : 0.78;
                }
                else
                {
                    fill = CreateBrush(MissingColor);
                    opacity = cell.IsCenter ? 0.20 : 0.34;
                }
            }
            else if (observing && HasReading(frame, index))
            {
                // No quantitative z is defined for an alarm. Leave the measured
                // reconstruction visible beneath the interactive cell outline.
                fill = Brushes.Transparent;
                opacity = 0;
            }
            else
            {
                var z = frame.ZScores[index];
                fill = CreateBrush(ColorForZ(z, analysis.Options.ZDisplayLimit));
                var magnitude = double.IsFinite(z)
                    ? Math.Clamp(Math.Abs(z) / analysis.Options.ZDisplayLimit, 0.0, 1.0)
                    : 0.0;
                opacity = (cell.IsCenter ? 0.16 : 0.24) + (0.56 * magnitude);
            }

            visuals[index] = new FixedRoiMapCellVisual(
                cell.Id,
                geometries[index],
                fill,
                opacity,
                FormatCellTooltip(cell, frame, summary, index, flagText));
        }

        return visuals;
    }

    private static IReadOnlyList<FixedRoiContextCurveVisual> BuildContextCurves(
        FixedRoiGrid grid,
        FixedRoiTemporalAnalysis analysis,
        FixedRoiCell selectedCell)
    {
        var selectedIndex = analysis.GetCellIndex(selectedCell.Id);
        var context = new List<NamedSeries>
        {
            new($"选中 {selectedCell.Id}", frame => frame.ZScores[selectedIndex], SeriesKind.Selected)
        };
        var neighborCells = FindContextNeighbors(grid, selectedCell);
        foreach (var neighbor in neighborCells.Take(4))
        {
            var index = analysis.GetCellIndex(neighbor.Id);
            context.Add(new NamedSeries(
                $"邻近 {neighbor.Id}",
                frame => frame.ZScores[index],
                SeriesKind.Neighbor));
        }

        if (context.Count < 6)
        {
            context.Add(selectedCell.IsCenter
                ? new NamedSeries("全域均值", frame => frame.GlobalMeanZScore, SeriesKind.Mean)
                : new NamedSeries(
                    $"第 {selectedCell.RingNumber} 环均值",
                    frame => frame.RingMeanZScores[selectedCell.RingNumber - 1],
                    SeriesKind.Mean));
        }

        var neighborPalette = new[]
        {
            Color.FromRgb(37, 99, 235),
            Color.FromRgb(14, 116, 144),
            Color.FromRgb(71, 85, 105),
            Color.FromRgb(100, 116, 139)
        };
        var neighborIndex = 0;
        var visuals = new List<FixedRoiContextCurveVisual>(context.Count);
        foreach (var series in context.Take(6))
        {
            var color = series.Kind switch
            {
                SeriesKind.Selected => PositiveColor,
                SeriesKind.Mean => Color.FromRgb(180, 126, 20),
                _ => neighborPalette[Math.Min(neighborIndex++, neighborPalette.Length - 1)]
            };
            var dash = series.Kind switch
            {
                SeriesKind.Mean => CreateDash(8.0, 4.0),
                SeriesKind.Neighbor => CreateDash(3.0, 3.0),
                _ => CreateDash()
            };
            visuals.Add(new FixedRoiContextCurveVisual(
                series.Label,
                BuildCurveGeometry(series.ValueAt, analysis.Frames, analysis.Options.ZDisplayLimit),
                CreateBrush(color),
                series.Kind == SeriesKind.Selected ? 2.8 : series.Kind == SeriesKind.Mean ? 2.0 : 1.35,
                dash));
        }

        return visuals;
    }

    private static IReadOnlyList<FixedRoiCell> FindContextNeighbors(FixedRoiGrid grid, FixedRoiCell selectedCell)
    {
        var neighbors = new List<FixedRoiCell>();
        if (selectedCell.SectorCount > 1)
        {
            var ring = grid.GetRingCells(selectedCell.RingNumber);
            neighbors.Add(ring[(selectedCell.SectorNumber - 2 + ring.Count) % ring.Count]);
            neighbors.Add(ring[selectedCell.SectorNumber % ring.Count]);
        }

        var angle = CellCenterAngle(selectedCell);
        if (selectedCell.RingNumber > 1)
        {
            neighbors.Add(NearestCellAtAngle(grid.GetRingCells(selectedCell.RingNumber - 1), angle));
        }

        if (selectedCell.RingNumber < grid.RingCount)
        {
            neighbors.Add(NearestCellAtAngle(grid.GetRingCells(selectedCell.RingNumber + 1), angle));
        }

        return neighbors
            .Where(cell => !string.Equals(cell.Id, selectedCell.Id, StringComparison.Ordinal))
            .DistinctBy(cell => cell.Id)
            .ToArray();
    }

    private static FixedRoiCell NearestCellAtAngle(IReadOnlyList<FixedRoiCell> cells, double targetAngle)
    {
        return cells.MinBy(cell => CircularDistance(CellCenterAngle(cell), targetAngle))!;
    }

    private static double CircularDistance(double first, double second)
    {
        var distance = Math.Abs(NormalizeAngle(first) - NormalizeAngle(second));
        return Math.Min(distance, (2.0 * Math.PI) - distance);
    }

    private static bool HasReading(FixedRoiTemporalFrame frame, int index) =>
        frame.SelectedMeshCellCounts[index] > 0 && double.IsFinite(frame.RawMeanConductivity[index]);

    private static int[] HeatmapColumns(IReadOnlyList<FixedRoiTemporalFrame> frames)
    {
        var width = Math.Min(HeatmapMaximumWidth, frames.Count);
        var columns = new int[width];
        for (var x = 0; x < width; x++)
            columns[x] = width == 1 ? 0 : (int)(((long)x * (frames.Count - 1) + (width - 1) / 2) / (width - 1));
        if (width >= frames.Count || width < 3) return columns;

        // Preserve the two endpoints. Inside each compressed time interval,
        // show an outage ahead of a warning, and a warning ahead of normal data.
        for (var i = 1; i < frames.Count - 1; i++)
        {
            var flag = frames[i].MeasurementFlag;
            if (flag is null) continue;
            var x = Math.Clamp((int)(((long)i * (width - 1) + (frames.Count - 1) / 2) / (frames.Count - 1)),
                1, width - 2);
            if (!ContactImagingPolicy.IsGap(frames[columns[x]].MeasurementFlag)) columns[x] = i;
        }
        return columns;
    }

    private static ImageSource BuildHeatmap(FixedRoiGrid grid, FixedRoiTemporalAnalysis analysis, int[] columns,
        IReadOnlyList<FixedRoiCell>? angularCells = null)
    {
        var width = columns.Length;
        var rowCount = angularCells?.Count ?? grid.RingCount;
        var pixels = new int[checked(width * rowCount)];
        var lowConfidenceLastRow = angularCells is null || angularCells[0].IsCenter;
        var cellIndexes = angularCells?.Select(cell => analysis.GetCellIndex(cell.Id)).ToArray();
        var ringHasReading = new bool[grid.RingCount];
        for (var x = 0; x < width; x++)
        {
            var frame = analysis.Frames[columns[x]];
            var observed = frame.MeasurementFlag is not null && !ContactImagingPolicy.IsGap(frame.MeasurementFlag);
            if (observed && cellIndexes is null)
            {
                Array.Clear(ringHasReading);
                for (var i = 0; i < grid.Cells.Count; i++)
                    if (HasReading(frame, i)) ringHasReading[grid.Cells[i].RingNumber - 1] = true;
            }

            for (var row = 0; row < rowCount; row++)
            {
                var index = cellIndexes is null ? rowCount - row - 1 : cellIndexes[row];
                var value = cellIndexes is null ? frame.RingMeanZScores[index] : frame.ZScores[index];
                var warning = observed && (cellIndexes is null ? ringHasReading[index] : HasReading(frame, index));
                pixels[(row * width) + x] = HeatmapPixel(value, analysis.Options.ZDisplayLimit,
                    warning, lowConfidenceLastRow && row == rowCount - 1);
            }
        }

        var bitmap = BitmapSource.Create(
            width,
            rowCount,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            width * sizeof(int));
        bitmap.Freeze();
        return bitmap;
    }

    private static Geometry? BuildCentroidTrajectory(
        FixedRoiTemporalAnalysis analysis,
        int currentFrameIndex,
        double canvasSize,
        double paddingPixels,
        out bool hasCentroid,
        out double centroidLeft,
        out double centroidTop)
    {
        hasCentroid = false;
        centroidLeft = 0.0;
        centroidTop = 0.0;
        // Warning frames are skipped by the baseline estimator. The last usable
        // baseline frame can therefore occur well after the nominal frame count.
        if (currentFrameIndex <= analysis.BaselineEndSeriesIndex) return null;
        var center = new Point(canvasSize / 2.0, canvasSize / 2.0);
        var radius = (canvasSize / 2.0) - paddingPixels;
        var geometry = new StreamGeometry();
        var hasFigure = false;
        var previousSign = FixedRoiActivitySign.None;
        using (var context = geometry.Open())
        {
            for (var index = analysis.BaselineEndSeriesIndex + 1; index <= currentFrameIndex; index++)
            {
                var metrics = analysis.Frames[index].Propagation;
                if (!metrics.HasValue)
                {
                    hasFigure = false;
                    previousSign = FixedRoiActivitySign.None;
                    continue;
                }

                var point = CreatePoint(
                    center,
                    metrics.CentroidRadiusFraction * radius,
                    metrics.CentroidAngleRadians);
                if (!hasFigure || previousSign != metrics.DominantSign ||
                    !CanConnectFrames(analysis.Frames[index - 1], analysis.Frames[index]))
                {
                    context.BeginFigure(point, isFilled: false, isClosed: false);
                    hasFigure = true;
                }
                else
                {
                    context.LineTo(point, isStroked: true, isSmoothJoin: true);
                }

                previousSign = metrics.DominantSign;
            }
        }

        var current = analysis.Frames[currentFrameIndex].Propagation;
        if (current.HasValue)
        {
            var point = CreatePoint(center, current.CentroidRadiusFraction * radius, current.CentroidAngleRadians);
            hasCentroid = true;
            centroidLeft = point.X - 6.0;
            centroidTop = point.Y - 6.0;
        }

        return geometry.Bounds.IsEmpty ? null : Freeze(geometry);
    }

    private static string FormatMetricsSummary(
        FixedRoiGrid grid,
        FixedRoiTemporalAnalysis analysis,
        FixedRoiTemporalFrame frame,
        FixedRoiCell selectedCell,
        bool arrivalMode)
    {
        var selectedIndex = analysis.GetCellIndex(selectedCell.Id);
        var selectedZ = frame.ZScores[selectedIndex];
        var metrics = frame.Propagation;
        var modeText = arrivalMode ? "到达时间图" : "动态 z 图";
        var selectedText = double.IsFinite(selectedZ) ? $"{selectedZ:+0.00;-0.00;0.00}" : "无值";
        var confidence = selectedCell.IsCenter ? " · 中心低置信度" : string.Empty;
        if (frame.MeasurementFlag is not null)
        {
            var reason = ContactImagingPolicy.Describe(frame.MeasurementFlag);
            if (ContactImagingPolicy.IsGap(frame.MeasurementFlag))
                return $"{reason} · 本帧缺测 · 未更新基线、到达及峰值";
            var reading = HasReading(frame, selectedIndex)
                ? $"原始值 {FormatValue(frame.RawMeanConductivity[selectedIndex])}" : "分区无有效读数";
            return $"{reason} · {selectedCell.Id} {reading} · 仅供观察，不计入基线、到达及峰值";
        }
        if (!metrics.HasValue)
        {
            return $"{modeText} · 基线 {analysis.BaselineFrameCount}/10 帧 · {selectedCell.Id} z={selectedText} · 尚无连续 3 帧 |z|≥3 活动{confidence}";
        }

        var sign = metrics.DominantSign == FixedRoiActivitySign.Positive ? "+" : "−";
        var angleDegrees = metrics.CentroidAngleRadians * 180.0 / Math.PI;
        var earliest = analysis.Cells
            .Where(cell => cell.ArrivalSecondsAfterBaseline is not null)
            .MinBy(cell => cell.ArrivalSecondsAfterBaseline);
        var earliestText = earliest is null
            ? "未到达"
            : $"最早 {earliest.CellId}@{earliest.ArrivalSecondsAfterBaseline:0.###}s";
        return $"{modeText} · {selectedCell.Id} z={selectedText} · 主导{sign} · 活跃 {metrics.ActiveCellCount}/{grid.Cells.Count} · 重心 r/R={metrics.CentroidRadiusFraction:0.00}, θ={angleDegrees:0.#}° · 径向扩散={metrics.RadialSpreadFraction:0.00} · {earliestText}{confidence}";
    }

    private static string FormatCellTooltip(
        FixedRoiCell cell,
        FixedRoiTemporalFrame frame,
        FixedRoiTemporalCellSummary summary,
        int index,
        string flagText)
    {
        if (ContactImagingPolicy.IsGap(frame.MeasurementFlag))
            return $"{cell.Id} · 本帧缺测 · {flagText}";
        if (!HasReading(frame, index))
            return $"{cell.Id} · 分区无有效读数" + (flagText.Length == 0 ? "" : $" · {flagText}");
        var raw = FormatValue(frame.RawMeanConductivity[index]);
        if (frame.MeasurementFlag is not null)
            return $"{cell.Id} · 原始值 {raw} · {flagText} · 仅供观察";
        var delta = FormatSigned(frame.BaselineDelta[index]);
        var z = FormatSigned(frame.ZScores[index]);
        var arrival = summary.ArrivalSecondsAfterBaseline is { } seconds
            ? $"{seconds:0.###}s"
            : "未到达";
        var confidence = cell.IsCenter ? " · 中心低置信度" : string.Empty;
        return $"{cell.Id} · 重构值={raw} · Δ={delta} · z={z} · 到达={arrival}{confidence}";
    }

    private static bool CanConnectFrames(FixedRoiTemporalFrame left, FixedRoiTemporalFrame right) =>
        right.FrameIndex == left.FrameIndex + 1 && left.ReferenceEpoch == right.ReferenceEpoch &&
        left.ReferenceLockKind == right.ReferenceLockKind;

    private static Geometry BuildCurveGeometry(Func<FixedRoiTemporalFrame, double> valueAt,
        IReadOnlyList<FixedRoiTemporalFrame> frames, double zLimit)
    {
        var geometry = new StreamGeometry();
        var hasFigure = false;
        using (var context = geometry.Open())
        {
            for (var index = 0; index < frames.Count; index++)
            {
                var value = valueAt(frames[index]);
                if (!double.IsFinite(value))
                {
                    hasFigure = false;
                    continue;
                }

                var x = frames.Count <= 1 ? 0.0 : index * CurveCanvasWidth / (frames.Count - 1.0);
                var clamped = Math.Clamp(value, -zLimit, zLimit);
                var y = (zLimit - clamped) * CurveCanvasHeight / (2.0 * zLimit);
                var point = new Point(x, y);
                if (!hasFigure || !CanConnectFrames(frames[index - 1], frames[index]))
                {
                    var isolated = index + 1 == frames.Count || !CanConnectFrames(frames[index], frames[index + 1])
                        || !double.IsFinite(valueAt(frames[index + 1]));
                    RoiVisualizationEngine.BeginRoiSegment(context, point, isolated);
                    hasFigure = true;
                }
                else
                {
                    context.LineTo(point, isStroked: true, isSmoothJoin: true);
                }
            }
        }

        return Freeze(geometry);
    }

    private static (string Start, string Middle, string End) FormatTimeAxis(
        IReadOnlyList<FixedRoiTemporalFrame> frames)
    {
        if (frames.Count == 0)
        {
            return (string.Empty, string.Empty, string.Empty);
        }

        return (
            frames[0].CapturedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            frames[frames.Count / 2].CapturedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            frames[^1].CapturedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture));
    }

    private static Color ColorForZ(double value, double zLimit)
    {
        if (!double.IsFinite(value))
        {
            return MissingColor;
        }

        var normalized = Math.Clamp(value / zLimit, -1.0, 1.0);
        return normalized < 0.0
            ? Interpolate(NeutralColor, NegativeColor, -normalized)
            : Interpolate(NeutralColor, PositiveColor, normalized);
    }

    private static Color Interpolate(Color start, Color end, double amount)
    {
        var t = Math.Clamp(double.IsFinite(amount) ? amount : 0.0, 0.0, 1.0);
        return Color.FromRgb(Blend(start.R, end.R, t), Blend(start.G, end.G, t), Blend(start.B, end.B, t));
    }

    private static byte Blend(byte start, byte end, double amount) =>
        (byte)Math.Round(start + ((end - start) * amount));

    private static Point CreatePoint(Point center, double radius, double angleRadians)
    {
        return new Point(
            center.X - (radius * Math.Sin(angleRadians)),
            center.Y - (radius * Math.Cos(angleRadians)));
    }

    private static double CellCenterAngle(FixedRoiCell cell)
    {
        return cell.IsCenter
            ? 0.0
            : NormalizeAngle((cell.StartAngleRadians + cell.EndAngleRadians) / 2.0);
    }

    private static double NormalizeAngle(double angleRadians)
    {
        var normalized = angleRadians % (2.0 * Math.PI);
        return normalized < 0.0 ? normalized + (2.0 * Math.PI) : normalized;
    }

    private static SolidColorBrush CreateBrush(Color color)
    {
        var key = ((uint)color.A << 24)
            | ((uint)color.R << 16)
            | ((uint)color.G << 8)
            | color.B;
        return BrushCache.GetOrAdd(key, _ =>
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        });
    }

    internal static IReadOnlyList<Geometry> GetMapCellGeometries(
        FixedRoiGrid grid,
        double canvasSize,
        double paddingPixels)
    {
        lock (MapGeometryCacheGate)
        {
            var key = new MapGeometryCacheKey(
                grid.ResolutionProfile.Id,
                grid.Cells.Count,
                canvasSize,
                paddingPixels);
            if (MapGeometryCache.TryGetValue(key, out var cached))
            {
                MapGeometryCacheLru.Remove(key);
                MapGeometryCacheLru.AddLast(key);
                return cached;
            }

            var geometries = grid.Cells
                .Select(cell => CreateCellGeometry(cell, canvasSize, paddingPixels))
                .ToArray();
            if (MapGeometryCache.Count >= MapGeometryCacheCapacity)
            {
                var oldestKey = MapGeometryCacheLru.First!.Value;
                MapGeometryCacheLru.RemoveFirst();
                MapGeometryCache.Remove(oldestKey);
            }

            MapGeometryCache[key] = geometries;
            MapGeometryCacheLru.AddLast(key);
            return geometries;
        }
    }

    private static DoubleCollection CreateDash(params double[] values)
    {
        var collection = new DoubleCollection(values);
        collection.Freeze();
        return collection;
    }

    private static T Freeze<T>(T freezable)
        where T : Freezable
    {
        if (freezable.CanFreeze)
        {
            freezable.Freeze();
        }

        return freezable;
    }

    // Bgra32 stores the interpolated sRGB bytes directly. Avoid converting every
    // pixel to WPF's linear scRGB channels and then discarding those channels.
    private static int HeatmapPixel(double value, double zLimit, bool warning, bool fade)
    {
        var target = warning ? ObservationColor : !double.IsFinite(value) ? MissingColor
            : value < 0 ? NegativeColor : PositiveColor;
        var t = warning || !double.IsFinite(value) ? 1.0 : Math.Min(1.0, Math.Abs(value / zLimit));
        var red = Blend(NeutralColor.R, target.R, t);
        var green = Blend(NeutralColor.G, target.G, t);
        var blue = Blend(NeutralColor.B, target.B, t);
        if (fade)
        {
            red = Blend(red, MissingColor.R, 0.45);
            green = Blend(green, MissingColor.G, 0.45);
            blue = Blend(blue, MissingColor.B, 0.45);
        }

        return unchecked((int)(0xFF000000u | ((uint)red << 16) | ((uint)green << 8) | blue));
    }

    private static string FormatValue(double value)
    {
        return double.IsFinite(value) ? value.ToString("G5", CultureInfo.InvariantCulture) : "NaN";
    }

    private static string FormatSigned(double value)
    {
        return double.IsFinite(value)
            ? value.ToString("+0.###;-0.###;0", CultureInfo.InvariantCulture)
            : "NaN";
    }

    private sealed record NamedSeries(string Label, Func<FixedRoiTemporalFrame, double> ValueAt, SeriesKind Kind);

    private sealed record MapGeometryCacheKey(
        string ProfileId,
        int CellCount,
        double CanvasSize,
        double PaddingPixels);

    private enum SeriesKind
    {
        Selected,
        Neighbor,
        Mean
    }
}
