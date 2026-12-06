using System.Text.Json;

namespace EitHost.Core.Reconstruction.Neural;

public sealed record ComplexBoundaryMeasurements : BoundaryVoltagePhasors
{
    public ComplexBoundaryMeasurements(double[] referenceReal, double[] referenceImaginary,
        double[] targetReal, double[] targetImaginary, string deviceIdentity)
        : base(referenceReal, referenceImaginary, targetReal, targetImaginary)
    {
        if (Enumerable.Range(0, 208).Any(i =>
                referenceReal[i] * referenceReal[i] + referenceImaginary[i] * referenceImaginary[i] < 1e-20))
            throw new ArgumentException("复数参考含接近零的通道，请重新采集空桶参考。");
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceIdentity);
        DeviceIdentity = deviceIdentity;
    }

    public string DeviceIdentity { get; }
}

public sealed record NeuralDeviceProfile(
    string DeviceIdentity,
    string Architecture = "wccn",
    string Checkpoint = "",
    int Geometry = 2,
    double TankDiameterMm = 94,
    double ElectrodeWidthMm = 5,
    double FrequencyHz = 10000,
    string Component = "real");

public sealed record NeuralRuntimeSettings(
    string Distro = "Ubuntu-22.04",
    string Repository = "/home/tom/workspace/wccn_eit");

public static class NeuralJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };
}

public static class NeuralRoutes
{
    public const string Wccn = "neural_wccn";
    public const string ResidualUNet = "neural_resunet";
    public static bool IsNeural(string route) => route is Wccn or ResidualUNet;
    public static string Architecture(string route) => route == ResidualUNet ? "resunet" : "wccn";
}
