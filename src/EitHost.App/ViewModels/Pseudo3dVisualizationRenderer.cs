using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels;

internal static class Pseudo3dVisualizationRenderer
{
    private const int BackgroundColor = unchecked((int)0xFFF8FAFC);
    private const int OutlineColor = unchecked((int)0xFF475569);

    internal static ImageSource Render(LayeredPseudo3dVolume volume, int pixelSize = 512,
        (double Center, double Range)? lockedScale = null, int[]? reusablePixels = null, double[,]? nodalValues = null)
    {
        ArgumentNullException.ThrowIfNull(volume);
        nodalValues ??= volume.DisplayLayerNodalConductivity;
        var edge = Math.Clamp(pixelSize, 192, 1024);
        var pixels = reusablePixels is { } buffer && buffer.Length == edge * edge ? buffer : new int[checked(edge * edge)];
        Array.Fill(pixels, BackgroundColor);

        var nodes = volume.SourceNodeCoords2d;
        var triangles = volume.SourceTriangleConnectivity;
        var values = volume.DisplayLayerTriangleConductivity;
        ValidatePayload(nodes, triangles, values, volume.DisplayLayerCount);
        var variance = volume.DisplayLayerTriangleRelativeVariance;
        if (variance is not null) ValidatePayload(nodes, triangles, variance, volume.DisplayLayerCount);
        var nodeCount = nodes.GetLength(0);
        var cellCount = triangles.GetLength(0);
        if (nodalValues is not null &&
            (nodalValues.GetLength(0) != volume.DisplayLayerCount || nodalValues.GetLength(1) != nodeCount))
            throw new InvalidDataException("Pseudo-3D nodal values do not match the display mesh.");

        var bounds = FindBounds(nodes, volume.NormalizedHeight);
        var camera = new Projection(bounds, edge, volume.DisplayLayerCount);
        var scale = lockedScale ?? FindColorScale(nodalValues ?? values);
        var projected = new (double X, double Y)[nodeCount];
        var vertexValues = new double[nodeCount];
        var cellValues = new double[cellCount];
        var areas = new double[cellCount];
        var weights = new double[nodeCount];
        for (var i = 0; i < nodeCount; i++) projected[i] = camera.Map(nodes, i, 0.5);
        // The orthographic projection multiplies all triangle areas by the same factor.
        for (var i = 0; i < cellCount; i++)
            areas[i] = Math.Abs(Edge(projected[triangles[i, 0]], projected[triangles[i, 1]], projected[triangles[i, 2]]));

        DrawConnectors(pixels, edge, camera);
        for (var layer = 0; layer < volume.DisplayLayerCount; layer++)
        {
            if (nodalValues is null)
            {
                Buffer.BlockCopy(values, layer * cellCount * sizeof(double), cellValues, 0, cellCount * sizeof(double));
                VisualizationRenderer.RealtimeImageRasterCache.ProjectCellValuesToNodes(
                    cellValues, triangles, areas, vertexValues, weights);
            }
            else
            {
                // Keep the solver's nodal output. Averaging to triangles and back blurs the two source planes.
                Buffer.BlockCopy(nodalValues, layer * nodeCount * sizeof(double), vertexValues, 0, nodeCount * sizeof(double));
            }

            var fraction = (volume.DisplayLayerZ[layer] - volume.DisplayLayerZ[0]) / volume.NormalizedHeight;
            var offset = camera.VerticalOffset(fraction);
            var uncertainty = 0.0;
            for (var i = 0; i < cellCount; i++)
            {
                var a = triangles[i, 0];
                var b = triangles[i, 1];
                var c = triangles[i, 2];
                FillTriangle(pixels, edge, offset, projected[a], projected[b], projected[c],
                    vertexValues[a], vertexValues[b], vertexValues[c], scale);
                if (variance is not null) uncertainty += variance[layer, i];
            }

            // Use the outline for confidence so the same value always has the same color.
            var measured = layer == 0 || layer == volume.DisplayLayerCount - 1;
            DrawOutline(pixels, edge, camera, offset, measured ? 190 : 120 - 55 * Math.Sqrt(uncertainty / cellCount));
        }

        var bitmap = BitmapSource.Create(edge, edge, 96, 96, PixelFormats.Bgra32, null, pixels, checked(edge * 4));
        bitmap.Freeze();
        return bitmap;
    }

    private static void ValidatePayload(
        double[,] nodes,
        int[,] triangles,
        double[,] values,
        int displayLayerCount)
    {
        if (nodes.GetLength(0) == 0 || nodes.GetLength(1) != 2)
        {
            throw new InvalidDataException("Pseudo-3D renderer requires two-dimensional source nodes.");
        }

        if (triangles.GetLength(0) == 0 || triangles.GetLength(1) != 3)
        {
            throw new InvalidDataException("Pseudo-3D renderer requires triangular source cells.");
        }

        if (values.GetLength(0) != displayLayerCount || values.GetLength(1) != triangles.GetLength(0))
        {
            throw new InvalidDataException("Pseudo-3D renderer layer conductivity shape does not match its mesh.");
        }
    }

    private static (double MinX, double MaxX, double MinY, double MaxY, double Height) FindBounds(double[,] nodes, double height)
    {
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        for (var node = 0; node < nodes.GetLength(0); node++)
        {
            minX = Math.Min(minX, nodes[node, 0]);
            maxX = Math.Max(maxX, nodes[node, 0]);
            minY = Math.Min(minY, nodes[node, 1]);
            maxY = Math.Max(maxY, nodes[node, 1]);
        }

        if (Math.Abs(maxX - minX) < 1.0e-12)
        {
            minX -= 0.5;
            maxX += 0.5;
        }

        if (Math.Abs(maxY - minY) < 1.0e-12)
        {
            minY -= 0.5;
            maxY += 0.5;
        }

        return (minX, maxX, minY, maxY, height);
    }

    internal static (double Center, double Range) FindColorScale(double[,] values,
        RealtimeImageColorScaleTracker? tracker = null) => FindColorScale(values, tracker, 1, out _);

    internal static (double Center, double Range) FindColorScale(double[,] values,
        RealtimeImageColorScaleTracker? tracker, double displayRangeFactor, out bool driftLimited)
    {
        var count = values.GetLength(1);
        var rowBytes = count * sizeof(double);
        var endpoints = new double[2 * count];
        Buffer.BlockCopy(values, 0, endpoints, 0, rowBytes);
        Buffer.BlockCopy(values, (values.GetLength(0) - 1) * rowBytes, endpoints, rowBytes, rowBytes);
        var scale = (tracker ?? new RealtimeImageColorScaleTracker()).Update(endpoints);
        // Apply only to this display, outside the tracker. A subsequent
        // strong target should not inherit a previous frame's drift floor.
        var floor = scale.CandidateRange * displayRangeFactor;
        driftLimited = displayRangeFactor > 1 && double.IsFinite(floor) && floor > scale.Range;
        return (scale.Center, driftLimited ? floor : scale.Range);
    }

    // Reduce the viewing angle for closely spaced planes. A single orthographic
    // camera preserves the model dimensions and keeps adjacent slices separate.
    private readonly struct Projection
    {
        private readonly double originX, originY, scale, depthScale;
        internal readonly double RadiusX, RadiusY, HalfHeight;

        internal Projection((double MinX, double MaxX, double MinY, double MaxY, double Height) bounds,
            int edge, int layerCount)
        {
            var width = bounds.MaxX - bounds.MinX;
            var depth = bounds.MaxY - bounds.MinY;
            var spacing = bounds.Height / Math.Max(1, layerCount - 1);
            var pitch = Math.Atan(Math.Min(1 / Math.Sqrt(3), 0.86 * spacing / depth));
            var (sine, cosine) = Math.SinCos(pitch);
            scale = edge * 0.92 / Math.Max(width, depth * sine + bounds.Height * cosine);
            depthScale = scale * sine;
            originX = edge * 0.5 - (bounds.MinX + bounds.MaxX) * 0.5 * scale;
            originY = edge * 0.5 + (bounds.MinY + bounds.MaxY) * 0.5 * depthScale;
            RadiusX = width * scale * 0.5;
            RadiusY = depth * depthScale * 0.5;
            HalfHeight = bounds.Height * cosine * scale * 0.5;
        }

        internal double VerticalOffset(double fraction) => (1 - 2 * fraction) * HalfHeight;

        internal (double X, double Y) Map(double[,] nodes, int index, double fraction) =>
            (originX + nodes[index, 0] * scale, originY - nodes[index, 1] * depthScale + VerticalOffset(fraction));
    }

    internal static (double X, double Y) Project(double[,] nodes, int nodeIndex, double zFraction,
        (double MinX, double MaxX, double MinY, double MaxY, double Height) bounds, int edge, int layerCount = 5) =>
        new Projection(bounds, edge, layerCount).Map(nodes, nodeIndex, zFraction);

    private static void DrawConnectors(int[] pixels, int edge, Projection camera)
    {
        var left = (int)Math.Floor(edge * 0.5 - camera.RadiusX);
        var top = (int)Math.Ceiling(edge * 0.5 - camera.HalfHeight);
        for (var y = top; y < edge - top; y++)
        {
            BlendPixel(pixels, y * edge + left, OutlineColor, 65);
            BlendPixel(pixels, y * edge + edge - left - 1, OutlineColor, 65);
        }
    }

    private static void DrawOutline(int[] pixels, int edge, Projection camera, double offset, double opacity)
    {
        var cy = edge * 0.5 + offset;
        var rx = camera.RadiusX;
        var ry = camera.RadiusY;
        var left = Math.Max(0, (int)(edge * 0.5 - rx - 2));
        var top = Math.Max(0, (int)(cy - ry - 2));
        var bottom = Math.Min(edge, (int)Math.Ceiling(cy + ry + 2));
        for (var y = top; y < bottom; y++)
        {
            var dy = (y + 0.5 - cy) / ry;
            for (var x = left; x < edge - left; x++)
            {
                var dx = (x + 0.5 - edge * 0.5) / rx;
                var f = Math.Abs(dx * dx + dy * dy - 1);
                if (f > 3 / Math.Min(rx, ry)) continue;
                var gradient = 2 * Math.Sqrt(dx * dx / (rx * rx) + dy * dy / (ry * ry));
                var coverage = Math.Max(0, 1.05 - f / Math.Max(gradient, 1e-12));
                if (coverage > 0) BlendPixel(pixels, y * edge + x, OutlineColor, (byte)Math.Round(opacity * coverage));
            }
        }
    }

    private static void FillTriangle(int[] pixels, int edge, double offset,
        (double X, double Y) p0, (double X, double Y) p1, (double X, double Y) p2,
        double v0, double v1, double v2, (double Center, double Range) scale)
    {
        if (!double.IsFinite(v0) || !double.IsFinite(v1) || !double.IsFinite(v2)) return;
        p0.Y += offset;
        p1.Y += offset;
        p2.Y += offset;
        var minX = Math.Max(0, (int)Math.Floor(Math.Min(p0.X, Math.Min(p1.X, p2.X))));
        var maxX = Math.Min(edge - 1, (int)Math.Ceiling(Math.Max(p0.X, Math.Max(p1.X, p2.X))));
        var minY = Math.Max(0, (int)Math.Floor(Math.Min(p0.Y, Math.Min(p1.Y, p2.Y))));
        var maxY = Math.Min(edge - 1, (int)Math.Ceiling(Math.Max(p0.Y, Math.Max(p1.Y, p2.Y))));
        var area = Edge(p0, p1, p2);
        if (Math.Abs(area) <= 1.0e-9)
        {
            return;
        }

        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var point = (X: x + 0.5, Y: y + 0.5);
                var w0 = Edge(p1, p2, point);
                var w1 = Edge(p2, p0, point);
                var w2 = Edge(p0, p1, point);
                if (area > 0 ? w0 >= 0 && w1 >= 0 && w2 >= 0 : w0 <= 0 && w1 <= 0 && w2 <= 0)
                {
                    var value = (v0 * w0 + v1 * w1 + v2 * w2) / area;
                    pixels[y * edge + x] = VisualizationRenderer.ColorFor(value, scale.Center, scale.Range);
                }
            }
        }
    }

    private static void BlendPixel(int[] pixels, int index, int foreground, byte alpha)
    {
        var background = pixels[index];
        var inverse = 255 - alpha;
        var red = ((((foreground >> 16) & 0xFF) * alpha) + (((background >> 16) & 0xFF) * inverse)) / 255;
        var green = ((((foreground >> 8) & 0xFF) * alpha) + (((background >> 8) & 0xFF) * inverse)) / 255;
        var blue = (((foreground & 0xFF) * alpha) + ((background & 0xFF) * inverse)) / 255;
        pixels[index] = unchecked((int)(0xFF000000u | (uint)(red << 16) | (uint)(green << 8) | (uint)blue));
    }

    private static double Edge(
        (double X, double Y) a,
        (double X, double Y) b,
        (double X, double Y) c) =>
        ((c.X - a.X) * (b.Y - a.Y)) - ((c.Y - a.Y) * (b.X - a.X));
}
