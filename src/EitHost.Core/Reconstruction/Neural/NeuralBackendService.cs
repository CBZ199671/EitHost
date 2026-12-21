using System.Collections.Concurrent;
using System.Text.Json;
using EitHost.Core.Acquisition;

namespace EitHost.Core.Reconstruction.Neural;

public sealed class NeuralBackendService : IDisposable
{
    private readonly string settingsPath;
    private readonly ConcurrentDictionary<string, NeuralDeviceProfile> profiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> verifiedProfiles = new(StringComparer.Ordinal);
    private NeuralPseudo3dPair[] savedPairs = [];
    private readonly HashSet<NeuralPseudo3dPair> verifiedPairs = [];
    private readonly ConcurrentDictionary<string, RealtimeReconstructionResult> meshes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim inferenceGate = new(1, 1);
    private NeuralWorkerClient worker;
    private int adapting;
    private readonly CancellationTokenSource lifetime = new();
    private int disposed;
    public NeuralCalibrationCollector Calibration { get; } = new();
    public NeuralRuntimeSettings Settings { get; private set; }
    public string CalibrationDirectory { get; }

    public NeuralBackendService(string dataRoot)
    {
        settingsPath = Path.Combine(dataRoot, "neural-settings.json");
        CalibrationDirectory = Path.Combine(dataRoot, "neural-calibration");
        Settings = new();
        if (File.Exists(settingsPath))
        {
            var saved = JsonSerializer.Deserialize<SavedSettings>(File.ReadAllText(settingsPath), NeuralJson.Options)
                ?? throw new InvalidDataException("神经网络配置为空。");
            Settings = saved.Runtime;
            savedPairs = saved.Pseudo3dPairs ?? [];
            foreach (var profile in saved.Profiles) profiles[ProfileKey(profile.DeviceIdentity, profile.Architecture)] = profile;
        }
        worker = new(Settings);
    }

    public NeuralDeviceProfile GetProfile(string identity, string architecture = "wccn") =>
        profiles.TryGetValue(ProfileKey(identity, architecture), out var profile) ? profile : new(identity, architecture);

    private static string ProfileKey(string identity, string architecture) => identity + "\n" + architecture;

    private void EnsureNotAdapting()
    {
        if (Volatile.Read(ref adapting) != 0)
            throw new InvalidOperationException("设备微调正在使用后端，请等待完成或取消微调后再开始采集。");
    }

    public void ValidateStart(string identity, string route, double frequencyHz)
    {
        EnsureNotAdapting();
        if (!NeuralRoutes.IsNeural(route)) return;
        if (!profiles.TryGetValue(ProfileKey(identity, NeuralRoutes.Architecture(route)), out var profile))
            throw new InvalidOperationException("请先打开神经网络权重与设备适配，检查模型并保存当前设备的网络设置。");
        if (!verifiedProfiles.ContainsKey(ProfileKey(identity, profile.Architecture)))
            throw new InvalidOperationException("本次启动后请重新检查并保存当前设备的模型设置，以确认设备配对和权重；相同 USB 位置不能证明硬件未更换。");
        if (Math.Abs(profile.FrequencyHz - frequencyHz) > Math.Max(1, profile.FrequencyHz * 1e-4))
            throw new InvalidOperationException("当前设备的神经模型频率与采集频率不一致。");
    }

    public NeuralPseudo3dPair GetPseudo3dPair(string lower, string upper, string architecture)
    {
        var saved = savedPairs.FirstOrDefault(p => p.Matches(lower, upper, architecture));
        if (saved is not null) return saved;

        var a = GetProfile(lower, architecture);
        var b = GetProfile(upper, architecture);
        var approximate = a.Geometry == 3 && b.Geometry == 3;
        // Never borrow an adapted checkpoint from another device, plane or network.
        NeuralDeviceProfile Plane(NeuralDeviceProfile source, int geometry) =>
            new(source.DeviceIdentity, architecture, source.Geometry == geometry ? source.Checkpoint : "",
                geometry, FrequencyHz: Pseudo3dAcquisitionProfile.FrequencyHz, Component: a.Component);
        return new(Plane(a, approximate ? 3 : 4), Plane(b, approximate ? 3 : 5));
    }

    public NeuralPseudo3dPair? GetConfirmedPseudo3dPair(string lower, string upper, string architecture)
    {
        EnsureNotAdapting();
        var saved = savedPairs.FirstOrDefault(p => p.Matches(lower, upper, architecture));
        if (saved is not null) return verifiedPairs.Contains(saved) ? saved : null;
        // Two individually checked profiles are also usable if the planes agree.
        if (!verifiedProfiles.ContainsKey(ProfileKey(lower, architecture)) ||
            !verifiedProfiles.ContainsKey(ProfileKey(upper, architecture))) return null;
        var pair = new NeuralPseudo3dPair(GetProfile(lower, architecture), GetProfile(upper, architecture));
        return pair.IsCompatible ? pair : null;
    }

    public void SavePseudo3dPair(NeuralRuntimeSettings settings, NeuralPseudo3dPair pair)
    {
        EnsureNotAdapting();
        ValidateProfile(pair.Lower);
        ValidateProfile(pair.Upper);
        if (!pair.IsCompatible)
            throw new ArgumentException("请核对伪三维上下层设备、平面、网络、频率和显示分量。");
        var updated = savedPairs.Where(p => !p.Matches(pair.Lower.DeviceIdentity,
            pair.Upper.DeviceIdentity, pair.Lower.Architecture)).Append(pair).ToArray();
        Persist(settings, profiles.Values.ToArray(), updated);
        verifiedPairs.RemoveWhere(p => !updated.Contains(p));
        verifiedPairs.Add(pair);
    }

    private static void ValidateProfile(NeuralDeviceProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.DeviceIdentity) ||
            profile.Geometry is < 0 or > 5 || profile.Architecture is not ("wccn" or "resunet") ||
            profile.Component is not ("real" or "imaginary") ||
            !double.IsFinite(profile.FrequencyHz) || profile.FrequencyHz <= 0 ||
            !double.IsFinite(profile.TankDiameterMm) || profile.TankDiameterMm <= 0 ||
            !double.IsFinite(profile.ElectrodeWidthMm) || profile.ElectrodeWidthMm <= 0)
            throw new ArgumentException("神经网络的架构、几何或频率设置无效。");
    }

    public void SaveProfile(NeuralRuntimeSettings settings, NeuralDeviceProfile profile)
    {
        ValidateProfile(profile);
        var updated = profiles.Values.Where(p => p.DeviceIdentity != profile.DeviceIdentity
            || p.Architecture != profile.Architecture).Append(profile).ToArray();
        Persist(settings, updated, savedPairs);
        profiles[ProfileKey(profile.DeviceIdentity, profile.Architecture)] = profile;
        verifiedProfiles[ProfileKey(profile.DeviceIdentity, profile.Architecture)] = 0;
    }

    private void Persist(NeuralRuntimeSettings settings, NeuralDeviceProfile[] singles, NeuralPseudo3dPair[] pairs)
    {
        var temporary = settingsPath + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(temporary, JsonSerializer.Serialize(new SavedSettings(settings, singles, pairs), NeuralJson.Options));
        File.Move(temporary, settingsPath, overwrite: true);
        savedPairs = pairs;
        if (Settings != settings)
        {
            worker.Dispose();
            worker = new(settings);
            Settings = settings;
            verifiedProfiles.Clear();
            verifiedPairs.Clear();
        }
    }

    public Task<JsonElement> InspectAsync(NeuralDeviceProfile profile, CancellationToken token) =>
        worker.CallAsync(new { action = "inspect", profile }, token);

    public async Task<JsonElement> AdaptAsync(string manifestPath, NeuralDeviceProfile profile,
        int steps, CancellationToken token, IProgress<string>? progress = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.CompareExchange(ref adapting, 1, 0) != 0)
            throw new InvalidOperationException("已有设备微调任务正在运行。");
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            using var trainingWorker = new NeuralWorkerClient(Settings);
            return await trainingWorker.CallAsync(new
            {
                action = "adapt", profile, steps,
                manifest = WslPathMapper.ToWslPath(manifestPath)
            }, linked.Token, progress).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref adapting, 0); }
    }

    public async Task<RealtimeReconstructionResult> ReconstructAsync(
        RealtimeReconstructionRequest request, IRealtimeReconstructionBackend physicalBackend,
        CancellationToken token)
    {
        var complex = request.ComplexMeasurements as ComplexBoundaryMeasurements ?? throw new InvalidOperationException(
            "神经网络需要同一参考代次的完整复数输入；此输入来源尚未提供，不能用幅值替代。");
        var profile = request.NeuralProfile ?? GetProfile(complex.DeviceIdentity, NeuralRoutes.Architecture(request.ReconstructionRoute));
        if (profile.DeviceIdentity != complex.DeviceIdentity || profile.Architecture != NeuralRoutes.Architecture(request.ReconstructionRoute))
            throw new InvalidOperationException("当前设备的权重架构与所选网络不一致，请在设备适配窗口确认。");
        if (Math.Abs(profile.FrequencyHz - request.ExcitationFrequencyHz) > Math.Max(1, profile.FrequencyHz * 1e-4))
            throw new InvalidOperationException("当前采集频率与神经网络设备档案不一致。");
        await inferenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Use the host's existing canonical mesh. This call initializes the mesh;
            // its inverse values are never blended into the neural result.
            var key = FormattableString.Invariant($"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(physicalBackend)}:{request.MeshSize:G17}:{request.ExcitationFrequencyHz:G17}");
            if (!meshes.TryGetValue(key, out var mesh))
            {
                var meshRequest = new RealtimeReconstructionRequest(request.SetLabel, request.BlockNumber,
                    request.Timestamp, request.ReferenceVoltage208, request.ReferenceVoltage208,
                    request.ExcitationFrequencyHz, request.ExcitationChannelCycles, request.MeshSize,
                    request.DifferenceLambda, reconstructionRoute: "noser_rm")
                {
                    BoundMesh = request.BoundMesh,
                    ComplexMeasurements = new BoundaryVoltagePhasors(complex.ReferenceReal, complex.ReferenceImaginary,
                        complex.ReferenceReal, complex.ReferenceImaginary)
                };
                mesh = await physicalBackend.ReconstructAsync(meshRequest, token).ConfigureAwait(false);
                if (!mesh.Succeeded) throw new InvalidOperationException(mesh.ErrorMessage ?? "规范网格初始化失败。");
                meshes[key] = mesh;
            }
            var output = await worker.CallAsync(new
            {
                action = "infer", profile, measurements = complex,
                frequency_hz = request.ExcitationFrequencyHz
            }, token).ConfigureAwait(false);
            var realImage = output.GetProperty("real").Deserialize<double[]>()!;
            var imaginaryImage = output.GetProperty("imaginary").Deserialize<double[]>()!;
            var real = Project(realImage, mesh);
            var imaginary = Project(imaginaryImage, mesh);
            var provenance = output.GetProperty("provenance").GetRawText();
            var values = profile.Component == "imaginary" ? imaginary : real;
            return new(request.BlockNumber, "", values, mesh.NodeCoords, mesh.CellConnectivity,
                DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(output.GetProperty("elapsed_ms").GetDouble()),
                OutputPersisted: false, RawConductivity: values,
                ReconstructionScaleProvenance: "complex-admittivity-contrast=(gamma-gamma0)/(gamma+gamma0);component=" + profile.Component,
                MeshIndexMetadata: mesh.GetMeshIndexMetadata())
            {
                NeuralRealContrast = real, NeuralImaginaryContrast = imaginary,
                NeuralModelProvenance = provenance
            };
        }
        finally { inferenceGate.Release(); }
    }

    public static double[] Project(double[] image, RealtimeReconstructionResult mesh)
    {
        if (image.Length != 1024 || image.Any(value => !double.IsFinite(value)))
            throw new InvalidDataException("神经网络输出必须是有限的 32×32 图像。");
        var nodeValues = mesh.ParameterEntity == ReconstructionParameterEntity.Node;
        var count = nodeValues ? mesh.NodeCoords.GetLength(0) : mesh.CellConnectivity.GetLength(0);
        var result = new double[count];
        for (var n = 0; n < count; n++)
        {
            double x = 0, y = 0;
            var vertices = nodeValues ? 1 : mesh.CellConnectivity.GetLength(1);
            for (var k = 0; k < vertices; k++)
            {
                var index = nodeValues ? n : mesh.CellConnectivity[n, k];
                x += mesh.NodeCoords[index, 0] / vertices;
                y += mesh.NodeCoords[index, 1] / vertices;
            }
            // Network E1=+x, host E1=+y; inverse of +90 degree display rotation.
            var column = Math.Clamp((y + 1) * 16 - 0.5, 0, 31);
            var row = Math.Clamp((-x + 1) * 16 - 0.5, 0, 31);
            var i = (int)row; var j = (int)column;
            var a = row - i; var b = column - j;
            var i1 = Math.Min(31, i + 1); var j1 = Math.Min(31, j + 1);
            result[n] = (1 - a) * ((1 - b) * image[i * 32 + j] + b * image[i * 32 + j1])
                + a * ((1 - b) * image[i1 * 32 + j] + b * image[i1 * 32 + j1]);
        }
        return result;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        worker.Dispose();
        Calibration.CancelStage();
    }
    private sealed record SavedSettings(NeuralRuntimeSettings Runtime, NeuralDeviceProfile[] Profiles,
        NeuralPseudo3dPair[]? Pseudo3dPairs = null);
}
