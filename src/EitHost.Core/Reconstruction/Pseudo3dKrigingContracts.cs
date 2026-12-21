namespace EitHost.Core.Reconstruction;

public sealed record Pseudo3dKrigingRequest(
    double[,] NodeCoords,
    int[,] CellConnectivity,
    double[,] LayerValues,
    double[] SourceZ,
    double[] DisplayZ,
    double[] LayerQuality,
    string ParameterEntity,
    double AxialRangeFactor = 1.0,
    double SpatialRangeFactor = 2.5,
    int NeighborhoodSize = Pseudo3dKrigingRequest.DefaultNeighborhoodSize,
    string MetadataJson = "{}")
{
    // Mesh shortest-path distances on four or more sites need not be Euclidean.
    // A metric on at most three sites embeds in a plane (possibly a line). Adding
    // the two z coordinates therefore keeps the worker's Matérn covariance valid.
    public const int DefaultNeighborhoodSize = 3;
}

public sealed record Pseudo3dKrigingResult(
    double[,] DisplayLayerValues,
    double[,] RelativeVariance,
    string MetadataJson,
    TimeSpan BackendElapsed);

public interface IPseudo3dKrigingBackend
{
    Task<Pseudo3dKrigingResult> InterpolatePseudo3dAsync(
        Pseudo3dKrigingRequest request,
        CancellationToken cancellationToken = default);
}
