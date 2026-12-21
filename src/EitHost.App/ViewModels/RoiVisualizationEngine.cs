using System.Windows;
using System.Windows.Media;
using EitHost.App.ViewModels.Workspaces;
using EitHost.Core.Analysis;
using EitHost.Core.Diagnostics.ElectrodeContact;

namespace EitHost.App.ViewModels;

internal static class RoiVisualizationEngine
{
    private const double RoiCurveMarkerDiameter = 16.0;
    private const int RoiCurveMaxTooltipMarkers = 80;
    private const int RoiDespikingAnalysisWindow = 32;
    private const double RoiNoiseDisplayHalfRangeSigma = 6.0;
    private const string RoiModeCustom = "custom";
    private const string RoiModeFixedNominal = "fixed_nominal";
    private const string RoiShapeSquare = "square";
    private const string RoiShapeCircle = "circle";
    private const double RealtimePreviewCanvasWidth = VisualizationGeometry.DefaultPlotCanvasWidth;
    private const double RealtimePreviewCanvasHeight = 220.0;
    private const double RealtimePreviewCanvasPadding = 14.0;
    private const double RealtimeLowImageQualityThreshold = 0.65;
    private static readonly EcdCwrRealtimeRoiDespiker RealtimeRoiDespiker = new();
    private static readonly EcdCwrRealtimeRoiDespikingOptions RealtimeRoiDespikingOptions = new(
        LowConfidenceThreshold: RealtimeLowImageQualityThreshold);
    private static readonly EcdCwrRealtimeRoiTrendFilter RealtimeRoiTrendFilter = new();
    private static readonly EcdCwrRealtimeRoiTrendOptions RealtimeRoiTrendOptions = new(
        TrustedQualityThreshold: RealtimeLowImageQualityThreshold, PreserveNoiseBaseline: true);

    internal static int NoiseWarmupSampleCount => RealtimeRoiTrendOptions.NoiseWarmupSampleCount;
    internal static bool CanWarmUpNoiseModel(FixedRoiTemporalSample sample) =>
        sample.TrustedNeutral && sample.MeasurementFlag is null &&
        sample.QualityWeight >= RealtimeRoiTrendOptions.TrustedQualityThreshold;

    internal static RoiSelectionSnapshot CaptureSelection(VisualizationWorkspaceViewModel workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var state = workspace.CaptureRoiDefinition();
        var mode = NormalizeRoiMode(state.Mode);
        return mode == RoiModeFixedNominal
            ? new RoiSelectionSnapshot(
                state.Revision,
                mode,
                null,
                state.FixedCell,
                state.NominalResolutionDiameterFraction,
                state.CanvasSize)
            : new RoiSelectionSnapshot(
                state.Revision,
                mode,
                CreateCurrentRoiDefinition(state),
                null,
                null,
                state.CanvasSize);
    }

    internal static List<RoiCurvePoint> CreateFixedRoiCurveSeries(
        FixedRoiGrid grid,
        string setLabel,
        IReadOnlyList<FixedRoiTemporalSample> samples,
        RoiSelectionSnapshot roi,
        bool applyRealtimeFiltering = false)
    {
        ArgumentNullException.ThrowIfNull(grid);
        var fixedCell = roi.FixedCell ?? throw new InvalidOperationException("固定 ROI 单元缺失。");
        var cellIndex = GetFixedRoiCellIndex(grid, fixedCell.Id);
        var series = new List<RoiCurvePoint>(samples.Count);
        foreach (var sample in samples)
        {
            if (ContactImagingPolicy.IsGap(sample.MeasurementFlag))
            {
                if (series.Count != 0)
                    series.Add(MissingPoint(series[^1], sample.FrameIndex, sample.BlockNumber, sample.CapturedAt,
                        sample.MeasurementFlag!));
                continue;
            }
            var mean = sample.MeanConductivity[cellIndex];
            var measurement = new RoiConductivityMeasurement(
                mean,
                sample.SelectedMeshCellCounts[cellIndex],
                sample.AreaWeights[cellIndex],
                sample.MinConductivity?[cellIndex] ?? mean,
                sample.MaxConductivity?[cellIndex] ?? mean);
            var point = CreateRoiCurvePointFromMeasurement(
                setLabel,
                sample.FrameIndex,
                sample.BlockNumber,
                sample.CapturedAt,
                sample.QualityWeight,
                sample.ReferenceEpoch,
                sample.ReferenceLockKind,
                measurement,
                roi,
                sample.TrustedNeutral ? RoiValueSource.TrustedNeutral : RoiValueSource.InverseReconstruction);
            if (point is not null)
            {
                series.Add(point with { MeasurementFlag = sample.MeasurementFlag });
                if (applyRealtimeFiltering) ApplyRealtimeRoiFilteringUnsafe(series);
            }
        }

        return series;
    }

    internal static void MarkTrustedNeutralPoints(List<RoiCurvePoint> series, IReadOnlySet<int> blocks)
    {
        if (blocks.Count == 0) return;
        for (var i = 0; i < series.Count; i++)
            if (blocks.Contains(series[i].BlockNumber))
                series[i] = series[i] with { ValueSource = RoiValueSource.TrustedNeutral };
    }

    internal static IReadOnlyList<FixedRoiTemporalAnalysis> AnalyzeFixedRoiEpochSegments(
        FixedRoiGrid grid,
        IReadOnlyList<FixedRoiTemporalSample> samples)
    {
        ArgumentNullException.ThrowIfNull(grid);
        return SegmentFixedRoiSamplesByReferenceEpoch(samples)
            .Select(segment => FixedRoiTemporalAnalyzer.Analyze(grid, segment))
            .ToArray();
    }

    internal static FixedRoiTemporalAnalysis AnalyzeLatestFixedRoiEpoch(
        FixedRoiGrid grid,
        IReadOnlyList<FixedRoiTemporalSample> samples,
        FixedRoiTemporalAnalyzer.RollingWindow? window = null)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(samples);
        var start = Math.Max(0, samples.Count - 1);
        while (start > 0 && samples[start - 1].ReferenceEpoch == samples[start].ReferenceEpoch &&
            samples[start - 1].ReferenceLockKind == samples[start].ReferenceLockKind) start--;

        IReadOnlyList<FixedRoiTemporalSample> latest = start == 0 ? samples
            : samples is FixedRoiTemporalSample[] source
                ? new ArraySegment<FixedRoiTemporalSample>(source, start, source.Length - start)
                : samples.Skip(start).ToArray();
        return window is null ? FixedRoiTemporalAnalyzer.Analyze(grid, latest) : window.Analyze(grid, latest);
    }

    internal static IReadOnlyList<IReadOnlyList<FixedRoiTemporalSample>> SegmentFixedRoiSamplesByReferenceEpoch(
        IReadOnlyList<FixedRoiTemporalSample> samples)
    {
        var segments = new List<IReadOnlyList<FixedRoiTemporalSample>>();
        var current = new List<FixedRoiTemporalSample>();
        foreach (var sample in samples)
        {
            if (current.Count > 0
                && (current[^1].ReferenceEpoch != sample.ReferenceEpoch
                    || !string.Equals(
                        current[^1].ReferenceLockKind,
                        sample.ReferenceLockKind,
                        StringComparison.Ordinal)))
            {
                segments.Add(current.ToArray());
                current.Clear();
            }

            current.Add(sample);
        }

        if (current.Count > 0)
        {
            segments.Add(current.ToArray());
        }

        return segments;
    }

    private static RoiDefinition CreateCurrentRoiDefinition(VisualizationRoiDefinitionSnapshot state)
    {
        return new RoiDefinition(
            NormalizeRoiShape(state.Shape) == RoiShapeCircle ? RoiSelectionShape.Circle : RoiSelectionShape.Square,
            state.CenterX,
            state.CenterY,
            state.SizePixels / state.CanvasSize).Normalize();
    }

    internal static int GetFixedRoiCellIndex(FixedRoiGrid grid, string cellId)
    {
        for (var index = 0; index < grid.Cells.Count; index++)
        {
            if (string.Equals(grid.Cells[index].Id, cellId, StringComparison.Ordinal))
            {
                return index;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(cellId), cellId, "固定 ROI 单元不存在。");
    }

    internal static string NormalizeRoiMode(string? mode)
    {
        return string.Equals(mode?.Trim(), RoiModeFixedNominal, StringComparison.OrdinalIgnoreCase)
            ? RoiModeFixedNominal
            : RoiModeCustom;
    }

    internal static string NormalizeRoiShape(string? shape)
    {
        return string.Equals(shape?.Trim(), RoiShapeCircle, StringComparison.OrdinalIgnoreCase)
            ? RoiShapeCircle
            : RoiShapeSquare;
    }

    internal static RoiCurvePoint? CreateRoiCurvePoint(
        string setLabel,
        int frameIndex,
        int blockNumber,
        DateTimeOffset capturedAt,
        double qualityWeight,
        int? referenceEpoch,
        string referenceLockKind,
        IReadOnlyList<double> conductivity,
        double[,] nodeCoords,
        int[,] cellConnectivity,
        RoiSelectionSnapshot roi,
        string? parameterEntity = null)
    {
        var paddingFraction = VisualizationGeometry.ImagePaddingFraction;
        var measurement = roi.FixedCell is { } fixedCell
            ? RoiConductivityAnalyzer.Measure(
                fixedCell,
                nodeCoords,
                cellConnectivity,
                conductivity,
                paddingFraction,
                parameterEntity)
            : RoiConductivityAnalyzer.Measure(
                roi.CustomDefinition ?? throw new InvalidOperationException("自定义 ROI 定义缺失。"),
                nodeCoords,
                cellConnectivity,
                conductivity,
                paddingFraction,
                parameterEntity);
        return CreateRoiCurvePointFromMeasurement(
            setLabel,
            frameIndex,
            blockNumber,
            capturedAt,
            qualityWeight,
            referenceEpoch,
            referenceLockKind,
            measurement,
            roi);
    }

    internal static RoiCurvePoint? CreateRoiCurvePointFromMeasurement(
        string setLabel,
        int frameIndex,
        int blockNumber,
        DateTimeOffset capturedAt,
        double qualityWeight,
        int? referenceEpoch,
        string referenceLockKind,
        RoiConductivityMeasurement measurement,
        RoiSelectionSnapshot roi,
        string valueSource = RoiValueSource.InverseReconstruction)
    {
        return measurement.HasValue
            ? new RoiCurvePoint(
                setLabel,
                frameIndex,
                blockNumber,
                capturedAt,
                qualityWeight,
                referenceEpoch,
                referenceLockKind,
                valueSource,
                measurement.MeanConductivity,
                measurement.MeanConductivity,
                measurement.MeanConductivity,
                EcdCwrRoiFilterState.Raw,
                0.0,
                0.0,
                measurement.MeanConductivity,
                0.0,
                RealtimeRoiTrendOptions.NoiseSigmaMultiplier,
                0,
                false,
                false,
                false,
                measurement.SelectedCellCount,
                measurement.AreaWeight,
                measurement.MinConductivity,
                measurement.MaxConductivity,
                roi)
            : null;
    }

    internal static RoiCurvePoint MissingPoint(RoiCurvePoint previous, int index, int blockNumber, DateTimeOffset time,
        string flag = ContactImagingPolicy.Missing) =>
        previous with
        {
            FrameIndex = index, BlockNumber = blockNumber, CapturedAt = time, ValueSource = "unavailable",
            QualityWeight = 0, SelectedCellCount = 0, AreaWeight = 0,
            RawMeanConductivity = double.NaN, MeanConductivity = double.NaN, DespikedMeanConductivity = double.NaN,
            MinConductivity = double.NaN, MaxConductivity = double.NaN, NoiseBandReady = false,
            FilterState = EcdCwrRoiFilterState.Raw, IsOutsideNoiseBand = false, IsSustainedEvent = false,
            MeasurementFlag = flag
        };

    internal static FixedRoiTemporalSample MissingSample(
        FixedRoiTemporalSample previous, int index, int blockNumber, DateTimeOffset time,
        string flag = ContactImagingPolicy.Missing)
    {
        var count = previous.MeanConductivity.Count;
        return new FixedRoiTemporalSample(index, blockNumber, time, 0, Enumerable.Repeat(double.NaN, count).ToArray(),
            new double[count], new int[count], previous.ReferenceEpoch, previous.ReferenceLockKind, flag);
    }

    internal static void ApplyRealtimeRoiFilteringUnsafe(List<RoiCurvePoint> series, RoiCurvePoint? anchor = null)
    {
        if (series.Count == 0)
        {
            return;
        }

        // A flagged result remains available at its original time with its raw
        // value. Never let it decide a pending spike or rewrite an earlier trend.
        if (series[^1].MeasurementFlag is not null) return;
        var latest = series[^1];
        // Once the baseline is established, a run of explicitly trusted
        // neutral evidence cannot change a pending decision outside its lag.
        if (latest.ValueSource == RoiValueSource.TrustedNeutral &&
            CanReuseNeutralNoiseBand(series, latest))
        {
            var prior = series[^2];
            series[^1] = latest with
            {
                NoiseBandReady = true, NoiseCenter = prior.NoiseCenter, NoiseSigma = prior.NoiseSigma,
                NoiseSampleCount = prior.NoiseSampleCount, NoiseSigmaMultiplier = prior.NoiseSigmaMultiplier
            };
            return;
        }
        RoiCurvePoint? priorNoisePoint = null;
        for (var index = series.Count - 1; index >= 0; index--)
        {
            var point = series[index];
            if (point.RoiSelection.Revision != latest.RoiSelection.Revision ||
                !IsSameRoiReferenceEpoch(point, latest)) break;
            if (!point.NoiseBandReady || point.MeasurementFlag is not null) continue;
            priorNoisePoint = point;
            break;
        }
        if (priorNoisePoint is null && anchor is { NoiseBandReady: true, MeasurementFlag: null } &&
            anchor.RoiSelection.Revision == series[^1].RoiSelection.Revision &&
            IsSameRoiReferenceEpoch(anchor, series[^1]))
            priorNoisePoint = anchor;
        var priorNoiseModel = priorNoisePoint is null
            ? null
            : new EcdCwrRoiNoiseModel(
                priorNoisePoint.NoiseCenter,
                priorNoisePoint.NoiseSigma,
                priorNoisePoint.NoiseSigmaMultiplier,
                priorNoisePoint.NoiseSampleCount,
                EcdCwrRealtimeRoiTrendFilter.PolicyVersion);
        var segmentStart = series.Count - 1;
        var lowerBound = priorNoiseModel is null ? 0 : Math.Max(0, series.Count - RoiDespikingAnalysisWindow);
        while (segmentStart > lowerBound && series[segmentStart - 1].MeasurementFlag is null &&
               CanConnectSamples(series[segmentStart - 1], series[segmentStart]))
            segmentStart--;
        priorNoiseModel ??= TryWarmUpNoiseModel(series, segmentStart);
        var analysisStart = Math.Max(segmentStart, series.Count - RoiDespikingAnalysisWindow);
        var analysisSamples = new EcdCwrRoiCurveSample[series.Count - analysisStart];
        for (var index = analysisStart; index < series.Count; index++)
        {
            var point = series[index];
            analysisSamples[index - analysisStart] = new(point.RawMeanConductivity, point.QualityWeight,
                point.ValueSource == RoiValueSource.TrustedNeutral);
        }
        var filtered = RealtimeRoiDespiker.Analyze(
            analysisSamples,
            RealtimeRoiDespikingOptions,
            noiseModel: priorNoiseModel);
        var trend = RealtimeRoiTrendFilter.Analyze(
            analysisSamples,
            filtered,
            priorNoiseModel,
            RealtimeRoiTrendOptions);
        var firstMutableIndex = Math.Max(
            segmentStart,
            series.Count - RealtimeRoiDespikingOptions.MaximumDecisionLag - 1);
        for (var index = firstMutableIndex; index < series.Count; index++)
        {
            var localIndex = index - analysisStart;
            var decision = filtered[localIndex];
            var trendPoint = trend.Points[localIndex];
            var noiseModel = trend.NoiseModel;
            if (analysisSamples[localIndex].IsNoiseBaselineEligible)
            {
                // Only the newly established noise metadata may be attached.
                // Real inversions on either side cannot repair a neutral point.
                if (noiseModel is not null && !series[index].NoiseBandReady)
                    series[index] = series[index] with
                    {
                        NoiseBandReady = true, NoiseCenter = noiseModel.Center, NoiseSigma = noiseModel.Sigma,
                        NoiseSampleCount = noiseModel.SampleCount, NoiseSigmaMultiplier = noiseModel.SigmaMultiplier
                    };
                continue;
            }
            series[index] = series[index] with
            {
                MeanConductivity = trendPoint.TrendMeanConductivity,
                DespikedMeanConductivity = trendPoint.DespikedMeanConductivity,
                RawMeanConductivity = decision.RawMeanConductivity,
                FilterState = decision.State,
                FilterScore = decision.ExcursionScore,
                FilterReturnScore = decision.ReturnScore,
                NoiseCenter = noiseModel?.Center ?? trendPoint.TrendMeanConductivity,
                NoiseSigma = noiseModel?.Sigma ?? 0.0,
                NoiseSigmaMultiplier = noiseModel?.SigmaMultiplier ?? RealtimeRoiTrendOptions.NoiseSigmaMultiplier,
                NoiseSampleCount = noiseModel?.SampleCount ?? 0,
                NoiseBandReady = noiseModel is not null,
                IsOutsideNoiseBand = trendPoint.IsOutsideNoiseBand,
                IsSustainedEvent = trendPoint.IsSustainedEvent,
            };
        }
    }

    private static bool CanReuseNeutralNoiseBand(List<RoiCurvePoint> series, RoiCurvePoint latest)
    {
        var first = series.Count - 1 - RealtimeRoiDespikingOptions.MaximumDecisionLag;
        if (first < 0 || !series[^2].NoiseBandReady) return false;
        for (var i = first; i < series.Count - 1; i++)
        {
            var point = series[i];
            if (point.ValueSource != RoiValueSource.TrustedNeutral || point.MeasurementFlag is not null ||
                point.RawMeanConductivity != latest.RawMeanConductivity || !CanConnectSamples(point, series[i + 1]))
                return false;
        }
        return true;
    }

    private static EcdCwrRoiNoiseModel? TryWarmUpNoiseModel(List<RoiCurvePoint> points, int first)
    {
        // Do not materialize the entire rolling history on every frame when
        // an experiment has not yet supplied enough trusted neutral samples.
        var required = RealtimeRoiTrendOptions.NoiseWarmupSampleCount;
        if (points.Count - first < required) return null;
        Span<int> indexes = required <= 128 ? stackalloc int[required] : new int[required];
        var count = 0;
        for (var i = first; i < points.Count && count < required; i++)
        {
            var point = points[i];
            if (point.ValueSource == RoiValueSource.TrustedNeutral &&
                point.QualityWeight >= RealtimeRoiTrendOptions.TrustedQualityThreshold)
                indexes[count++] = i;
        }
        if (count < required) return null;

        var eligible = new EcdCwrRoiCurveSample[count];
        var despiked = new double[count];
        for (var i = 0; i < count; i++)
        {
            var point = points[indexes[i]];
            eligible[i] = new(point.RawMeanConductivity, point.QualityWeight);
            despiked[i] = point.DespikedMeanConductivity;
        }
        return RealtimeRoiTrendFilter.TryCreateNoiseModel(eligible, despiked, RealtimeRoiTrendOptions);
    }

    internal static Geometry? CreateRoiSeriesGeometry(IReadOnlyList<RoiCurvePoint> points)
    {
        return BuildRoiCurveChart(points).Geometry;
    }

    internal static int FindCurrentRoiEpochStart(IReadOnlyList<RoiCurvePoint> points)
    {
        if (points.Count == 0)
        {
            return 0;
        }

        var latest = points[^1];
        var index = points.Count - 1;
        while (index > 0 && IsSameRoiReferenceEpoch(points[index - 1], latest))
        {
            index--;
        }

        return index;
    }

    internal static RoiCurveChart BuildRoiCurveChart(IReadOnlyList<RoiCurvePoint> points)
    {
        if (points.Count == 0)
        {
            return new RoiCurveChart(null, null, null, [], string.Empty, string.Empty, string.Empty, 0);
        }

        // Keep the established axis readable, even for a very large contact spike.
        var values = points.Where(p => p.MeasurementFlag is null).Select(p => p.MeanConductivity).ToArray();
        if (values.Length == 0) values = points.Select(p => p.RawMeanConductivity).ToArray();
        var bands = new List<(int Start, int End, RoiCurvePoint Model)>();
        var limits = new List<double>();
        var start = 0;
        RoiCurvePoint? model = null;
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i] is { MeasurementFlag: null, NoiseBandReady: true }) model = points[i];
            if (i + 1 < points.Count && points[i].MeasurementFlag is null &&
                points[i + 1].MeasurementFlag is null && CanConnectSamples(points[i], points[i + 1])) continue;
            if (model is not null && i > start)
            {
                bands.Add((start, i, model));
                limits.Add(model.NoiseCenter - RoiNoiseDisplayHalfRangeSigma * model.NoiseSigma);
                limits.Add(model.NoiseCenter + RoiNoiseDisplayHalfRangeSigma * model.NoiseSigma);
            }
            model = null;
            start = i + 1;
        }
        var range = FindFiniteRange(values, limits);
        var geometry = CreateRoiEpochSegmentedGeometry(
            points,
            static point => point.MeasurementFlag is null ? point.MeanConductivity : double.NaN,
            range.Min,
            range.Max);
        var rawGeometry = CreateRoiEpochSegmentedGeometry(
            points,
            static point => point.MeasurementFlag is null ? point.RawMeanConductivity : double.NaN,
            range.Min,
            range.Max);
        GeometryGroup? noiseBandGeometry = null;
        foreach (var band in bands)
        {
            noiseBandGeometry ??= new GeometryGroup();
            noiseBandGeometry.Children.Add(CreateRoiNoiseBandGeometry(
                band.Model.NoiseCenter, band.Model.NoiseSigma, band.Model.NoiseSigmaMultiplier,
                range.Min, range.Max, RoiCurvePointX(band.Start, points.Count), RoiCurvePointX(band.End, points.Count)));
        }
        noiseBandGeometry?.Freeze();
        var markerIndexes = CreateRoiTooltipMarkerIndexes(points.Count);
        // A flapping contact must not create an unbounded number of WPF elements.
        // Give gaps their own tooltip even inside a long continuous warning.
        for (var index = points.Count - 1; index > 0 && markerIndexes.Count < 2 * RoiCurveMaxTooltipMarkers; index--)
            if (ContactImagingPolicy.IsGap(points[index].MeasurementFlag)) markerIndexes.Add(index);
        for (var index = points.Count - 1; index > 0 && markerIndexes.Count < 2 * RoiCurveMaxTooltipMarkers; index--)
        {
            if (!IsSameRoiReferenceEpoch(points[index - 1], points[index]) ||
                points[index - 1].MeasurementFlag != points[index].MeasurementFlag)
            {
                markerIndexes.Add(index);
                if (points[index - 1].MeasurementFlag is not null && markerIndexes.Count < 2 * RoiCurveMaxTooltipMarkers)
                    markerIndexes.Add(index - 1);
            }
        }
        var markers = new List<RoiCurveMarker>(markerIndexes.Count);
        var yScale = (RealtimePreviewCanvasHeight - (2.0 * RealtimePreviewCanvasPadding)) / (range.Max - range.Min);
        foreach (var index in markerIndexes.Order())
        {
            var point = points[index];
            var missing = ContactImagingPolicy.IsGap(point.MeasurementFlag);
            if (!missing && !double.IsFinite(point.MeanConductivity))
            {
                continue;
            }

            var x = RoiCurvePointX(index, points.Count);
            var y = RealtimePreviewCanvasHeight
                - RealtimePreviewCanvasPadding
                - (missing ? 0 : (point.MeanConductivity - range.Min) * yScale);
            y = Math.Clamp(y, RealtimePreviewCanvasPadding, RealtimePreviewCanvasHeight - RealtimePreviewCanvasPadding);
            var diameter = point.MeasurementFlag is null ? RoiCurveMarkerDiameter : 6.0;
            markers.Add(new RoiCurveMarker(
                x - (diameter / 2.0),
                y - (diameter / 2.0),
                diameter,
                FormatRoiTooltip(point, index > 0 && !IsSameRoiReferenceEpoch(points[index - 1], point)),
                point.MeasurementFlag is not null) { Missing = missing });
        }

        var middle = points.Count / 2;
        var epochSegmentCount = 1 + Enumerable.Range(1, points.Count - 1)
            .Count(index => !IsSameRoiReferenceEpoch(points[index - 1], points[index]));
        return new RoiCurveChart(
            geometry,
            rawGeometry,
            noiseBandGeometry,
            markers,
            FormatRoiAxisTime(points[0].CapturedAt),
            FormatRoiAxisTime(points[middle].CapturedAt),
            FormatRoiAxisTime(points[^1].CapturedAt),
            epochSegmentCount,
            RoiObservationTrace.Create(points, static p => p.MeasurementFlag, static p => p.RawMeanConductivity,
                CanConnectSamples,
                RealtimePreviewCanvasPadding));
    }

    internal static Geometry? CreateRoiEpochSegmentedGeometry(
        IReadOnlyList<RoiCurvePoint> points,
        Func<RoiCurvePoint, double> valueSelector,
        double min,
        double max)
    {
        if (points.Count == 0)
        {
            return null;
        }

        if (Math.Abs(max - min) < double.Epsilon)
        {
            min -= 1.0;
            max += 1.0;
        }

        var xScale = points.Count == 1
            ? 0.0
            : (RealtimePreviewCanvasWidth - (2.0 * RealtimePreviewCanvasPadding)) / (points.Count - 1);
        var yScale = (RealtimePreviewCanvasHeight - (2.0 * RealtimePreviewCanvasPadding)) / (max - min);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var hasFigure = false;
            for (var index = 0; index < points.Count; index++)
            {
                var value = valueSelector(points[index]);
                if (!double.IsFinite(value))
                {
                    hasFigure = false;
                    continue;
                }
                var x = RealtimePreviewCanvasPadding + (index * xScale);
                var y = RealtimePreviewCanvasHeight - RealtimePreviewCanvasPadding - ((value - min) * yScale);
                var point = new Point(x, Math.Clamp(y, RealtimePreviewCanvasPadding,
                    RealtimePreviewCanvasHeight - RealtimePreviewCanvasPadding));
                if (!hasFigure || !CanConnectSamples(points[index - 1], points[index]))
                {
                    var isolated = index + 1 == points.Count || !CanConnectSamples(points[index], points[index + 1])
                        || !double.IsFinite(valueSelector(points[index + 1]));
                    BeginRoiSegment(context, point, isolated);
                    hasFigure = true;
                }
                else context.LineTo(point, isStroked: true, isSmoothJoin: false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    internal static void BeginRoiSegment(StreamGeometryContext context, Point point, bool isolated)
    {
        // WPF does not stroke a figure with no segments. Give a lone valid
        // reading a tiny tick at its exact time, without drawing through a gap.
        if (!isolated)
        {
            context.BeginFigure(point, isFilled: false, isClosed: false);
            return;
        }
        context.BeginFigure(new Point(point.X, point.Y - 1), isFilled: false, isClosed: false);
        context.LineTo(new Point(point.X, point.Y + 1), isStroked: true, isSmoothJoin: false);
    }

    internal static bool IsSameRoiReferenceEpoch(RoiCurvePoint left, RoiCurvePoint right)
    {
        return left.ReferenceEpoch == right.ReferenceEpoch
            && string.Equals(left.ReferenceLockKind, right.ReferenceLockKind, StringComparison.Ordinal);
    }

    // The fixed-grid window retains old baseline and event frames when it rolls
    // over. Their original frame indices distinguish them from adjacent samples.
    private static bool CanConnectSamples(RoiCurvePoint left, RoiCurvePoint right) =>
        right.FrameIndex == left.FrameIndex + 1 && IsSameRoiReferenceEpoch(left, right) &&
        left.RoiSelection.Revision == right.RoiSelection.Revision;

    private static Geometry CreateRoiNoiseBandGeometry(
        double center,
        double sigma,
        double sigmaMultiplier,
        double min,
        double max,
        double left,
        double right)
    {
        var yScale = (RealtimePreviewCanvasHeight - (2.0 * RealtimePreviewCanvasPadding)) / (max - min);
        var upper = center + (sigmaMultiplier * sigma);
        var lower = center - (sigmaMultiplier * sigma);
        var top = RealtimePreviewCanvasHeight
            - RealtimePreviewCanvasPadding
            - ((upper - min) * yScale);
        var bottom = RealtimePreviewCanvasHeight
            - RealtimePreviewCanvasPadding
            - ((lower - min) * yScale);
        top = Math.Clamp(top, RealtimePreviewCanvasPadding, RealtimePreviewCanvasHeight - RealtimePreviewCanvasPadding);
        bottom = Math.Clamp(bottom, RealtimePreviewCanvasPadding, RealtimePreviewCanvasHeight - RealtimePreviewCanvasPadding);
        var geometry = new RectangleGeometry(new Rect(
            left,
            Math.Min(top, bottom),
            Math.Max(0, right - left),
            Math.Max(1.0, Math.Abs(bottom - top))));
        if (geometry.CanFreeze)
        {
            geometry.Freeze();
        }

        return geometry;
    }

    internal static HashSet<int> CreateRoiTooltipMarkerIndexes(int pointCount)
    {
        if (pointCount <= 0)
        {
            return [];
        }

        if (pointCount <= RoiCurveMaxTooltipMarkers)
        {
            return Enumerable.Range(0, pointCount).ToHashSet();
        }

        var indexes = new HashSet<int> { 0, pointCount - 1 };
        var step = (pointCount - 1.0) / (RoiCurveMaxTooltipMarkers - 1);
        for (var marker = 1; marker < RoiCurveMaxTooltipMarkers - 1; marker++)
        {
            indexes.Add((int)Math.Round(marker * step));
        }

        return indexes;
    }

    internal static double RoiCurvePointX(int pointIndex, int pointCount) =>
        pointCount <= 1
            ? RealtimePreviewCanvasPadding
            : RealtimePreviewCanvasPadding +
              (pointIndex * (RealtimePreviewCanvasWidth - (2.0 * RealtimePreviewCanvasPadding)) / (pointCount - 1));

    internal static int FindNearestRoiCurvePointIndex(double canvasX, int pointCount)
    {
        if (!double.IsFinite(canvasX) || pointCount <= 0)
        {
            return -1;
        }

        if (pointCount == 1)
        {
            return 0;
        }

        var fraction = (canvasX - RealtimePreviewCanvasPadding) /
            (RealtimePreviewCanvasWidth - (2.0 * RealtimePreviewCanvasPadding));
        return Math.Clamp((int)Math.Round(fraction * (pointCount - 1)), 0, pointCount - 1);
    }

    internal static string FormatRoiTooltip(RoiCurvePoint point, bool epochBoundary = false)
    {
        if (ContactImagingPolicy.IsGap(point.MeasurementFlag))
            return $"时间 {point.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} · block {point.BlockNumber}\n{ContactImagingPolicy.Describe(point.MeasurementFlag)}，曲线在此断开。";
        if (point.MeasurementFlag is not null)
            return $"时间 {point.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} · block {point.BlockNumber}\n" +
                $"{ContactImagingPolicy.Describe(point.MeasurementFlag)} · 仅供观察\n原始重构值 {point.RawMeanConductivity:F6} · 不计入趋势与事件分析";
        var noise = point.NoiseBandReady
            ? $"\n基线 {point.NoiseCenter:F6} · 噪声 σ {point.NoiseSigma:F6} · z {(point.MeanConductivity - point.NoiseCenter) / point.NoiseSigma:F2}"
            : "\n噪声带预热中";
        var epoch = point.ReferenceEpoch is { } value
            ? $"e{value} / {point.ReferenceLockKind}"
            : $"未记录 / {point.ReferenceLockKind}";
        var boundary = epochBoundary ? "\n参考 epoch 边界：曲线在此断开" : string.Empty;
        return $"时间 {point.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}\nblock {point.BlockNumber}\n参考 {epoch}{boundary}\n来源 {FormatRoiValueSourceLabel(point.ValueSource)}\n趋势重构值 {point.MeanConductivity:F6}\n去尖刺值 {point.DespikedMeanConductivity:F6} · 原始值 {point.RawMeanConductivity:F6}\n{FormatRoiFilterStateLabel(point.FilterState)} · 离群 {point.FilterScore:F2} · 回归 {point.FilterReturnScore:F2}{noise}\n单元 {point.SelectedCellCount} · 质量 {point.QualityWeight:F2}";
    }

    internal static string FormatRoiAxisTime(DateTimeOffset value)
    {
        return value.ToLocalTime().ToString("HH:mm:ss");
    }

    internal static string FormatRoiSeriesSummary(string title, IReadOnlyList<RoiCurvePoint> series)
    {
        if (series.Count == 0)
        {
            return $"{title}：当前 ROI 未选中任何重构单元。";
        }

        var values = series.Where(p => p.MeasurementFlag is null).Select(point => point.MeanConductivity).ToArray();
        var filterSummary = FormatRoiFilterCountSummary(series);
        var noiseSummary = FormatRoiNoiseSummary(series);
        var epochCount = series
            .Select(point => (point.ReferenceEpoch, point.ReferenceLockKind))
            .Distinct()
            .Count();
        var latest = series[^1];
        var epochSummary = latest.ReferenceEpoch is { } epoch
            ? $" · 当前 e{epoch}/{latest.ReferenceLockKind} · epoch 分段 {epochCount}"
            : $" · 当前参考未记录/{latest.ReferenceLockKind}";
        var range = values.Length == 0 ? "暂无定量点" : $"重构值 {values.Min():F4} ~ {values.Max():F4}";
        var current = ContactImagingPolicy.IsGap(latest.MeasurementFlag) ? ContactImagingPolicy.Describe(latest.MeasurementFlag) :
            latest.MeasurementFlag is null ? $"当前 {latest.MeanConductivity:F4}" :
            $"{ContactImagingPolicy.Describe(latest.MeasurementFlag)} · 原始值 {latest.RawMeanConductivity:F4}";
        return $"{title}：{series.Count} 帧 · {range} · {current}{epochSummary}{filterSummary}{noiseSummary}";
    }

    internal static string FormatRoiFilterCountSummary(IReadOnlyList<RoiCurvePoint> series)
    {
        int repairedCount = 0, pendingCount = 0, flagged = 0, missing = 0;
        foreach (var point in series)
        {
            if (ContactImagingPolicy.IsGap(point.MeasurementFlag)) missing++;
            else if (point.MeasurementFlag is not null) flagged++;
            else if (point.FilterState is EcdCwrRoiFilterState.RepairedIsolated or
                EcdCwrRoiFilterState.RepairedShortBurst) repairedCount++;
            else if (point.FilterState == EcdCwrRoiFilterState.ProvisionalHold) pendingCount++;
        }

        return (flagged > 0 ? $" · 橙点 {flagged} 帧仅供观察" : string.Empty)
            + (missing > 0 ? $" · 灰点 缺测 {missing} 处" : string.Empty)
            + (repairedCount > 0 || pendingCount > 0 ? $" · 去尖刺 {repairedCount} · 待确认 {pendingCount}" : string.Empty);
    }

    internal static string FormatRoiNoiseSummary(IReadOnlyList<RoiCurvePoint> series)
    {
        var latest = series[^1];
        if (latest.MeasurementFlag is not null) return string.Empty;
        if (!latest.NoiseBandReady)
        {
            return " · 噪声带预热";
        }

        int outsideCount = 0, sustainedCount = 0;
        for (var i = series.Count - 1; i >= 0; i--)
        {
            var point = series[i];
            if (point.RoiSelection.Revision != latest.RoiSelection.Revision ||
                !IsSameRoiReferenceEpoch(point, latest)) break;
            if (!point.NoiseBandReady) continue;
            if (point.IsOutsideNoiseBand) outsideCount++;
            if (point.IsSustainedEvent) sustainedCount++;
        }
        var currentEvent = latest.IsSustainedEvent ? " · 当前持续事件" : string.Empty;
        return $" · 噪声 σ {latest.NoiseSigma:F6} · 基线 ±{latest.NoiseSigmaMultiplier:F0}σ · 带外 {outsideCount} · 持续 {sustainedCount}{currentEvent}";
    }

    internal static string FormatRoiFilterStateLabel(EcdCwrRoiFilterState state)
    {
        return state switch
        {
            EcdCwrRoiFilterState.Raw => "原始",
            EcdCwrRoiFilterState.ProvisionalHold => "尖刺暂存",
            EcdCwrRoiFilterState.RepairedIsolated => "孤立尖刺已修复",
            EcdCwrRoiFilterState.RepairedShortBurst => "短脉冲已修复",
            EcdCwrRoiFilterState.RestoredNonIsolated => "持续变化已保留",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };
    }

    internal static string FormatRoiValueSourceLabel(string valueSource)
    {
        return valueSource == RoiValueSource.TrustedNeutral
            ? "可信中性基准"
            : "逆求解重构值";
    }

    internal static string ResolveReferenceLockKind(
        int? referenceEpoch,
        IReadOnlyDictionary<int, string> referenceLockKinds)
    {
        return referenceEpoch is { } epoch
            && referenceLockKinds.TryGetValue(epoch, out var lockKind)
            && !string.IsNullOrWhiteSpace(lockKind)
                ? lockKind
                : "legacy_unknown";
    }

    internal static string FormatRoiFilterStateCode(EcdCwrRoiFilterState state)
    {
        return state switch
        {
            EcdCwrRoiFilterState.Raw => "raw",
            EcdCwrRoiFilterState.ProvisionalHold => "provisional_hold",
            EcdCwrRoiFilterState.RepairedIsolated => "repaired_isolated",
            EcdCwrRoiFilterState.RepairedShortBurst => "repaired_short_burst",
            EcdCwrRoiFilterState.RestoredNonIsolated => "restored_non_isolated",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };
    }

    private static (double Min, double Max) FindFiniteRange(params IReadOnlyList<double>[] series)
    {
        var finite = series.SelectMany(values => values).Where(double.IsFinite).ToArray();
        if (finite.Length == 0)
        {
            return (-1.0, 1.0);
        }

        var min = finite.Min();
        var max = finite.Max();
        if (Math.Abs(max - min) < 1.0e-12)
        {
            var padding = Math.Max(1.0e-6, Math.Abs(max) * 0.05);
            return (min - padding, max + padding);
        }

        var margin = (max - min) * 0.05;
        return (min - margin, max + margin);
    }
}
