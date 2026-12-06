using System.IO;
using System.Windows;
using EitHost.Core.Diagnostics;
using EitHost.Core.Reconstruction;

namespace EitHost.App.ViewModels;

public partial class ApplicationCoordinatorViewModel
{
    private BucketPhaseWindow? bucketWindow;
    private BucketPhaseCapture? bucketCapture;
    private ResistivePhaseCapture? resistorCapture;
    internal PhysicsPhaseCalibrationStore PhaseCalibrations { get; }

    internal void OpenBucketPhase(Window owner)
    {
        if (bucketWindow is { IsVisible: true }) { bucketWindow.Activate(); return; }
        bucketWindow = new BucketPhaseWindow(this) { Owner = owner, Icon = owner.Icon };
        bucketWindow.Closed += (_, _) =>
        {
            Volatile.Write(ref bucketCapture, null);
            Volatile.Write(ref resistorCapture, null);
            bucketWindow = null;
        };
        bucketWindow.Show();
    }

    internal BucketPhaseCapture NewBucketCapture()
    {
        var capture = new BucketPhaseCapture();
        Volatile.Write(ref bucketCapture, capture);
        return capture;
    }

    internal BucketRun? SelectedBucketRun()
    {
        var pairing = SelectedRealtimeDisplayPairing ?? SelectedBoundPairing;
        if (pairing is null || !realtimeSessions.TryGetState(pairing.Title, out var state) ||
            !state.IsActive || state.Config is not { } config || state.ReferenceEpoch <= 0 ||
            state.ReferenceInvalidated || state.ReferenceIsProvisional || config.TimeDivisionGroup is not null ||
            config.UseFrequencyDivisionLockIn) return null;
        return BucketContext(config, state);
    }

    internal RealtimeImagingRunConfig? PhaseRun(PairingSummaryItem? pairing) =>
        pairing is not null && realtimeSessions.TryGetState(pairing.Title, out var state) && state.IsActive &&
        state.Config is { } config && PhysicsPhaseCalibrationStore.DeviceKey(config.Pairing.Pairing) ==
        PhysicsPhaseCalibrationStore.DeviceKey(pairing.Pairing) ? config : null;

    internal ResistivePhaseCapture StartResistorCapture(PairingSummaryItem pairing)
    {
        if (PhaseRun(pairing) is not { SupportsPhaseStandard: true } config)
            throw new InvalidOperationException("请先启动该设备的二维单频相邻激励采集，使用通道 1–16。");
        var capture = new ResistivePhaseCapture(PhysicsPhaseCalibrationStore.DeviceKey(pairing.Pairing),
            config.ImagingRunId, config.PhaseSettings, DateTimeOffset.UtcNow);
        Volatile.Write(ref resistorCapture, capture);
        return capture;
    }

    internal void CancelResistorCapture() => Volatile.Write(ref resistorCapture, null);

    private static BucketRun BucketContext(RealtimeImagingRunConfig config, RealtimeRunState state) =>
        new(NeuralIdentity(config.Pairing), config.ImagingRunId, state.ReferenceEpoch, config.PhaseSettings);

    internal async Task<(RealtimeReconstructionResult Raw, RealtimeReconstructionResult Trial)> SolveBucketAsync(
        BucketBracket bracket, bool interpolate, PhaseStandard? standard, double degrees, CancellationToken token)
    {
        var options = realtimeBackend.Options;
        var mesh = derivedPersistence.GetWorkerMesh();
        var meshSize = RealtimeMeshSize;
        var lambda = RealtimeDifferenceLambda;
        return await Task.Run(async () =>
        {
            var manifest = WslPyEidorsBackendManifest.LoadSnapshotOrThrow(options.DistroName, options.BackendRepositoryPath, false);
            var selected = manifest.Profiles.Where(p => p.ComplexPrecision is not null)
                .OrderByDescending(p => p.ProfileName == options.BackendProfile)
                .ThenBy(p => p.RequiresGpu).ThenByDescending(p => p.ComplexPrecision == "complex128").FirstOrDefault()
                ?? throw new InvalidOperationException("PyEIDORS 后端清单中没有复值物理求解器。");
            var runtime = WslPyEidorsBackendManifest.ApplyProfile(options, manifest, selected.ProfileName) with
            {
                ExchangeDirectory = Path.Combine(options.ResolveExchangeDirectory(), "bucket-phase")
            };
            await using var worker = new WslPyEidorsReconstructionBackend(runtime, offlineBlasThreadLimit: 2);
            async Task<RealtimeReconstructionResult> SolveFrame(PhaseStandard? calibration, double offset, bool referenceOnly)
            {
                var request = BucketPhaseTest.CreateRequest(bracket, interpolate, calibration, offset, meshSize, lambda, referenceOnly)
                    with { BoundMesh = mesh };
                var result = await worker.ReconstructAsync(request, token).ConfigureAwait(false);
                if (!result.Succeeded || result.ImaginaryAdmittivity is not { } im || im.Length != result.Conductivity.Length ||
                    im.Any(x => !double.IsFinite(x)) || result.Conductivity.Any(x => !double.IsFinite(x)))
                    throw new InvalidDataException(result.ErrorMessage ?? "复值物理后端没有返回完整的双分量图像。");
                return result;
            }
            async Task<RealtimeReconstructionResult> SolveContrast(PhaseStandard? calibration, double offset)
            {
                var background = await SolveFrame(calibration, offset, true).ConfigureAwait(false);
                var target = await SolveFrame(calibration, offset, false).ConfigureAwait(false);
                if (target.ParameterEntity != background.ParameterEntity || target.Conductivity.Length != background.Conductivity.Length ||
                    target.OrderedIndexFingerprint != background.OrderedIndexFingerprint ||
                    (target.OrderedIndexFingerprint is null && (!target.NodeCoords.Cast<double>().SequenceEqual(background.NodeCoords.Cast<double>()) ||
                        !target.CellConnectivity.Cast<int>().SequenceEqual(background.CellConnectivity.Cast<int>()))))
                    throw new InvalidDataException("目标与空水重构的参数网格不一致。");
                return target with
                {
                    Conductivity = target.Conductivity.Zip(background.Conductivity, (v, b) => v - b).ToArray(),
                    ImaginaryAdmittivity = target.ImaginaryAdmittivity!.Zip(background.ImaginaryAdmittivity!, (v, b) => v - b).ToArray()
                };
            }
            var raw = await SolveContrast(null, 0).ConfigureAwait(false);
            var trial = standard is null && degrees == 0
                ? raw : await SolveContrast(standard, degrees).ConfigureAwait(false);
            return (raw, trial);
        }, token);
    }
}
