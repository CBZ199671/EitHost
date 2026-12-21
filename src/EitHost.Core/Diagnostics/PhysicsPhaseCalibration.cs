using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EitHost.Core.Pairing;

namespace EitHost.Core.Diagnostics;

public sealed record PhaseRcCheck(double BeforeError, double AfterError, double ImaginaryCosine);

// Offsets use drive-major adjacent order, relative measurement pairs 2..14.
public sealed record PhysicsPhaseCalibration(Guid Id, string DeviceKey, PhaseTestSettings Settings,
    double[] OffsetDegrees, string Source, DateTimeOffset CreatedAt, double BeforeRmsDegrees,
    double AfterRmsDegrees, PhaseRcCheck? RcCheck)
{
    public static PhysicsPhaseCalibration FromStandard(string deviceKey, string source, PhaseStandard standard)
    {
        standard.Validate();
        if (!standard.Validated)
            throw new InvalidDataException("标准件的纯电阻或独立 RC 复核未通过。");
        var result = new PhysicsPhaseCalibration(Guid.NewGuid(), deviceKey, standard.Settings,
            (double[])standard.OffsetDegrees.Clone(), source, DateTimeOffset.UtcNow,
            standard.ResistiveBeforeRmsDeg, standard.ResistiveAfterRmsDeg,
            new(standard.RcBeforeError, standard.RcAfterError, standard.RcImaginaryCosine));
        result.Validate();
        return result;
    }

    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(DeviceKey) || string.IsNullOrWhiteSpace(Source) ||
            CreatedAt == default || Settings is null || OffsetDegrees is not { Length: 208 } ||
            OffsetDegrees.Any(v => !double.IsFinite(v) || Math.Abs(v) >= 90) ||
            !double.IsFinite(BeforeRmsDegrees) || BeforeRmsDegrees < 0 ||
            !double.IsFinite(AfterRmsDegrees) || AfterRmsDegrees < 0)
            throw new InvalidDataException("物理相位标定缺少设备、采集设置、208 个有效偏角或复核记录。");
        Settings.Validate();
        if (RcCheck is { } rc && (!double.IsFinite(rc.BeforeError) || !double.IsFinite(rc.AfterError) ||
            rc.AfterError < 0 || rc.BeforeError < rc.AfterError || !double.IsFinite(rc.ImaginaryCosine) ||
            rc.ImaginaryCosine is <= 0 or > 1.0000001 || AfterRmsDegrees >= BeforeRmsDegrees))
            throw new InvalidDataException("相位标定的独立 RC 复核记录无效。");
        if (RcCheck is null && (AfterRmsDegrees > 1 || AfterRmsDegrees > Math.Max(0.1, BeforeRmsDegrees)))
            throw new InvalidDataException("纯电阻标定缺少有效的通道相位复核。");
    }
}

public sealed class PhysicsPhaseCalibrationStore(string dataRoot)
{
    private readonly string directory = Path.Combine(dataRoot, "calibration", "physics-phase-v1");

    // Use both Windows device instances. A display label, COM number or SDK ordinal can be reassigned.
    public static string DeviceKey(EitSetPairing pairing) =>
        pairing.Usb2070Candidate.DeviceId + "\n" + pairing.DdsSerialCandidate.DeviceId;

    public PhysicsPhaseCalibration? Resolve(string key, PhaseTestSettings settings)
    {
        var (calibration, ambiguous) = settings.FindCalibration(List(key), p => p.Settings);
        if (ambiguous)
            throw new InvalidOperationException($"当前采集设置（{settings.FrequencyHz:G} Hz）同时匹配本设备的多套相位标定，请确认并解绑多余的标定。");
        return calibration;
    }

    public PhysicsPhaseCalibration[] List(string key)
    {
        var path = FilePath(key);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var profiles = JsonSerializer.Deserialize<PhysicsPhaseCalibration[]>(stream, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("设备相位标定文件为空。");
            CheckProfiles(key, profiles);
            return profiles;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    public void Bind(string key, params PhysicsPhaseCalibration[] additions)
    {
        CheckProfiles(key, additions);
        Update(key, current => current.Where(p => !additions.Any(a => a.Settings.Matches(p.Settings))).Concat(additions));
    }

    public void Unbind(string key, Guid id) => Update(key, current => current.Where(p => p.Id != id));

    private static void CheckProfiles(string key, PhysicsPhaseCalibration[] profiles)
    {
        for (var i = 0; i < profiles.Length; i++)
        {
            var p = profiles[i] ?? throw new InvalidDataException("设备相位标定文件包含空项目。");
            p.Validate();
            if (key != p.DeviceKey || profiles.Take(i).Any(other => other.Settings.Matches(p.Settings)))
                throw new InvalidDataException("相位标定设备不符或同一工况存在重复的标定。");
        }
    }

    private string FilePath(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }

    private void Update(string key, Func<PhysicsPhaseCalibration[], IEnumerable<PhysicsPhaseCalibration>> change)
    {
        Directory.CreateDirectory(directory);
        var path = FilePath(key);
        using var writerLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var profiles = change(List(key)).ToArray();
        CheckProfiles(key, profiles);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, profiles, JsonSerializerOptions.Web);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
