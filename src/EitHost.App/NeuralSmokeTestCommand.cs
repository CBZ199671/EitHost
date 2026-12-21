using System.IO;
using System.Text.Json;
using EitHost.Core.Reconstruction.Neural;
using EitHost.Core.Storage.Catalog;

namespace EitHost.App;

/// <summary>Checks the installed bridge with synthetic phasors, without opening a device or saving a profile.</summary>
internal static class NeuralSmokeTestCommand
{
    internal static bool TryRun(IReadOnlyList<string> args, out int exitCode)
    {
        exitCode = 0;
        if (args.Count == 0 || args[0] != "--neural-smoke-test") return false;
        var pseudo3d = args.Count == 3 && args[2] == "--pseudo3d";
        if ((!pseudo3d && args.Count != 2) || string.IsNullOrWhiteSpace(args[1]))
        {
            exitCode = 64;
            return true;
        }

        try
        {
            Directory.CreateDirectory(args[1]);
            using var backend = new NeuralBackendService(DataRootLayout.Create().RootPath);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var results = ProbeAsync(backend, pseudo3d, timeout.Token).GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(args[1], "neural-smoke-test.json"),
                JsonSerializer.Serialize(new { runtime = backend.Settings, results }, NeuralJson.Options));
        }
        catch (Exception error)
        {
            exitCode = 2;
            try { File.WriteAllText(Path.Combine(args[1], "neural-smoke-test.failure.txt"), error.ToString()); }
            catch (Exception reportError) { error.Data["Neural smoke test report"] = reportError.Message; }
        }
        return true;
    }

    private static async Task<List<object>> ProbeAsync(NeuralBackendService backend, bool pseudo3d, CancellationToken token)
    {
        using var worker = new NeuralWorkerClient(backend.Settings);
        var results = new List<object>();
        foreach (var architecture in new[] { "wccn", "resunet" })
        {
            if (pseudo3d)
            {
                var pair = backend.GetPseudo3dPair("synthetic-lower", "synthetic-upper", architecture);
                await ProbeProfileAsync(pair.Lower).ConfigureAwait(false);
                await ProbeProfileAsync(pair.Upper).ConfigureAwait(false);
            }
            else await ProbeProfileAsync(new("synthetic", architecture)).ConfigureAwait(false);
        }
        return results;

        async Task ProbeProfileAsync(NeuralDeviceProfile profile)
        {
            var architecture = profile.Architecture;
            var measurements = new ComplexBoundaryMeasurements(
                Enumerable.Repeat(1d, 208).ToArray(), new double[208],
                Enumerable.Repeat(1d, 208).ToArray(), Enumerable.Repeat(0.001, 208).ToArray(), profile.DeviceIdentity);
            var inspection = await worker.CallAsync(new { action = "inspect", profile }, token).ConfigureAwait(false);
            var prediction = await worker.CallAsync(new
            {
                action = "infer", profile, measurements, frequency_hz = profile.FrequencyHz
            }, token).ConfigureAwait(false);
            foreach (var component in new[] { "real", "imaginary" })
            {
                var values = prediction.GetProperty(component);
                if (values.GetArrayLength() != 1024 || values.EnumerateArray().Any(v => !double.IsFinite(v.GetDouble())))
                    throw new InvalidDataException($"Invalid {architecture} {component} image.");
            }
            var provenance = prediction.GetProperty("provenance");
            if (pseudo3d && (provenance.GetProperty("device_identity").GetString() != profile.DeviceIdentity ||
                provenance.GetProperty("geometry").GetInt32() != profile.Geometry ||
                provenance.GetProperty("architecture").GetString() != architecture))
                throw new InvalidDataException("Pseudo-3D model or plane mismatch.");
            results.Add(new { architecture, profile.Geometry, parameters = inspection.GetProperty("parameters").GetInt32(),
                components = 2, width = 32, height = 32, elapsed_ms = prediction.GetProperty("elapsed_ms").GetDouble() });
        }
    }
}
