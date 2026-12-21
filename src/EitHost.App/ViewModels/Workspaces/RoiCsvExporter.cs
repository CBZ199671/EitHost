using System.Globalization;
using System.IO;
using EitHost.Core.Diagnostics.ElectrodeContact;
using System.Text;
using EitHost.Core.Analysis;
using EitHost.Core.Diagnostics;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels.Workspaces;

internal static class RoiCsvExporter
{
    internal static string BuildCurve(
        IReadOnlyList<RoiCurvePoint> series,
        string? reconstructionLane = null,
        string? reconstructionRevisionId = null)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        WriteCurve(writer, series, reconstructionLane, reconstructionRevisionId);
        return writer.ToString();
    }

    internal static void WriteCurve(
        TextWriter output,
        IEnumerable<RoiCurvePoint> series,
        string? reconstructionLane = null,
        string? reconstructionRevisionId = null)
    {
        var builder = new StringBuilder();
        output.WriteLine("frame_index,block_number,captured_at_local,set_label,reconstruction_lane,reconstruction_revision_id,reference_epoch,reference_lock_kind,reference_epoch_boundary,reconstruction_scale_status,reconstruction_scale_provenance,roi_value_source,roi_mode,roi_id,resolution_profile_id,nominal_resolution_diameter_fraction,roi_ring,roi_sector,roi_sector_count,roi_shape,roi_center_x,roi_center_y,roi_size_fraction,roi_inner_radius_fraction,roi_outer_radius_fraction,roi_start_angle_degrees,roi_end_angle_degrees,mean_conductivity,despiked_mean_conductivity,raw_mean_conductivity,roi_filter_state,roi_filter_score,roi_filter_return_score,roi_filter_policy,roi_noise_center,roi_noise_sigma,roi_noise_sigma_multiplier,roi_noise_sample_count,roi_noise_band_ready,roi_outside_noise_band,roi_sustained_event,roi_trend_policy,selected_cell_count,area_weight,min_conductivity,max_conductivity,quality_weight,analysis_valid,measurement_flag,quality_note");
        RoiCurvePoint? previous = null;
        foreach (var point in series)
        {
            var valid = point.MeasurementFlag is null && double.IsFinite(point.RawMeanConductivity);
            var selection = point.RoiSelection;
            var custom = selection.CustomDefinition;
            var fixedCell = selection.FixedCell;
            var shape = fixedCell is not null
                ? fixedCell.IsCenter ? "center_disk" : "annular_sector"
                : custom?.Shape == RoiSelectionShape.Circle ? "circle" : "square";
            var roiId = fixedCell?.Id ?? $"custom-{shape}";
            builder.Append(point.FrameIndex.ToString(CultureInfo.InvariantCulture)).Append(',');
            builder.Append(point.BlockNumber.ToString(CultureInfo.InvariantCulture)).Append(',');
            builder.Append(point.CapturedAt.ToLocalTime().ToString("O", CultureInfo.InvariantCulture)).Append(',');
            builder.Append(Escape(point.SetLabel)).Append(',');
            builder.Append(Escape(reconstructionLane ?? string.Empty)).Append(',');
            builder.Append(Escape(reconstructionRevisionId ?? string.Empty)).Append(',');
            builder.Append(Format(point.ReferenceEpoch)).Append(',');
            builder.Append(Escape(point.ReferenceLockKind)).Append(',');
            builder.Append(previous is not null && !RoiVisualizationEngine.IsSameRoiReferenceEpoch(previous, point) ? "1" : "0").Append(',');
            builder.Append(ReconstructionScale.ModelRelative).Append(',');
            builder.Append(Escape(ReconstructionScale.NormalizedModelProvenance)).Append(',');
            builder.Append(Escape(point.ValueSource)).Append(',');
            builder.Append(Escape(selection.Mode)).Append(',');
            builder.Append(Escape(roiId)).Append(',');
            builder.Append(Escape(fixedCell?.ResolutionProfileId ?? string.Empty)).Append(',');
            builder.Append(Format(fixedCell is null ? null : selection.NominalResolutionDiameterFraction)).Append(',');
            builder.Append(Format(fixedCell?.RingNumber)).Append(',');
            builder.Append(Format(fixedCell?.SectorNumber)).Append(',');
            builder.Append(Format(fixedCell?.SectorCount)).Append(',');
            builder.Append(shape).Append(',');
            builder.Append(Format(custom?.CenterX)).Append(',');
            builder.Append(Format(custom?.CenterY)).Append(',');
            builder.Append(Format(custom?.SizeFraction)).Append(',');
            builder.Append(Format(fixedCell?.InnerRadiusFraction)).Append(',');
            builder.Append(Format(fixedCell?.OuterRadiusFraction)).Append(',');
            builder.Append(Format(fixedCell?.StartAngleRadians * 180.0 / Math.PI)).Append(',');
            builder.Append(Format(fixedCell?.EndAngleRadians * 180.0 / Math.PI)).Append(',');
            builder.Append(valid ? Format(point.MeanConductivity) : string.Empty).Append(',');
            builder.Append(valid ? Format(point.DespikedMeanConductivity) : string.Empty).Append(',');
            builder.Append(Format(point.RawMeanConductivity)).Append(',');
            builder.Append(valid ? RoiVisualizationEngine.FormatRoiFilterStateCode(point.FilterState) : string.Empty).Append(',');
            builder.Append(valid ? Format(point.FilterScore) : string.Empty).Append(',');
            builder.Append(valid ? Format(point.FilterReturnScore) : string.Empty).Append(',');
            builder.Append(EcdCwrRealtimeRoiDespiker.PolicyVersion).Append(',');
            builder.Append(valid ? Format(point.NoiseCenter) : string.Empty).Append(',');
            builder.Append(valid ? Format(point.NoiseSigma) : string.Empty).Append(',');
            builder.Append(valid ? Format(point.NoiseSigmaMultiplier) : string.Empty).Append(',');
            builder.Append(valid ? Format(point.NoiseSampleCount) : string.Empty).Append(',');
            builder.Append(!valid ? string.Empty : point.NoiseBandReady ? "1" : "0").Append(',');
            builder.Append(!valid ? string.Empty : point.IsOutsideNoiseBand ? "1" : "0").Append(',');
            builder.Append(!valid ? string.Empty : point.IsSustainedEvent ? "1" : "0").Append(',');
            builder.Append(EcdCwrRealtimeRoiTrendFilter.PolicyVersion).Append(',');
            builder.Append(point.SelectedCellCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            builder.Append(point.AreaWeight.ToString("G17", CultureInfo.InvariantCulture)).Append(',');
            builder.Append(Format(point.MinConductivity)).Append(',');
            builder.Append(Format(point.MaxConductivity)).Append(',');
            builder.Append(point.QualityWeight.ToString("G17", CultureInfo.InvariantCulture));
            WriteRow(output, builder, valid, point.MeasurementFlag);
            previous = point;
        }
    }

    internal static string BuildFixedTemporal(
        FixedRoiGrid grid,
        string setLabel,
        IReadOnlyList<FixedRoiTemporalAnalysis> analyses,
        string? reconstructionLane = null,
        string? reconstructionRevisionId = null)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        WriteFixedTemporal(writer, grid, setLabel, FromAnalyses(analyses), reconstructionLane, reconstructionRevisionId);
        return writer.ToString();
    }

    internal static IEnumerable<FixedRoiExportFrame> FromAnalyses(IReadOnlyList<FixedRoiTemporalAnalysis> analyses)
    {
        for (var epoch = 0; epoch < analyses.Count; epoch++)
        {
            var analysis = analyses[epoch];
            for (var position = 0; position < analysis.Frames.Count; position++)
            {
                var frame = analysis.Frames[position];
                var sample = new FixedRoiTemporalSample(
                    frame.FrameIndex, frame.BlockNumber, frame.CapturedAt, frame.QualityWeight,
                    frame.RawMeanConductivity, frame.AreaWeights, frame.SelectedMeshCellCounts,
                    frame.ReferenceEpoch, frame.ReferenceLockKind, frame.MeasurementFlag);
                yield return new FixedRoiExportFrame(sample, position, epoch > 0 && position == 0, analysis.Cells);
            }
        }
    }

    internal static void WriteFixedTemporal(
        TextWriter output,
        FixedRoiGrid grid,
        string setLabel,
        IEnumerable<FixedRoiExportFrame> frames,
        string? reconstructionLane = null,
        string? reconstructionRevisionId = null)
    {
        var builder = new StringBuilder(1024);
        output.WriteLine("frame_index,block_number,captured_at_local,set_label,reconstruction_lane,reconstruction_revision_id,reference_epoch,reference_lock_kind,reference_epoch_boundary,reconstruction_scale_status,reconstruction_scale_provenance,roi_mode,roi_id,resolution_profile_id,nominal_resolution_diameter_fraction,roi_ring,roi_sector,roi_sector_count,roi_inner_radius_fraction,roi_outer_radius_fraction,roi_start_angle_degrees,roi_end_angle_degrees,raw_mean_conductivity,baseline_median,baseline_delta,robust_scale,z_score,arrival_series_index,arrival_frame_index,arrival_at_local,arrival_seconds_after_baseline,arrival_reached_by_frame,peak_absolute_z,quality_weight,area_weight,selected_mesh_cell_count,confidence,center_low_confidence,analysis_valid,measurement_flag,quality_note");
        // The grid is constant for the export. Summaries change at a reference
        // boundary, and the run/time/quality columns are common to the whole frame.
        var regions = new string[grid.Cells.Count];
        var summaries = new FixedSummaryText[regions.Length];
        var profile = grid.ResolutionProfile.NominalResolutionDiameterFraction;
        for (var i = 0; i < regions.Length; i++)
        {
            var cell = grid.Cells[i];
            regions[i] = string.Create(CultureInfo.InvariantCulture,
                $"{cell.Id},{Escape(cell.ResolutionProfileId)},{profile:G17},{cell.RingNumber},{cell.SectorNumber},{cell.SectorCount},{cell.InnerRadiusFraction:G17},{cell.OuterRadiusFraction:G17},{cell.StartAngleRadians * 180.0 / Math.PI:G17},{cell.EndAngleRadians * 180.0 / Math.PI:G17},");
        }
        var source = $"{Escape(setLabel)},{Escape(reconstructionLane ?? "")},{Escape(reconstructionRevisionId ?? "")}";
        var scale = $"{ReconstructionScale.ModelRelative},{Escape(ReconstructionScale.NormalizedModelProvenance)},fixed_nominal,";
        var unavailable = QualityColumns(false, null);
        IReadOnlyList<FixedRoiTemporalCellSummary>? activeCells = null;
        foreach (var entry in frames)
        {
            if (!ReferenceEquals(activeCells, entry.Cells))
            {
                activeCells = entry.Cells;
                for (var i = 0; i < summaries.Length; i++)
                    summaries[i] = FixedSummaryText.Create(activeCells[i], grid.Cells[i].IsCenter);
            }

            var frame = entry.Sample;
            var prefix = string.Create(CultureInfo.InvariantCulture,
                $"{frame.FrameIndex},{frame.BlockNumber},{frame.CapturedAt.ToLocalTime():O},{source},{frame.ReferenceEpoch},{Escape(frame.ReferenceLockKind)},{(entry.EpochBoundary ? 1 : 0)},{scale}");
            var quality = frame.QualityWeight.ToString("G17", CultureInfo.InvariantCulture);
            var invalid = frame.MeasurementFlag is null ? unavailable : QualityColumns(false, frame.MeasurementFlag);
            for (var i = 0; i < regions.Length; i++)
            {
                var summary = activeCells[i];
                ref readonly var text = ref summaries[i];
                var raw = frame.MeanConductivity[i];
                var valid = frame.MeasurementFlag is null && double.IsFinite(raw);
                var delta = raw - summary.BaselineMedian;
                builder.Append(prefix).Append(regions[i]);
                AppendFinite(builder, raw);
                builder.Append(text.Baseline);
                if (valid) AppendFinite(builder, delta);
                builder.Append(text.Scale);
                if (valid) AppendFinite(builder, delta / summary.RobustScale);
                builder.Append(text.Arrival);
                builder.Append(summary.ArrivalSeriesIndex is { } index && entry.Position >= index ? "true" : "false");
                builder.Append(text.Peak).Append(quality);
                builder.Append(CultureInfo.InvariantCulture, $",{frame.AreaWeights[i]:G17},{frame.SelectedMeshCellCounts[i]}");
                builder.Append(text.Confidence).Append(valid ? ValidColumns : invalid);
                output.WriteLine(builder);
                builder.Clear();
            }
        }
    }

    private readonly record struct FixedSummaryText(string Baseline, string Scale, string Arrival, string Peak, string Confidence)
    {
        internal static FixedSummaryText Create(FixedRoiTemporalCellSummary cell, bool center) => new(
            $",{Format(cell.BaselineMedian)},",
            string.Create(CultureInfo.InvariantCulture, $",{cell.RobustScale:G17},"),
            $",{Format(cell.ArrivalSeriesIndex)},{Format(cell.ArrivalFrameIndex)},{cell.ArrivalAt?.ToLocalTime().ToString("O", CultureInfo.InvariantCulture)},{Format(cell.ArrivalSecondsAfterBaseline)},",
            $",{Format(cell.PeakAbsoluteZ)},",
            string.Create(CultureInfo.InvariantCulture, $",{cell.Confidence:G17},{(center ? "true" : "false")}"));
    }

    private static void AppendFinite(StringBuilder builder, double value)
    {
        if (double.IsFinite(value)) builder.Append(CultureInfo.InvariantCulture, $"{value:G17}");
    }

    private static readonly string ValidColumns = QualityColumns(true, null);

    private static string QualityColumns(bool valid, string? flag)
    {
        if (!valid) flag ??= ContactImagingPolicy.Missing;
        return $"{(valid ? ",1," : ",0,")}{Escape(flag ?? string.Empty)},{Escape(ContactImagingPolicy.Describe(flag))}";
    }

    private static void WriteRow(TextWriter output, StringBuilder builder, bool valid, string? flag)
    {
        builder.Append(valid ? ValidColumns : QualityColumns(false, flag));
        output.WriteLine(builder);
        builder.Clear();
    }

    private static string Format(double? value) =>
        value is { } number && double.IsFinite(number)
            ? number.ToString("G17", CultureInfo.InvariantCulture) : string.Empty;

    private static string Format(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Escape(string value) =>
        value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r')
            ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : value;
}
