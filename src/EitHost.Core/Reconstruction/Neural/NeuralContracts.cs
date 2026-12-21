using System.Text.Json;
using EitHost.Core.Acquisition;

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

// The pair is ordered by the selected electrode planes, never by the device
// currently displayed in the 2-D editor.
public sealed record NeuralPseudo3dPair(NeuralDeviceProfile Lower, NeuralDeviceProfile Upper)
{
    public bool Matches(string lower, string upper, string architecture) =>
        Lower.DeviceIdentity == lower && Upper.DeviceIdentity == upper &&
        Lower.Architecture == architecture && Upper.Architecture == architecture;

    public bool IsCompatible =>
        Lower.DeviceIdentity != Upper.DeviceIdentity && Lower.Architecture == Upper.Architecture &&
        Lower.Component == Upper.Component &&
        Lower.FrequencyHz == Pseudo3dAcquisitionProfile.FrequencyHz &&
        Upper.FrequencyHz == Pseudo3dAcquisitionProfile.FrequencyHz &&
        (Lower.Geometry, Upper.Geometry) is (4, 5) or (3, 3);

    public NeuralDeviceProfile ForSlot(int slot) => slot switch
    {
        0 => Lower,
        1 => Upper,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };
}

public sealed record NeuralRuntimeSettings(
    string Distro = "Ubuntu-22.04",
    string Repository = "");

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
