using System.Numerics;
using System.Text.Json;
using EitHost.Core.Reconstruction;

namespace EitHost.Core.Diagnostics;

public sealed record PhaseTestSettings(double FrequencyHz, int SampleRateHz, int Pga, string Range, double ChannelCycles)
{
    public bool Matches(PhaseTestSettings other) =>
        Math.Abs(FrequencyHz - other.FrequencyHz) <= 1e-6 * Math.Min(FrequencyHz, other.FrequencyHz) &&
        SampleRateHz == other.SampleRateHz && Pga == other.Pga && Range == other.Range && ChannelCycles == other.ChannelCycles;

    internal (T? Match, bool Ambiguous) FindCalibration<T>(IEnumerable<T> candidates,
        Func<T, PhaseTestSettings> getSettings) where T : class
    {
        T? match = null;
        foreach (var candidate in candidates)
        {
            if (!Matches(getSettings(candidate))) continue;
            if (match is not null) return (null, true);
            match = candidate;
        }
        return (match, false);
    }

    internal void Validate()
    {
        if (!double.IsFinite(FrequencyHz) || FrequencyHz <= 0 || SampleRateHz <= 0 ||
            Pga < 0 || string.IsNullOrWhiteSpace(Range) || !double.IsFinite(ChannelCycles) || ChannelCycles <= 0)
            throw new InvalidDataException("相位测试缺少有效的采集频率或模拟前端设置。");
    }
}

public sealed record PhaseStandard(PhaseTestSettings Settings, double[] OffsetDegrees,
    double ResistiveBeforeRmsDeg, double ResistiveAfterRmsDeg, double RcBeforeError, double RcAfterError,
    double RcImaginaryCosine)
{
    public bool Validated => ResistiveAfterRmsDeg < ResistiveBeforeRmsDeg && RcAfterError <= RcBeforeError && RcImaginaryCosine > 0;

    internal void Validate()
    {
        if (Settings is null) throw new InvalidDataException("标准件缺少采集设置。");
        Settings.Validate();
        if (OffsetDegrees is not { Length: 208 } || OffsetDegrees.Any(x => !double.IsFinite(x) || Math.Abs(x) >= 90) ||
            new[] { ResistiveBeforeRmsDeg, ResistiveAfterRmsDeg, RcBeforeError, RcAfterError }.Any(x => !double.IsFinite(x) || x < 0) ||
            !double.IsFinite(RcImaginaryCosine) || Math.Abs(RcImaginaryCosine) > 1.0000001)
            throw new InvalidDataException("标准件缺少有效的 208 个通道偏角或独立复核数值。");
    }
}

public sealed record PhaseMean(double UnixSeconds, int Blocks, double[] Real, double[] Imaginary)
{
    internal void Validate()
    {
        if (!double.IsFinite(UnixSeconds) || UnixSeconds < 0 || UnixSeconds > 253402300799 || Blocks < 1 ||
            Real is not { Length: 208 } || Imaginary is not { Length: 208 } ||
            Real.Any(v => !double.IsFinite(v)) || Imaginary.Any(v => !double.IsFinite(v)))
            throw new InvalidDataException("每个水桶阶段均需要采集时刻和 208 个有限的复电压均值。");
    }

    internal Complex At(int i) => new(Real[i], Imaginary[i]);
}

public sealed record BucketBracket(string Label, string Source, PhaseTestSettings Settings,
    PhaseMean Before, PhaseMean Target, PhaseMean After, string Note)
{
    public override string ToString() => $"{Label} · {Settings.FrequencyHz / 1000:0.###} kHz";
    internal void Validate()
    {
        if (Settings is null || Before is null || Target is null || After is null)
            throw new InvalidDataException("夹测缺少设置或空水、放柱、取柱后三段记录。");
        Settings.Validate();
        Before.Validate(); Target.Validate(); After.Validate();
        if (string.IsNullOrWhiteSpace(Label) || string.IsNullOrWhiteSpace(Source) ||
            !(Before.UnixSeconds < Target.UnixSeconds && Target.UnixSeconds < After.UnixSeconds))
            throw new InvalidDataException("请按空水、放柱、取柱后空水的顺序完成一次夹测。");
        if (!Before.Real.Zip(Before.Imaginary).Any(x => x.First != 0 || x.Second != 0) ||
            !After.Real.Zip(After.Imaginary).Any(x => x.First != 0 || x.Second != 0))
            throw new InvalidDataException("空水参考为零，无法判读相位。");
    }
}

public sealed record BucketPhaseFile(string Schema, string StandardSource, PhaseStandard[] Standards, BucketBracket[] Brackets)
{
    public const string CurrentSchema = "eithost-bucket-phase-v1";

    public (PhaseStandard? Standard, bool Ambiguous) FindStandard(PhaseTestSettings settings) =>
        settings.FindCalibration(Standards, s => s.Settings);

    public static BucketPhaseFile Read(string path)
    {
        using var input = File.OpenRead(path);
        var data = JsonSerializer.Deserialize<BucketPhaseFile>(input, JsonSerializerOptions.Web);
        if (data is null || data.Schema != CurrentSchema || data.Standards is null || data.Brackets is null ||
            (data.Standards.Length == 0 && data.Brackets.Length == 0))
            throw new InvalidDataException("请选择 EitHost 水桶相位测试文件。");
        for (var i = 0; i < data.Standards.Length; i++)
        {
            var standard = data.Standards[i] ?? throw new InvalidDataException("缺少标准件记录。");
            standard.Validate();
            if (data.Standards.Take(i).Any(other => other.Settings.Matches(standard.Settings)))
                throw new InvalidDataException("同一采集设置存在多套标定，请分别载入。");
        }
        foreach (var bracket in data.Brackets) (bracket ?? throw new InvalidDataException("缺少夹测记录。")).Validate();
        if (data.Standards.Length > 0 && string.IsNullOrWhiteSpace(data.StandardSource))
            throw new InvalidDataException("标准件缺少来源记录。");
        return data;
    }
}

public static class BucketPhaseTest
{
    public static (double? CommonDegrees, double ReturnFraction, double? ResidualFraction) CompareWater(BucketBracket bracket)
    {
        bracket.Validate();
        Complex cross = Complex.Zero;
        double energy = 0, afterEnergy = 0, difference = 0;
        for (var i = 0; i < 208; i++)
        {
            var before = bracket.Before.At(i);
            var after = bracket.After.At(i);
            cross += Complex.Conjugate(before) * after;
            energy += before.Magnitude * before.Magnitude;
            afterEnergy += after.Magnitude * after.Magnitude;
            difference += (after - before).Magnitude * (after - before).Magnitude;
        }

        var returnFraction = Math.Sqrt(difference / energy);
        if (cross.Magnitude <= 1e-12 * Math.Sqrt(energy * afterEnergy))
            return (null, returnFraction, null);
        var inverseRotation = Complex.FromPolarCoordinates(1, -cross.Phase);
        double remaining = 0;
        for (var i = 0; i < 208; i++)
        {
            var residual = (bracket.After.At(i) * inverseRotation - bracket.Before.At(i)).Magnitude;
            remaining += residual * residual;
        }
        return (cross.Phase * 180 / Math.PI, returnFraction, Math.Sqrt(remaining / energy));
    }

    public static RealtimeReconstructionRequest CreateRequest(BucketBracket bracket, bool interpolateWater,
        PhaseStandard? standard, double extraDegrees, double meshSize, double lambda, bool referenceOnly = false)
    {
        bracket.Validate();
        if (!double.IsFinite(extraDegrees) || Math.Abs(extraDegrees) > 180)
            throw new ArgumentOutOfRangeException(nameof(extraDegrees), "附加试验偏角须在 −180° 至 +180° 之间。");
        if (standard is not null)
        {
            standard.Validate();
            if (!standard.Validated || !standard.Settings.Matches(bracket.Settings))
                throw new InvalidOperationException("标准件复核或频率、采样率、PGA、量程、周期与本组不匹配。");
        }

        var fraction = interpolateWater
            ? (bracket.Target.UnixSeconds - bracket.Before.UnixSeconds) / (bracket.After.UnixSeconds - bracket.Before.UnixSeconds) : 0;
        var rr = new double[208]; var ri = new double[208]; var tr = new double[208]; var ti = new double[208];
        var referenceAmplitude = new double[208]; var targetAmplitude = new double[208];
        for (var i = 0; i < 208; i++)
        {
            var reference = (1 - fraction) * bracket.Before.At(i) + fraction * bracket.After.At(i);
            var target = referenceOnly ? reference : bracket.Target.At(i);
            var inverseRotation = Complex.FromPolarCoordinates(1, -(extraDegrees + (standard?.OffsetDegrees[i] ?? 0)) * Math.PI / 180);
            referenceAmplitude[i] = reference.Magnitude; targetAmplitude[i] = target.Magnitude;
            reference *= inverseRotation; target *= inverseRotation;
            rr[i] = reference.Real; ri[i] = reference.Imaginary;
            tr[i] = target.Real; ti[i] = target.Imaginary;
        }

        return new RealtimeReconstructionRequest("bucket-phase-test", 1,
            DateTimeOffset.FromUnixTimeMilliseconds((long)(bracket.Target.UnixSeconds * 1000)),
            referenceAmplitude, targetAmplitude, bracket.Settings.FrequencyHz, bracket.Settings.ChannelCycles,
            meshSize, lambda)
        {
            ComplexMeasurements = new BoundaryVoltagePhasors(rr, ri, tr, ti)
        };
    }
}
