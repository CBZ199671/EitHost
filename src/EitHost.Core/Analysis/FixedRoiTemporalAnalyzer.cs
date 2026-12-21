using System.Runtime.InteropServices;

namespace EitHost.Core.Analysis;

public sealed record FixedRoiTemporalOptions(
    int BaselineFrameCount = 10,
    double ZDisplayLimit = 5.0,
    double ArrivalZThreshold = 3.0,
    int ArrivalConsecutiveFrames = 3,
    double CenterConfidence = 0.35)
{
    public FixedRoiTemporalOptions Normalize()
    {
        return this with
        {
            BaselineFrameCount = Math.Clamp(BaselineFrameCount, 1, 1000),
            ZDisplayLimit = ClampFinite(ZDisplayLimit, 0.5, 100.0, 5.0),
            ArrivalZThreshold = ClampFinite(ArrivalZThreshold, 0.5, 100.0, 3.0),
            ArrivalConsecutiveFrames = Math.Clamp(ArrivalConsecutiveFrames, 1, 100),
            CenterConfidence = ClampFinite(CenterConfidence, 0.05, 1.0, 0.35)
        };
    }

    private static double ClampFinite(double value, double minimum, double maximum, double fallback)
    {
        return double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;
    }
}

public sealed record FixedRoiTemporalSample(
    int FrameIndex,
    int BlockNumber,
    DateTimeOffset CapturedAt,
    double QualityWeight,
    IReadOnlyList<double> MeanConductivity,
    IReadOnlyList<double> AreaWeights,
    IReadOnlyList<int> SelectedMeshCellCounts,
    int? ReferenceEpoch = null,
    string ReferenceLockKind = "legacy_unknown",
    string? MeasurementFlag = null)
{
    // A later selection can ask for the local range of any grid region.
    // Older samples may only have retained the means.
    public IReadOnlyList<double>? MinConductivity { get; init; }
    public IReadOnlyList<double>? MaxConductivity { get; init; }
    // The same numeric value can also be produced by a real inversion.
    public bool TrustedNeutral { get; init; }

    public static FixedRoiTemporalSample FromMeasurements(
        int frameIndex,
        int blockNumber,
        DateTimeOffset capturedAt,
        double qualityWeight,
        IReadOnlyList<RoiConductivityMeasurement> measurements,
        int? referenceEpoch = null,
        string referenceLockKind = "legacy_unknown",
        string? measurementFlag = null)
    {
        ArgumentNullException.ThrowIfNull(measurements);
        var means = new double[measurements.Count];
        var weights = new double[means.Length];
        var counts = new int[means.Length];
        var minima = new double[means.Length];
        var maxima = new double[means.Length];
        for (var i = 0; i < means.Length; i++)
        {
            var measurement = measurements[i];
            means[i] = measurement.MeanConductivity;
            weights[i] = measurement.AreaWeight;
            counts[i] = measurement.SelectedCellCount;
            minima[i] = measurement.MinConductivity;
            maxima[i] = measurement.MaxConductivity;
        }
        return new FixedRoiTemporalSample(
            frameIndex,
            blockNumber,
            capturedAt,
            double.IsFinite(qualityWeight) ? qualityWeight : 0.0,
            means,
            weights,
            counts,
            referenceEpoch,
            referenceLockKind,
            measurementFlag)
        {
            MinConductivity = minima,
            MaxConductivity = maxima
        };
    }
}

public enum FixedRoiActivitySign
{
    None,
    Positive,
    Negative
}

public sealed record FixedRoiPropagationMetrics(
    int ActiveCellCount,
    FixedRoiActivitySign DominantSign,
    double CentroidRadiusFraction,
    double CentroidAngleRadians,
    double RadialSpreadFraction,
    double TotalActivityWeight)
{
    public bool HasValue => DominantSign != FixedRoiActivitySign.None
        && double.IsFinite(CentroidRadiusFraction)
        && double.IsFinite(CentroidAngleRadians);

    public static FixedRoiPropagationMetrics Empty { get; } = new(
        0,
        FixedRoiActivitySign.None,
        double.NaN,
        double.NaN,
        double.NaN,
        0.0);
}

public sealed record FixedRoiTemporalFrame(
    int FrameIndex,
    int BlockNumber,
    DateTimeOffset CapturedAt,
    double QualityWeight,
    IReadOnlyList<double> RawMeanConductivity,
    IReadOnlyList<double> BaselineDelta,
    IReadOnlyList<double> ZScores,
    IReadOnlyList<double> AreaWeights,
    IReadOnlyList<int> SelectedMeshCellCounts,
    IReadOnlyList<double> RingMeanZScores,
    double GlobalMeanZScore,
    FixedRoiPropagationMetrics Propagation,
    int? ReferenceEpoch = null,
    string ReferenceLockKind = "legacy_unknown",
    string? MeasurementFlag = null);

public sealed record FixedRoiTemporalCellSummary(
    string CellId,
    double BaselineMedian,
    double RobustScale,
    int? ArrivalSeriesIndex,
    int? ArrivalFrameIndex,
    DateTimeOffset? ArrivalAt,
    double? ArrivalSecondsAfterBaseline,
    double PeakAbsoluteZ,
    double Confidence);

public sealed record FixedRoiExportFrame(
    FixedRoiTemporalSample Sample,
    int Position,
    bool EpochBoundary,
    IReadOnlyList<FixedRoiTemporalCellSummary> Cells);

public sealed class FixedRoiTemporalAnalysis
{
    private readonly IReadOnlyDictionary<string, int> indexByCellId;

    internal FixedRoiTemporalAnalysis(
        FixedRoiTemporalOptions options,
        int baselineFrameCount,
        int baselineEndSeriesIndex,
        DateTimeOffset? baselineEndedAt,
        IReadOnlyList<FixedRoiTemporalFrame> frames,
        IReadOnlyList<FixedRoiTemporalCellSummary> cells)
    {
        Options = options;
        BaselineFrameCount = baselineFrameCount;
        BaselineEndSeriesIndex = baselineEndSeriesIndex;
        BaselineEndedAt = baselineEndedAt;
        Frames = frames;
        Cells = cells;
        indexByCellId = cells
            .Select((cell, index) => (cell.CellId, index))
            .ToDictionary(item => item.CellId, item => item.index, StringComparer.Ordinal);
    }

    public FixedRoiTemporalOptions Options { get; }

    public int BaselineFrameCount { get; }

    public int BaselineEndSeriesIndex { get; }

    public DateTimeOffset? BaselineEndedAt { get; }

    public IReadOnlyList<FixedRoiTemporalFrame> Frames { get; }

    public IReadOnlyList<FixedRoiTemporalCellSummary> Cells { get; }

    public int GetCellIndex(string cellId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cellId);
        return indexByCellId.TryGetValue(cellId, out var index)
            ? index
            : throw new ArgumentOutOfRangeException(nameof(cellId), cellId, "固定 ROI 单元不存在。");
    }
}

public static class FixedRoiTemporalAnalyzer
{
    private const double MinimumRobustScale = 1.0e-9;
    private const double MadConsistencyScale = 1.4826;

    /// <summary>
    /// One previous display window, owned by a single live visualization worker.
    /// Derived per-frame measurements may be shared. Event state is never shared.
    /// </summary>
    public sealed class RollingWindow
    {
        private FixedRoiGrid? lastGrid;
        private FixedRoiTemporalAnalysis? previous;

        public FixedRoiTemporalAnalysis Analyze(
            FixedRoiGrid grid,
            IReadOnlyList<FixedRoiTemporalSample> samples,
            FixedRoiTemporalOptions? options = null)
        {
            var result = AnalyzeCore(grid, samples, options,
                ReferenceEquals(grid, lastGrid) ? previous : null, snapshotInputs: true);
            lastGrid = grid;
            previous = result;
            return result;
        }
    }

    public static FixedRoiTemporalAnalysis Analyze(
        FixedRoiGrid grid,
        IReadOnlyList<FixedRoiTemporalSample> samples,
        FixedRoiTemporalOptions? options = null) =>
        AnalyzeCore(grid, samples, options, previous: null, snapshotInputs: false);

    private static FixedRoiTemporalAnalysis AnalyzeCore(
        FixedRoiGrid grid,
        IReadOnlyList<FixedRoiTemporalSample> samples,
        FixedRoiTemporalOptions? options,
        FixedRoiTemporalAnalysis? previous,
        bool snapshotInputs)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(samples);
        var normalizedOptions = (options ?? new FixedRoiTemporalOptions()).Normalize();
        ValidateSamples(grid, samples);
        if (samples.Count == 0)
        {
            return new FixedRoiTemporalAnalysis(
                normalizedOptions,
                0,
                -1,
                null,
                [],
                grid.Cells.Select(cell => new FixedRoiTemporalCellSummary(
                    cell.Id,
                    double.NaN,
                    MinimumRobustScale,
                    null,
                    null,
                    null,
                    null,
                    double.NaN,
                    ConfidenceFor(cell, normalizedOptions))).ToArray());
        }

        var baselineSampleIndexes = samples
            .Select((sample, index) => (sample, index))
            .Where(item => IsBaselineCandidate(item.sample))
            .Take(normalizedOptions.BaselineFrameCount)
            .Select(item => item.index)
            .ToArray();
        var baselineFrameCount = baselineSampleIndexes.Length;
        var baselineEndSeriesIndex = baselineFrameCount == 0 ? -1 : baselineSampleIndexes[^1];
        var baselineEndedAt = baselineEndSeriesIndex >= 0
            ? samples[baselineEndSeriesIndex].CapturedAt
            : (DateTimeOffset?)null;
        var medians = new double[grid.Cells.Count];
        var robustScales = new double[grid.Cells.Count];
        // Reuse one scratch buffer for the finite readings, absolute deviations
        // and positive cell scales. Sorting must never mutate the source samples.
        var scratch = new double[Math.Max(grid.Cells.Count, baselineFrameCount)];
        for (var cellIndex = 0; cellIndex < grid.Cells.Count; cellIndex++)
        {
            var count = 0;
            foreach (var index in baselineSampleIndexes)
            {
                var value = samples[index].MeanConductivity[cellIndex];
                if (double.IsFinite(value)) scratch[count++] = value;
            }
            var median = medians[cellIndex] = MedianInPlace(scratch.AsSpan(0, count));
            var deviations = 0;
            for (var j = 0; j < count; j++)
            {
                var deviation = Math.Abs(scratch[j] - median);
                if (double.IsFinite(deviation)) scratch[deviations++] = deviation;
            }
            robustScales[cellIndex] = MadConsistencyScale * MedianInPlace(scratch.AsSpan(0, deviations));
        }

        var positiveCount = 0;
        foreach (var scale in robustScales)
            if (double.IsFinite(scale) && scale > MinimumRobustScale) scratch[positiveCount++] = scale;
        var globalScaleFloor = positiveCount == 0
            ? MinimumRobustScale
            : Math.Max(MinimumRobustScale, MedianInPlace(scratch.AsSpan(0, positiveCount)));
        for (var i = 0; i < robustScales.Length; i++)
        {
            var scale = robustScales[i];
            robustScales[i] = double.IsFinite(scale) ? Math.Max(globalScaleFloor, scale) : globalScaleFloor;
        }

        // Geometry stays fixed across all samples. Accumulate ring and whole-grid
        // means in grid order to preserve the weight and rounding conventions.
        var geometry = new CellGeometry[grid.Cells.Count];
        var events = new CellEvents[geometry.Length];
        for (int i = 0; i < geometry.Length; i++)
        {
            var cell = grid.Cells[i];
            var radius = (cell.InnerRadiusFraction + cell.OuterRadiusFraction) / 2.0;
            var angle = CellCenterAngle(cell);
            geometry[i] = new CellGeometry(cell.RingNumber - 1, ConfidenceFor(cell, normalizedOptions),
                radius, -Math.Sin(angle) * radius, -Math.Cos(angle) * radius);
            events[i] = new CellEvents();
        }

        var prior = previous is not null && previous.Options == normalizedOptions &&
            SameBaseline(previous.Cells, medians, robustScales) ? previous.Frames : null;
        var cursor = 0;
        var ringWeights = new double[grid.RingCount];
        var frames = new FixedRoiTemporalFrame[samples.Count];
        for (int position = 0; position < samples.Count; position++)
        {
            var sample = samples[position];
            if (prior is not null)
            {
                while (cursor < prior.Count && prior[cursor].FrameIndex < sample.FrameIndex) cursor++;
                if (cursor < prior.Count && Matches(prior[cursor], sample))
                {
                    var reused = frames[position] = prior[cursor++];
                    // Window positions, breaks and the time since baseline can all change
                    // when older samples leave the display window.
                    if (position > baselineEndSeriesIndex)
                        for (var i = 0; i < events.Length; i++)
                            events[i].Observe(position, sample, reused.ZScores[i], normalizedOptions);
                    continue;
                }
            }

            var deltas = new double[geometry.Length];
            var zScores = new double[geometry.Length];
            var ringMeans = new double[grid.RingCount];
            Array.Clear(ringWeights);
            double globalWeightedSum = 0, globalWeight = 0;
            for (var i = 0; i < geometry.Length; i++)
            {
                var raw = sample.MeanConductivity[i];
                var delta = sample.MeasurementFlag is null && double.IsFinite(raw) && double.IsFinite(medians[i])
                    ? raw - medians[i] : double.NaN;
                var z = delta / robustScales[i];
                deltas[i] = delta;
                zScores[i] = z;
                if (position > baselineEndSeriesIndex)
                    events[i].Observe(position, sample, z, normalizedOptions);

                var weight = sample.AreaWeights[i];
                if (!double.IsFinite(z) || !double.IsFinite(weight) || weight <= 0) continue;
                var weighted = z * weight;
                var ring = geometry[i].Ring;
                ringMeans[ring] += weighted;
                ringWeights[ring] += weight;
                globalWeightedSum += weighted;
                globalWeight += weight;
            }

            for (int ring = 0; ring < ringMeans.Length; ring++)
                ringMeans[ring] = ringWeights[ring] > 0 ? ringMeans[ring] / ringWeights[ring] : double.NaN;
            frames[position] = new FixedRoiTemporalFrame(
                sample.FrameIndex, sample.BlockNumber, sample.CapturedAt, sample.QualityWeight,
                snapshotInputs ? sample.MeanConductivity.ToArray() : sample.MeanConductivity,
                deltas, zScores,
                snapshotInputs ? sample.AreaWeights.ToArray() : sample.AreaWeights,
                snapshotInputs ? sample.SelectedMeshCellCounts.ToArray() : sample.SelectedMeshCellCounts,
                ringMeans, globalWeight > 0 ? globalWeightedSum / globalWeight : double.NaN,
                CalculatePropagation(geometry, zScores, sample.AreaWeights, normalizedOptions),
                sample.ReferenceEpoch, sample.ReferenceLockKind, sample.MeasurementFlag);
        }

        var summaries = new FixedRoiTemporalCellSummary[geometry.Length];
        for (var i = 0; i < summaries.Length; i++)
            summaries[i] = events[i].Summary(
                grid.Cells[i], medians[i], robustScales[i], baselineEndedAt, normalizedOptions);
        return new FixedRoiTemporalAnalysis(normalizedOptions, baselineFrameCount, baselineEndSeriesIndex,
            baselineEndedAt, frames, summaries);
    }

    private static bool SameBaseline(
        IReadOnlyList<FixedRoiTemporalCellSummary> cells, double[] medians, double[] scales)
    {
        if (cells.Count != medians.Length) return false;
        for (var i = 0; i < cells.Count; i++)
        {
            if (!SameBits(cells[i].BaselineMedian, medians[i]) || !SameBits(cells[i].RobustScale, scales[i]))
                return false;
        }
        return true;
    }

    // Samples expose IReadOnlyList but may be backed by mutable arrays. Compare
    // against our own copy so replacing a value in place invalidates just that frame.
    private static bool Matches(FixedRoiTemporalFrame frame, FixedRoiTemporalSample sample) =>
        frame.FrameIndex == sample.FrameIndex && frame.BlockNumber == sample.BlockNumber &&
        frame.CapturedAt.EqualsExact(sample.CapturedAt) && SameBits(frame.QualityWeight, sample.QualityWeight) &&
        frame.ReferenceEpoch == sample.ReferenceEpoch && frame.ReferenceLockKind == sample.ReferenceLockKind &&
        frame.MeasurementFlag == sample.MeasurementFlag &&
        SameArray(frame.RawMeanConductivity, sample.MeanConductivity) &&
        SameArray(frame.AreaWeights, sample.AreaWeights) &&
        SameArray(frame.SelectedMeshCellCounts, sample.SelectedMeshCellCounts);

    private static bool SameBits(double left, double right) =>
        BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits(right);

    private static bool SameArray<T>(IReadOnlyList<T> left, IReadOnlyList<T> right) where T : unmanaged =>
        left is T[] a && right is T[] b &&
        MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

    public static bool IsBaselineCandidate(FixedRoiTemporalSample sample) =>
        sample.MeasurementFlag is null && sample.MeanConductivity.Any(double.IsFinite);

    private sealed class CellEvents
    {
        private int runLength;
        private int? previousFrame;
        private int? arrivalPosition;
        private int startFrame;
        private DateTimeOffset startTime;
        private double peak = double.NaN;

        internal void Observe(int position, FixedRoiTemporalSample sample, double z, FixedRoiTemporalOptions options)
        {
            var magnitude = Math.Abs(z);
            if (double.IsFinite(magnitude) && (!double.IsFinite(peak) || magnitude > peak)) peak = magnitude;
            if (arrivalPosition.HasValue) return;
            if (previousFrame != sample.FrameIndex - 1) runLength = 0;
            previousFrame = sample.FrameIndex;
            if (!double.IsFinite(magnitude) || magnitude < options.ArrivalZThreshold)
            {
                runLength = 0;
                return;
            }

            if (runLength++ == 0)
            {
                startFrame = sample.FrameIndex;
                startTime = sample.CapturedAt;
            }
            if (runLength >= options.ArrivalConsecutiveFrames) arrivalPosition = position - runLength + 1;
        }

        internal FixedRoiTemporalCellSummary Summary(
            FixedRoiCell cell, double median, double scale, DateTimeOffset? baselineEnd, FixedRoiTemporalOptions options) =>
            new(cell.Id, median, scale, arrivalPosition,
                arrivalPosition.HasValue ? startFrame : null,
                arrivalPosition.HasValue ? startTime : null,
                arrivalPosition.HasValue && baselineEnd.HasValue
                    ? Math.Max(0, (startTime - baselineEnd.Value).TotalSeconds) : null,
                peak, ConfidenceFor(cell, options));
    }

    // The CSV repeats final arrival and peak information on every row. Compute it in
    // one scan, then read the immutable snapshot again without retaining all frames.
    public static IEnumerable<FixedRoiExportFrame> ForExport(
        FixedRoiGrid grid,
        Func<IEnumerable<FixedRoiTemporalSample>> read,
        FixedRoiTemporalOptions? options = null)
    {
        var settings = (options ?? new FixedRoiTemporalOptions()).Normalize();
        var epochs = new List<(int Count, FixedRoiTemporalCellSummary[] Cells)>();
        var first = new List<FixedRoiTemporalSample>(settings.BaselineFrameCount);
        FixedRoiTemporalSample? previous = null;
        FixedRoiTemporalAnalysis? baseline = null;
        var events = new CellEvents[grid.Cells.Count];
        var count = 0;

        void CompleteEpoch()
        {
            if (count == 0) return;
            baseline ??= Analyze(grid, first, settings);
            var cells = new FixedRoiTemporalCellSummary[grid.Cells.Count];
            for (var i = 0; i < cells.Length; i++)
            {
                var cell = baseline.Cells[i];
                cells[i] = events[i]?.Summary(grid.Cells[i], cell.BaselineMedian, cell.RobustScale,
                    baseline.BaselineEndedAt, settings) ?? cell;
            }

            epochs.Add((count, cells));
            first.Clear();
            Array.Clear(events);
            count = 0;
            baseline = null;
        }

        foreach (var sample in read())
        {
            if (previous is not null && (previous.ReferenceEpoch != sample.ReferenceEpoch ||
                !string.Equals(previous.ReferenceLockKind, sample.ReferenceLockKind, StringComparison.Ordinal)))
                CompleteEpoch();
            previous = sample;

            if (first.Count < settings.BaselineFrameCount)
            {
                if (IsBaselineCandidate(sample)) first.Add(sample);
            }
            else
            {
                baseline ??= Analyze(grid, first, settings);
                for (var i = 0; i < events.Length; i++)
                {
                    var cell = baseline.Cells[i];
                    var z = sample.MeasurementFlag is null
                        ? (sample.MeanConductivity[i] - cell.BaselineMedian) / cell.RobustScale : double.NaN;
                    (events[i] ??= new CellEvents()).Observe(count, sample, z, settings);
                }
            }

            count++;
        }
        CompleteEpoch();

        using var iterator = read().GetEnumerator();
        for (var epoch = 0; epoch < epochs.Count; epoch++)
        {
            var (length, cells) = epochs[epoch];
            for (var index = 0; index < length; index++)
            {
                if (!iterator.MoveNext()) throw new InvalidOperationException("ROI 快照缺少帧。");
                yield return new FixedRoiExportFrame(iterator.Current, index, epoch > 0 && index == 0, cells);
            }
        }
        if (iterator.MoveNext()) throw new InvalidOperationException("ROI 快照帧数已改变。");
    }

    private static FixedRoiPropagationMetrics CalculatePropagation(
        CellGeometry[] geometry,
        double[] zScores,
        IReadOnlyList<double> areaWeights,
        FixedRoiTemporalOptions options)
    {
        var positiveWeight = 0.0;
        var negativeWeight = 0.0;
        var activeCellCount = 0;
        for (var index = 0; index < geometry.Length; index++)
        {
            var z = zScores[index];
            var area = areaWeights[index];
            if (!double.IsFinite(z) || !double.IsFinite(area) || area <= 0.0 || Math.Abs(z) < options.ArrivalZThreshold)
            {
                continue;
            }

            activeCellCount++;
            var weight = Math.Abs(z) * area * geometry[index].Confidence;
            if (z > 0.0)
            {
                positiveWeight += weight;
            }
            else
            {
                negativeWeight += weight;
            }
        }

        var sign = positiveWeight <= 0.0 && negativeWeight <= 0.0
            ? FixedRoiActivitySign.None
            : positiveWeight >= negativeWeight
                ? FixedRoiActivitySign.Positive
                : FixedRoiActivitySign.Negative;
        if (sign == FixedRoiActivitySign.None)
        {
            return FixedRoiPropagationMetrics.Empty;
        }

        var totalWeight = 0.0;
        var xWeighted = 0.0;
        var yWeighted = 0.0;
        var radiusWeighted = 0.0;
        for (var index = 0; index < geometry.Length; index++)
        {
            var z = zScores[index];
            var area = areaWeights[index];
            if (!double.IsFinite(z)
                || !double.IsFinite(area)
                || area <= 0.0
                || Math.Abs(z) < options.ArrivalZThreshold
                || sign == FixedRoiActivitySign.Positive && z <= 0.0
                || sign == FixedRoiActivitySign.Negative && z >= 0.0)
            {
                continue;
            }

            ref readonly var cell = ref geometry[index];
            var radius = cell.Radius;
            var weight = Math.Abs(z) * area * cell.Confidence;
            totalWeight += weight;
            xWeighted += cell.X * weight;
            yWeighted += cell.Y * weight;
            radiusWeighted += radius * weight;
        }

        if (totalWeight <= 0.0)
        {
            return FixedRoiPropagationMetrics.Empty;
        }

        var centroidX = xWeighted / totalWeight;
        var centroidY = yWeighted / totalWeight;
        var centroidRadius = Math.Min(1.0, Math.Sqrt((centroidX * centroidX) + (centroidY * centroidY)));
        var centroidAngle = FixedRoiCoordinates.NormalizeAngle(Math.Atan2(-centroidX, -centroidY));
        var radialMean = radiusWeighted / totalWeight;
        var spreadWeighted = 0.0;
        for (var index = 0; index < geometry.Length; index++)
        {
            var z = zScores[index];
            var area = areaWeights[index];
            if (!double.IsFinite(z)
                || !double.IsFinite(area)
                || area <= 0.0
                || Math.Abs(z) < options.ArrivalZThreshold
                || sign == FixedRoiActivitySign.Positive && z <= 0.0
                || sign == FixedRoiActivitySign.Negative && z >= 0.0)
            {
                continue;
            }

            ref readonly var cell = ref geometry[index];
            var radius = cell.Radius;
            var weight = Math.Abs(z) * area * cell.Confidence;
            spreadWeighted += (radius - radialMean) * (radius - radialMean) * weight;
        }

        return new FixedRoiPropagationMetrics(
            activeCellCount,
            sign,
            centroidRadius,
            centroidAngle,
            Math.Sqrt(spreadWeighted / totalWeight),
            totalWeight);
    }

    private static double CellCenterAngle(FixedRoiCell cell)
    {
        return cell.IsCenter
            ? 0.0
            : FixedRoiCoordinates.NormalizeAngle((cell.StartAngleRadians + cell.EndAngleRadians) / 2.0);
    }

    private static double ConfidenceFor(FixedRoiCell cell, FixedRoiTemporalOptions options)
    {
        return cell.IsCenter ? options.CenterConfidence : 1.0;
    }

    private static double MedianInPlace(Span<double> finite)
    {
        if (finite.IsEmpty) return double.NaN;
        finite.Sort();
        var middle = finite.Length / 2;
        return finite.Length % 2 == 0
            ? (finite[middle - 1] + finite[middle]) / 2.0
            : finite[middle];
    }

    private static void ValidateSamples(FixedRoiGrid grid, IReadOnlyList<FixedRoiTemporalSample> samples)
    {
        for (var index = 0; index < samples.Count; index++)
        {
            var sample = samples[index] ?? throw new InvalidOperationException($"固定 ROI 第 {index + 1} 帧为空。");
            if (sample.MeanConductivity.Count != grid.Cells.Count
                || sample.AreaWeights.Count != grid.Cells.Count
                || sample.SelectedMeshCellCounts.Count != grid.Cells.Count)
            {
                throw new InvalidOperationException($"固定 ROI 第 {index + 1} 帧必须包含 {grid.Cells.Count} 个单元值。");
            }
        }
    }

    private readonly record struct CellGeometry(int Ring, double Confidence, double Radius, double X, double Y);
}
