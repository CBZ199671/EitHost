using System.Text.Json;

namespace EitHost.Core.Reconstruction.Neural;

public sealed record CalibrationTarget(double Xmm, double Ymm, double DiameterMm);
public sealed record NeuralCalibrationFrame(int Block, DateTimeOffset AcquiredAt, double[] Real, double[] Imaginary);
public sealed record NeuralCalibrationStage(string Id, string Kind, string Role,
    CalibrationTarget? Target, NeuralCalibrationFrame[] Frames);
public sealed record NeuralCalibrationManifest(string DeviceIdentity, Guid RunId, double FrequencyHz,
    int ReferenceEpoch, NeuralDeviceProfile Profile, NeuralCalibrationSetup Setup, Guid CaptureId, NeuralCalibrationStage[] Stages,
    string Method = NeuralCalibrationProtocol.Method,
    string PhasorConvention = "exp(+j*omega*t)",
    string Protocol = "adjacent16_drive_adjacent_measure_exclude_drive_208_v3");

/// <summary>Bounded tap. One plan supplies capture and UI positions; no acquisition-thread I/O.</summary>
public sealed class NeuralCalibrationCollector
{
    private readonly object sync = new();
    private readonly List<NeuralCalibrationStage> stages = [];
    private readonly List<NeuralCalibrationFrame> frames = [];
    private string? deviceIdentity;
    private Guid runId;
    private Guid captureId = Guid.NewGuid();
    private int referenceEpoch;
    private double frequency;
    private DateTimeOffset startedAt;
    private TimeSpan duration;
    private NeuralCalibrationStep? step;
    private bool capturing;
    private bool invalidated;
    private string status = "先配置固定位置标定，再保持空桶并锁定参考。";
    private NeuralDeviceProfile? capturedGeometry;
    private NeuralCalibrationSetup? capturedSetup;

    public string Status { get { lock (sync) return status; } }
    public bool IsCapturing { get { lock (sync) return capturing; } }
    public int CompletedStages { get { lock (sync) return stages.Count; } }
    public NeuralDeviceProfile? CapturedProfile { get { lock (sync) return capturedGeometry; } }
    public NeuralCalibrationSetup? CapturedSetup { get { lock (sync) return capturedSetup; } }

    public void Begin(string identity, string stepId, double seconds, NeuralDeviceProfile profile,
        NeuralCalibrationSetup setup)
    {
        lock (sync)
        {
            if (capturing) throw new InvalidOperationException("当前分段仍在采集中。");
            if (invalidated) throw new InvalidOperationException("会话或参考已改变，请新建整组标定。");
            NeuralCalibrationProtocol.ValidateForCapture(profile, setup);
            var plan = NeuralCalibrationProtocol.Create(profile, setup);
            if (stages.Count == plan.Length || stepId != plan[stages.Count].Id)
                throw new InvalidOperationException("请按固定位置向导顺序采集，不能跳过留出位置。");
            if (!double.IsFinite(seconds) || seconds is < 10 or > 300)
                throw new ArgumentException("每段采集时长应为 10～300 秒。");
            if (profile.DeviceIdentity != identity || deviceIdentity is not null && deviceIdentity != identity)
                throw new InvalidOperationException("不能将不同设备的数据用于同一次适配，请新建采集。");
            ValidateSettings(profile, setup);
            capturedGeometry ??= profile; capturedSetup ??= setup;
            deviceIdentity = identity;
            startedAt = DateTimeOffset.UtcNow;
            duration = TimeSpan.FromSeconds(seconds);
            step = plan[stages.Count]; frames.Clear(); capturing = true;
            status = "正在等待稳定合格数据；前 3 秒用于放置后稳定。";
        }
    }

    public void Observe(string identity, Guid sourceRun, int epoch, double sourceFrequency,
        int block, DateTimeOffset acquiredAt, double[] real, double[] imaginary, bool eligible)
    {
        lock (sync)
        {
            if (!capturing || identity != deviceIdentity || acquiredAt < startedAt) return;
            if (capturedGeometry is { } configured && (!double.IsFinite(sourceFrequency)
                || Math.Abs(sourceFrequency - configured.FrequencyHz) > Math.Max(1, configured.FrequencyHz * 1e-4)))
            {
                capturing = false; invalidated = true;
                status = "采集频率与设备档案不一致，请新建整组标定。";
                return;
            }
            if (runId != Guid.Empty && (sourceRun != runId || epoch != referenceEpoch
                || Math.Abs(sourceFrequency - frequency) > Math.Max(1, frequency * 1e-4)))
            {
                capturing = false; invalidated = true;
                status = "采集会话、参考或频率发生变化，请新建整组标定。";
                return;
            }
            if (acquiredAt - startedAt >= duration + TimeSpan.FromSeconds(3))
            {
                capturing = false;
                if (frames.Count < 24)
                {
                    status = $"本段仅 {frames.Count} 个合格块（至少 24），请重新采集本段。";
                    return;
                }
                stages.Add(new(step!.Id, step.Kind, step.Role, step.Target, frames.ToArray()));
                status = $"已完成 {stages.Count}/{NeuralCalibrationProtocol.StageCount} 段，保留 {frames.Count} 个合格块。";
                return;
            }
            if (!eligible || epoch <= 0 || acquiredAt - startedAt < TimeSpan.FromSeconds(3)) return;
            if (real.Length != 208 || imaginary.Length != 208 || real.Any(v => !double.IsFinite(v))
                || imaginary.Any(v => !double.IsFinite(v))) return;
            if (frames.Count > 0 && (block <= frames[^1].Block
                || acquiredAt - frames[^1].AcquiredAt < TimeSpan.FromMilliseconds(200))) return;
            if (stages.Count > 0 && block <= stages[^1].Frames[^1].Block) return;
            if (frames.Count >= 1500) return;
            if (runId == Guid.Empty) { runId = sourceRun; referenceEpoch = epoch; frequency = sourceFrequency; }
            frames.Add(new(block, acquiredAt, (double[])real.Clone(), (double[])imaginary.Clone()));
            status = $"第 {stages.Count + 1}/{NeuralCalibrationProtocol.StageCount} 段：{frames.Count} 个合格块；保持当前状态。";
        }
    }

    public void CancelStage()
    {
        lock (sync) { capturing = false; frames.Clear(); status = "本段已取消，已完成分段保留。"; }
    }

    public void Reset()
    {
        lock (sync)
        {
            capturing = false; invalidated = false; frames.Clear(); stages.Clear();
            deviceIdentity = null; runId = Guid.Empty; captureId = Guid.NewGuid(); capturedGeometry = null; capturedSetup = null;
            status = "已新建适配采集；请先保持空桶并锁定参考。";
        }
    }

    public string Save(string directory, NeuralDeviceProfile profile, NeuralCalibrationSetup setup)
    {
        NeuralCalibrationManifest manifest;
        lock (sync)
        {
            ValidateSettings(profile, setup);
            if (capturing || invalidated || stages.Count != NeuralCalibrationProtocol.StageCount
                || profile.DeviceIdentity != deviceIdentity)
                throw new InvalidOperationException("完成同一设备的全部固定位置标定后才能微调。");
            if (Math.Abs(profile.FrequencyHz - frequency) > Math.Max(1, frequency * 1e-4))
                throw new InvalidOperationException("采集频率与设备档案不一致。");
            manifest = new(deviceIdentity!, runId, frequency, referenceEpoch, profile, setup, captureId, stages.ToArray());
        }
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"calibration-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, manifest, NeuralJson.Options);
        return path;
    }

    private void ValidateSettings(NeuralDeviceProfile profile, NeuralCalibrationSetup setup)
    {
        if (capturedGeometry is { } captured &&
            (captured.Geometry != profile.Geometry || captured.TankDiameterMm != profile.TankDiameterMm
             || captured.ElectrodeWidthMm != profile.ElectrodeWidthMm || captured.FrequencyHz != profile.FrequencyHz
             || capturedSetup != setup))
            throw new InvalidOperationException("几何、频率或标定物设置已改变，请恢复原设置或新建整组标定。");
    }
}
