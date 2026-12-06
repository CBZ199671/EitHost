namespace EitHost.Core.Diagnostics;

// A stationary pure-resistor network is measured twice without changing the connection.
public sealed class ResistivePhaseCapture(string deviceKey, Guid runId, PhaseTestSettings settings, DateTimeOffset start)
{
    public const int WindowSize = 24;
    public const int RequiredBlocks = 2 * WindowSize;
    private readonly object gate = new();
    private readonly double[] real = new double[208], imaginary = new double[208], power = new double[208];
    private readonly double[] fitAngles = new double[208];
    private readonly int[] fitSigns = new int[208];
    private DateTimeOffset lastTime;
    private int count, lastBlock = -1;
    private PhysicsPhaseCalibration? result;
    private string? failure;

    public Guid RunId => runId;

    public (int Count, PhysicsPhaseCalibration? Result, string? Failure) Snapshot()
    {
        lock (gate) return (count, result, failure);
    }

    public void Observe(Guid sourceRun, int block, DateTimeOffset time, double[] re, double[] im)
    {
        if (sourceRun != runId) return;
        lock (gate)
        {
            if (failure is not null || result is not null || time < start || time <= lastTime || block <= lastBlock ||
                re.Length != 208 || im.Length != 208 ||
                re.Any(v => !double.IsFinite(v)) || im.Any(v => !double.IsFinite(v))) return;
            lastTime = time;
            lastBlock = block;
            for (var i = 0; i < real.Length; i++)
            {
                real[i] += re[i];
                imaginary[i] += im[i];
                power[i] += re[i] * re[i] + im[i] * im[i];
            }
            if (++count % WindowSize != 0) return;
            double beforeSquared = 0, afterSquared = 0;
            for (var i = 0; i < real.Length; i++)
            {
                // Compare the magnitude of the mean to the RMS over the window. This
                // rejects weak incoherent channels even when their averaged phase looks good.
                var coherentPower = (real[i] * real[i] + imaginary[i] * imaginary[i]) / WindowSize;
                var sign = Math.Sign(real[i]);
                if (!double.IsFinite(coherentPower) || sign == 0 || !double.IsFinite(power[i]) || power[i] <= 0 ||
                    coherentPower < 0.99 * power[i])
                {
                    failure = $"通道 {i + 1} 电压不足或不稳定。请检查纯电阻网络接线后重新采集。";
                    return;
                }
                var angle = Math.Atan2(sign * imaginary[i], sign * real[i]) * 180 / Math.PI;
                if (count == WindowSize)
                {
                    fitAngles[i] = angle;
                    fitSigns[i] = sign;
                    continue;
                }
                var residual = angle - fitAngles[i];
                if (sign != fitSigns[i] || Math.Abs(residual) > 3)
                {
                    failure = $"通道 {i + 1} 两段采集的有符号相位不一致，请稳定接线后重试。";
                    return;
                }
                beforeSquared += angle * angle;
                afterSquared += residual * residual;
            }
            if (count == WindowSize)
            {
                Array.Clear(real);
                Array.Clear(imaginary);
                Array.Clear(power);
                return;
            }
            var before = Math.Sqrt(beforeSquared / real.Length);
            var after = Math.Sqrt(afterSquared / real.Length);
            if (after > 1 || after > Math.Max(0.1, before))
            {
                failure = $"后 24 块复核残余 {after:F3}° RMS，未达到快速标定的重复性要求。";
                return;
            }
            result = new(Guid.NewGuid(), deviceKey, settings, (double[])fitAngles.Clone(),
                $"纯电阻网络 · 24 + 24 块 · {runId}", time, before, after, null);
        }
    }
}
