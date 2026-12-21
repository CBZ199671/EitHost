using EitHost.Core.Reconstruction;

namespace EitHost.Core.Analysis;

public static partial class RoiConductivityAnalyzer
{
    /// <summary>Geometry of one immutable replay mesh, shared across its frames and selections.</summary>
    public sealed class PreparedMesh
    {
        private readonly double[,] nodes;
        private readonly int[,] cells;
        private readonly string? entity;
        private readonly double padding;
        private readonly Triangle[] triangles;

        public PreparedMesh(double[,] nodeCoords, int[,] cellConnectivity, double paddingFraction, string? parameterEntity)
        {
            nodes = nodeCoords ?? throw new ArgumentNullException(nameof(nodeCoords));
            cells = cellConnectivity ?? throw new ArgumentNullException(nameof(cellConnectivity));
            padding = NormalizePadding(paddingFraction);
            entity = parameterEntity is null ? null : ReconstructionParameterEntity.Normalize(parameterEntity);
            triangles = [];
            if (nodes.GetLength(0) == 0 || nodes.GetLength(1) == 0 ||
                cells.GetLength(0) == 0 || cells.GetLength(1) < 3) return;
            var bounds = GetMeshBounds(nodes);
            if (!bounds.IsValid) return;

            var drawable = Math.Max(1.0e-9, 1.0 - 2.0 * padding);
            var projected = new List<Triangle>(cells.GetLength(0));
            for (var cell = 0; cell < cells.GetLength(0); cell++)
            {
                // A node-valued frame references every vertex, including those outside the ROI.
                if (entity == ReconstructionParameterEntity.Node)
                    for (var vertex = 0; vertex < cells.GetLength(1); vertex++)
                        if ((uint)cells[cell, vertex] >= (uint)nodes.GetLength(0))
                            throw new InvalidDataException("ROI mesh contains an out-of-range node index.");

                if (!TryGetDisplayPoint(nodes, cells[cell, 0], bounds, padding, drawable, out var p0)
                    || !TryGetDisplayPoint(nodes, cells[cell, 1], bounds, padding, drawable, out var p1)
                    || !TryGetDisplayPoint(nodes, cells[cell, 2], bounds, padding, drawable, out var p2))
                    continue;
                var area = TriangleArea(p0, p1, p2);
                projected.Add(new(cell, (p0.X + p1.X + p2.X) / 3.0, (p0.Y + p1.Y + p2.Y) / 3.0,
                    area > 1.0e-12 ? area : 1.0));
            }
            triangles = projected.ToArray();
        }

        public Func<double[], RoiConductivityMeasurement> ForRegion(RoiDefinition region)
        {
            var selection = region.Normalize();
            var selected = triangles.Where(t => selection.ContainsNormalized(t.X, t.Y)).ToArray();
            return values =>
            {
                var total = new CellAccumulator();
                if (values.Length == 0) return Empty();
                var count = GetMeshCellCount(nodes, cells, values, entity, out var nodal);
                foreach (var item in selected)
                {
                    if (item.Index >= count) break; // Legacy frames can have a shorter cell vector.
                    var value = nodal ? GetCellValue(item.Index, nodes, cells, values, true) : values[item.Index];
                    if (double.IsFinite(value)) total.Add(value, item.Weight);
                }
                return total.Count == 0 ? Empty() : total.Measurement();
            };
        }

        public Func<double[], IReadOnlyList<RoiConductivityMeasurement>> ForGrid(FixedRoiGrid grid)
        {
            var assignments = triangles
                .Select(t => (t.Index, t.Weight, Region: grid.HitTestCellIndex(t.X, t.Y, padding)))
                .Where(t => t.Region >= 0).ToArray();
            return values =>
            {
                var results = new RoiConductivityMeasurement[grid.Cells.Count];
                Array.Fill(results, EmptyMeasurement);
                if (values.Length == 0) return results;
                Span<CellAccumulator> totals = results.Length <= 128
                    ? stackalloc CellAccumulator[results.Length] : new CellAccumulator[results.Length];
                totals.Clear();
                var count = GetMeshCellCount(nodes, cells, values, entity, out var nodal);
                foreach (var item in assignments)
                {
                    if (item.Index >= count) break;
                    var value = nodal ? GetCellValue(item.Index, nodes, cells, values, true) : values[item.Index];
                    if (double.IsFinite(value)) totals[item.Region].Add(value, item.Weight);
                }
                for (var i = 0; i < results.Length; i++)
                    if (totals[i].Count > 0) results[i] = totals[i].Measurement();
                return results;
            };
        }

        private readonly record struct Triangle(int Index, double X, double Y, double Weight);
    }
}
