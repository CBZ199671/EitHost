namespace EitHost.Core.Diagnostics;

public sealed record BucketRun(string Device, Guid RunId, int ReferenceEpoch, PhaseTestSettings Settings);

/// <summary>One operator-triggered before/target/after bracket. Only copies accepted blocks while armed.</summary>
public sealed class BucketPhaseCapture
{
    public const int BlocksPerStage = 24;
    private readonly object gate = new();
    private readonly List<PhaseMean> stages = [];
    private readonly double[] real = new double[208];
    private readonly double[] imaginary = new double[208];
    private BucketRun? run;
    private string material = "";
    private bool armed;
    private int count;
    private int lastBlock = -1;
    private long lastTime;
    private long firstAllowedTime;
    private double timeSum;
    private string status = "";
    private BucketBracket? result;

    public bool IsArmed { get { lock (gate) return armed; } }

    public (int Stage, bool Armed, string Status, BucketBracket? Result) Snapshot()
    {
        lock (gate) return (stages.Count, armed, armed ? $"本段 {count}/{BlocksPerStage} 个合格块" : status, result);
    }

    public void Begin(BucketRun current, string target, DateTimeOffset clickedAt)
    {
        lock (gate)
        {
            if (armed || result is not null) throw new InvalidOperationException("请先完成当前分段，或新建一组夹测。");
            if (current.RunId == Guid.Empty || current.ReferenceEpoch <= 0) throw new InvalidOperationException("请先锁定空水的正式参考。");
            if (run is not null && (current != run || target != material))
                throw new InvalidOperationException("设备、会话、参考、采集设置或目标已改变，请新建夹测。");
            current.Settings.Validate();
            run = current;
            material = target;
            firstAllowedTime = clickedAt.ToUnixTimeMilliseconds();
            count = 0;
            timeSum = 0;
            Array.Clear(real);
            Array.Clear(imaginary);
            armed = true;
        }
    }

    public void Observe(BucketRun current, int block, DateTimeOffset time, double[] re, double[] im)
    {
        lock (gate)
        {
            if (!armed || current.Device != run?.Device) return;
            if (current != run)
            {
                armed = false;
                status = "采集会话、参考或设置已改变，请新建夹测。";
                return;
            }
            var ms = time.ToUnixTimeMilliseconds();
            if (ms < firstAllowedTime || ms <= lastTime || block <= lastBlock ||
                re.Length != 208 || im.Length != 208 || re.Any(v => !double.IsFinite(v)) || im.Any(v => !double.IsFinite(v))) return;
            lastBlock = block;
            lastTime = ms;
            timeSum += ms / 1000d;
            for (var i = 0; i < 208; i++)
            {
                real[i] += re[i];
                imaginary[i] += im[i];
            }
            if (++count < BlocksPerStage) return;
            stages.Add(new(timeSum / count, count, real.Select(v => v / count).ToArray(), imaginary.Select(v => v / count).ToArray()));
            armed = false;
            status = $"已完成 {stages.Count}/3 段";
            if (stages.Count == 3)
            {
                result = new(material, $"{current.Device} · {current.RunId} · e{current.ReferenceEpoch}",
                    current.Settings, stages[0], stages[1], stages[2], "");
            }
        }
    }
}
