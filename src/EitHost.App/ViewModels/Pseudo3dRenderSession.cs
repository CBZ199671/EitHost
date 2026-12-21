using System.Globalization;
using System.Windows.Media;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels;

// Owned by the single pseudo composition consumer. BitmapSource.Create copies the
// scratch pixels; published frozen images never share the next frame's buffer.
internal sealed class Pseudo3dRenderSession
{
    internal const string ScaleMode = "双层共用动态色标";
    internal const string DriftScaleMode = "双层共用动态色标（参考漂移限幅）";
    private bool driftLimited;
    internal string QualityScaleNote { get; private set; } = string.Empty;
    private readonly RealtimeImageColorScaleTracker tracker = new(new(ExpandImmediately: true));
    private object? scaleKey;
    private (double Center, double Range) scale;
    private int[] pixels = [];
    internal (double Center, double Range) ColorScale => scale;
    internal bool DriftLimited => driftLimited;

    internal ImageSource Render(LayeredPseudo3dVolume volume, object key, int edge = 512,
        double[,]? nodalValues = null, double displayRangeFactor = 1,
        bool lowerFlagged = false, bool upperFlagged = false)
    {
        if (!Equals(scaleKey, key))
        {
            tracker.Reset();
            scaleKey = key;
        }
        // A quiet reference frame must not clip every subsequent target. Only
        // the measured planes set the range, independent of interpolation depth.
        nodalValues ??= volume.DisplayLayerNodalConductivity;
        var values = nodalValues ?? volume.DisplayLayerTriangleConductivity;
        QualityScaleNote = string.Empty;
        if (lowerFlagged != upperFlagged &&
            TrySelectHealthyScale(values, lowerFlagged, out var healthy))
        {
            // Keep a common scale for quantitative comparison of the two
            // planes. Never carry a one-plane outlier into the normal tracker.
            scale = healthy;
            driftLimited = false;
            QualityScaleNote = lowerFlagged ? "按上层定色，超范围限色" : "按下层定色，超范围限色";
        }
        else
        {
            scale = Pseudo3dVisualizationRenderer.FindColorScale(values,
                lowerFlagged || upperFlagged ? null : tracker, displayRangeFactor, out driftLimited);
        }
        edge = Math.Clamp(edge, 192, 1024);
        if (pixels.Length != edge * edge) pixels = new int[checked(edge * edge)];
        return Pseudo3dVisualizationRenderer.Render(volume, edge, scale, pixels, nodalValues);
    }

    internal static bool TrySelectHealthyScale(double[,] values, bool lowerFlagged,
        out (double Center, double Range) healthy)
    {
        var plane = new double[values.GetLength(1)];
        var offset = lowerFlagged ? values.GetLength(0) - 1 : 0;
        Buffer.BlockCopy(values, offset * plane.Length * sizeof(double), plane, 0, plane.Length * sizeof(double));
        var candidate = new RealtimeImageColorScaleTracker().Update(plane);
        healthy = (candidate.Center, candidate.Range);
        // A neutral plane cannot establish a meaningful display range.
        return candidate.Range > Math.Max(1e-9, Math.Abs(candidate.Center) * 1e-6);
    }

    internal string ScaleLabel(LayeredPseudo3dVolume volume) =>
        $"{ScaleTick(scale, -1)} ← {ScaleTick(scale, 0)} → {ScaleTick(scale, 1)} · {ScaleCaption(volume, driftLimited)}";

    internal static string ScaleTick((double Center, double Range) limits, int direction)
    {
        // G4 alone can label both ends and the center of a quiet frame as "1".
        var (center, range) = limits;
        var format = range < Math.Abs(center) * 0.001 ? "G8" : "G4";
        return (center + direction * range).ToString(format, CultureInfo.InvariantCulture);
    }

    internal static string ScaleCaption(LayeredPseudo3dVolume volume, bool driftLimited = false) =>
        $"{ReconstructionScale.ToDisplayLabel(volume.ReconstructionScaleStatus)} · {(driftLimited ? DriftScaleMode : ScaleMode)}";

    internal static double SharedRangeFactor(RealtimeReconstructionResult lower, RealtimeReconstructionResult upper)
    {
        // A real change in either plane must retain the usual contrast. A
        // trusted neutral plane has no contrast of its own to contribute.
        static double Factor(RealtimeReconstructionResult result) =>
            result.TimeDivision?.TrustedZeroDifference == true ? double.PositiveInfinity : result.Pseudo3dDisplayRangeFactor;
        var factor = Math.Min(Factor(lower), Factor(upper));
        return double.IsFinite(factor) && factor > 1 ? factor : 1;
    }
}
