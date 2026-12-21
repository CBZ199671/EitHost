using System.Windows;
using System.Windows.Media;
using EitHost.Core.Diagnostics.ElectrodeContact;

namespace EitHost.App.ViewModels;

// Independent ordinate, shared sample positions. A masked or drifting interval
// must remain visible without stretching the quantitative chart or its baseline.
public sealed record RoiObservationTrace(Geometry Geometry, string Caption)
{
    internal static RoiObservationTrace? Create<T>(
        IReadOnlyList<T> points, Func<T, string?> flag, Func<T, double> raw,
        Func<T, T, bool> sameReference, double padding)
    {
        var low = double.PositiveInfinity;
        var high = double.NegativeInfinity;
        var count = 0;
        for (var i = 0; i < points.Count; i++)
        {
            var reason = flag(points[i]);
            if (reason is null || ContactImagingPolicy.IsGap(reason)) continue;
            var value = raw(points[i]);
            if (!double.IsFinite(value)) continue;
            low = Math.Min(low, value);
            high = Math.Max(high, value);
            count++;
        }
        if (count == 0) return null;

        var geometry = new StreamGeometry();
        var step = (VisualizationGeometry.DefaultPlotCanvasWidth - 2 * padding) / Math.Max(1, points.Count - 1);
        using (var path = geometry.Open())
        {
            string? previousFlag = null;
            for (var i = 0; i < points.Count; i++)
            {
                var current = flag(points[i]);
                if (current is null || ContactImagingPolicy.IsGap(current) || !double.IsFinite(raw(points[i])))
                {
                    previousFlag = null;
                    continue;
                }
                var x = padding + step * i;
                var y = high == low ? 32 : 58 - 52 * ((raw(points[i]) - low) / (high - low));
                if (previousFlag != current || !sameReference(points[i - 1], points[i]))
                {
                    // A small tick also shows an isolated flagged sample.
                    path.BeginFigure(new Point(x, y - 1), false, false);
                    path.LineTo(new Point(x, y + 1), true, false);
                }
                path.LineTo(new Point(x, y), true, false);
                previousFlag = current;
            }
        }
        geometry.Freeze();
        var range = high == low ? $"{low:G6}" : $"{low:G6} ~ {high:G6}";
        return new(geometry, $"异常段原始值 · 独立纵轴 {range} · {count} 帧");
    }
}
