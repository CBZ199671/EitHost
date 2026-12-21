using System.Runtime.InteropServices;
using EitHost.Core.Analysis;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels;

/// <summary>Per-device geometry. A backend may return new arrays or refill existing arrays in place.</summary>
internal sealed class RealtimeRoiMesh
{
    private readonly double[,] nodes;
    private readonly int[,] cells;
    private readonly string? entity;
    private readonly RoiConductivityAnalyzer.PreparedMesh mesh;
    private volatile CustomProjection? region;
    private volatile FixedProjection? fixedGrid;

    internal RealtimeRoiMesh(RealtimeReconstructionResult result)
    {
        nodes = (double[,])result.NodeCoords.Clone();
        cells = (int[,])result.CellConnectivity.Clone();
        entity = result.ParameterEntity;
        mesh = new(nodes, cells, VisualizationGeometry.ImagePaddingFraction, entity);
    }

    internal bool Matches(RealtimeReconstructionResult result) =>
        entity == result.ParameterEntity && Same(nodes, result.NodeCoords) && Same(cells, result.CellConnectivity);

    private static bool Same<T>(T[,] snapshot, T[,] incoming) where T : unmanaged
    {
        if (snapshot.GetLength(0) != incoming.GetLength(0) || snapshot.GetLength(1) != incoming.GetLength(1)) return false;
        if (snapshot.Length == 0) return true;
        // Both rectangular arrays are contiguous and have exactly the checked size.
        var expected = MemoryMarshal.CreateReadOnlySpan(ref snapshot[0, 0], snapshot.Length);
        var actual = MemoryMarshal.CreateReadOnlySpan(ref incoming[0, 0], incoming.Length);
        return MemoryMarshal.AsBytes(expected).SequenceEqual(MemoryMarshal.AsBytes(actual));
    }

    internal RoiConductivityMeasurement Measure(RoiDefinition selection, double[] values)
    {
        var current = region;
        if (current?.Region != selection) region = current = new(selection, mesh.ForRegion(selection));
        return current.Measure(values);
    }

    internal IReadOnlyList<RoiConductivityMeasurement> MeasureAll(FixedRoiGrid grid, double[] values)
    {
        var current = fixedGrid;
        if (!ReferenceEquals(current?.Grid, grid)) fixedGrid = current = new(grid, mesh.ForGrid(grid));
        return current!.Measure(values);
    }

    private sealed record CustomProjection(RoiDefinition Region, Func<double[], RoiConductivityMeasurement> Measure);
    private sealed record FixedProjection(FixedRoiGrid Grid, Func<double[], IReadOnlyList<RoiConductivityMeasurement>> Measure);
}
