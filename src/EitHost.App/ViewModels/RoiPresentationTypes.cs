using System.Windows.Media;
using EitHost.Core.Analysis;
using EitHost.Core.Diagnostics;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels;

internal sealed record RealtimeRoiPreviewSnapshot(
    Geometry? CurveGeometry,
    Geometry? RawCurveGeometry,
    Geometry? NoiseBandGeometry,
    IReadOnlyList<RoiCurveMarker> Markers,
    string AxisStart,
    string AxisMiddle,
    string AxisEnd,
    string Summary,
    FixedRoiTemporalVisualSnapshot FixedTemporal,
    RoiObservationTrace? Observation = null);

internal sealed record RealtimeRoiGeometry(
    double[,] NodeCoords,
    int[,] CellConnectivity,
    ReconstructionMeshIndexMetadata MeshIndexMetadata);

internal sealed record RealtimeNeutralRoiSample(
    int BlockNumber,
    double QualityWeight,
    DateTimeOffset ObservedAt,
    int? ReferenceEpoch,
    string ReferenceLockKind,
    long StartSampleIndex,
    long EndSampleIndex);

internal static class RoiValueSource
{
    public const string InverseReconstruction = "inverse_reconstruction";
    public const string TrustedNeutral = "trusted_neutral";
}

internal sealed record RoiCurveChart(
    Geometry? Geometry,
    Geometry? RawGeometry,
    Geometry? NoiseBandGeometry,
    IReadOnlyList<RoiCurveMarker> Markers,
    string AxisStart,
    string AxisMiddle,
    string AxisEnd,
    int EpochSegmentCount,
    RoiObservationTrace? Observation = null);

internal sealed record ReplayRoiCurve(
    List<RoiCurvePoint> Series,
    RoiCurveChart Chart,
    string Summary,
    IReadOnlyDictionary<int, int> PointByBlock)
{
    internal static ReplayRoiCurve Build(List<RoiCurvePoint> series)
    {
        var lookup = new Dictionary<int, int>(series.Count);
        for (var i = 0; i < series.Count; i++)
            lookup.TryAdd(series[i].BlockNumber, i);
        return new(series, RoiVisualizationEngine.BuildRoiCurveChart(series),
            RoiVisualizationEngine.FormatRoiSeriesSummary("离线 ROI", series), lookup);
    }
}

internal sealed record ReplayRoiCalculationResult(
    ReplayRoiCurve Curve,
    IReadOnlyList<FixedRoiTemporalSample> FixedSamples,
    IReadOnlyList<FixedRoiTemporalAnalysis> Analyses,
    IReadOnlyDictionary<int, (int EpochIndex, int FrameIndex)> FixedFrameByBlock,
    IReadOnlySet<int> TrustedNeutralBlocks);

internal sealed record RoiSelectionSnapshot(
    int Revision,
    string Mode,
    RoiDefinition? CustomDefinition,
    FixedRoiCell? FixedCell,
    double? NominalResolutionDiameterFraction,
    double CanvasSize);

internal sealed record RoiCurvePoint(
    string SetLabel,
    int FrameIndex,
    int BlockNumber,
    DateTimeOffset CapturedAt,
    double QualityWeight,
    int? ReferenceEpoch,
    string ReferenceLockKind,
    string ValueSource,
    double MeanConductivity,
    double DespikedMeanConductivity,
    double RawMeanConductivity,
    EcdCwrRoiFilterState FilterState,
    double FilterScore,
    double FilterReturnScore,
    double NoiseCenter,
    double NoiseSigma,
    double NoiseSigmaMultiplier,
    int NoiseSampleCount,
    bool NoiseBandReady,
    bool IsOutsideNoiseBand,
    bool IsSustainedEvent,
    int SelectedCellCount,
    double AreaWeight,
    double MinConductivity,
    double MaxConductivity,
    RoiSelectionSnapshot RoiSelection,
    string? MeasurementFlag = null);
