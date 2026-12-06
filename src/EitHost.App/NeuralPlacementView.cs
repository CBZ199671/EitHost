using System.Globalization;
using System.Windows;
using System.Windows.Media;
using EitHost.Core.Reconstruction.Neural;

namespace EitHost.App;

/// <summary>Top view in the same host coordinates used by capture: E1 up, E5 left.</summary>
internal sealed class NeuralPlacementView : FrameworkElement
{
    private NeuralDeviceProfile profile = new("preview");
    private NeuralCalibrationSetup setup = new(15, 15.5, 0.5, 0.01);
    private NeuralCalibrationStep? step;
    internal NeuralCalibrationStep? DisplayedStep => step;

    internal void SetPlacement(NeuralDeviceProfile profile, NeuralCalibrationSetup setup, NeuralCalibrationStep? step)
    {
        this.profile = profile; this.setup = setup; this.step = step; InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = Math.Max(1, Math.Min(ActualWidth, ActualHeight) / 2 - 43);
        var scale = radius / (profile.TankDiameterMm / 2);
        Point At(double x, double y) => new(center.X + x * scale, center.Y - y * scale);
        var axis = new Pen(Brushes.LightSlateGray, 0.7) { DashStyle = DashStyles.Dash };
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(244, 249, 253)), new Pen(Brushes.Black, 1.4), center, radius, radius);
        dc.DrawLine(axis, new(center.X - radius, center.Y), new(center.X + radius, center.Y));
        dc.DrawLine(axis, new(center.X, center.Y - radius), new(center.X, center.Y + radius));
        for (var i = 0; i < 16; i++)
        {
            var angle = i * Math.PI / 8;
            var vx = -Math.Sin(angle); var vy = -Math.Cos(angle);
            dc.DrawLine(new Pen(i == 0 ? Brushes.Firebrick : Brushes.Black, i == 0 ? 5 : 3),
                new(center.X + vx * (radius - 3), center.Y + vy * (radius - 3)),
                new(center.X + vx * (radius + 3), center.Y + vy * (radius + 3)));
            Text(dc, (i + 1).ToString(CultureInfo.InvariantCulture),
                new(center.X + vx * (radius + 17), center.Y + vy * (radius + 17)),
                i == 0 ? Brushes.Firebrick : Brushes.DimGray, 14);
        }
        var r = profile.TankDiameterMm / 2;
        foreach (var (name, x, y) in new[]
        {
            ("C", 0.0, 0.0), ("N", 0.0, .45), ("E", .45, 0.0), ("S", 0.0, -.45), ("W", -.45, 0.0),
            ("A*", .6 / Math.Sqrt(2), .6 / Math.Sqrt(2)), ("M*", -.6 / Math.Sqrt(2), -.6 / Math.Sqrt(2))
        })
        {
            var p = At(x * r, y * r);
            dc.DrawEllipse(Brushes.LightSlateGray, null, p, 2, 2);
            Text(dc, name, new(p.X + 12, p.Y + 12), Brushes.SlateGray, 12);
        }
        if (step?.Target is { } target)
        {
            var p = At(target.Xmm, target.Ymm);
            var outline = step.Role == "holdout" ? Brushes.Purple : Brushes.Firebrick;
            var tolerance = new Pen(outline, 1) { DashStyle = DashStyles.Dash };
            dc.DrawEllipse(null, tolerance, p, (target.DiameterMm / 2 + setup.PositionToleranceMm) * scale,
                (target.DiameterMm / 2 + setup.PositionToleranceMm) * scale);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(90, 192, 57, 43)), new Pen(outline, 2),
                p, target.DiameterMm / 2 * scale, target.DiameterMm / 2 * scale);
            if (step.Kind == "metal" && setup.MetalWallMm > 0)
                dc.DrawEllipse(Brushes.White, new Pen(outline, 1), p,
                    (target.DiameterMm / 2 - setup.MetalWallMm) * scale,
                    (target.DiameterMm / 2 - setup.MetalWallMm) * scale);
            dc.DrawLine(new Pen(outline, 1), new(p.X - 4, p.Y), new(p.X + 4, p.Y));
            dc.DrawLine(new Pen(outline, 1), new(p.X, p.Y - 4), new(p.X, p.Y + 4));
        }
        Text(dc, "+y / E1", new(center.X, 9), Brushes.Firebrick, 15);
        Text(dc, "+x", new(center.X + radius + 27, center.Y - 15), Brushes.Black, 14);
    }

    private void Text(DrawingContext dc, string value, Point center, Brush color, double size)
    {
        var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(TryFindResource("FigureFont") as FontFamily ?? new FontFamily("Times New Roman"),
                FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, color, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new(center.X - text.Width / 2, center.Y - text.Height / 2));
    }
}
