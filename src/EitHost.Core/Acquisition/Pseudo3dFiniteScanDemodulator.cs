using System.Runtime.InteropServices;
using EitHost.Core.Demodulation;

namespace EitHost.Core.Acquisition;

public sealed record Pseudo3dFiniteScanWindow(int MinimumStartRow, int MaximumStartRow);
public sealed record Pseudo3dFiniteScanResult(RealtimeDemodulatedBlock Block, int AnalysisStartRow, int AnalysisEndRow);

/// <summary>Analyzes one finite burst; all searches and quality checks use only this burst.</summary>
public static class Pseudo3dFiniteScanDemodulator
{
    public static Pseudo3dFiniteScanResult Demodulate(
        ushort[,] raw, RealtimeDemodulationSettings settings, Pseudo3dFiniteScanWindow window)
        => DemodulateFromOnset(raw, settings, window, FindStartRow(raw, settings, window));

    internal static Pseudo3dFiniteScanResult DemodulateFromOnset(
        ushort[,] raw, RealtimeDemodulationSettings settings, Pseudo3dFiniteScanWindow window, int onset)
    {
        if (window.MinimumStartRow < 16 || window.MaximumStartRow < window.MinimumStartRow ||
            window.MaximumStartRow >= raw.GetLength(0))
            throw new ArgumentException("Finite scan needs a measured start bracket and a quiet ADC prefix.");
        if (onset < window.MinimumStartRow || onset > window.MaximumStartRow)
            throw new InvalidDataException("本槽启动范围内没有连续激励波形，不能生成三帧块。");

        // The envelope only narrows the search. It never qualifies a frame: the
        // complete topology, saturation and 1% integration gates still apply.
        var halfDwell = (int)Math.Ceiling(settings.NominalWindowSamples / 2);
        var first = Math.Max(window.MinimumStartRow, onset - halfDwell);
        var maximumOffset = Math.Min(window.MaximumStartRow, onset + halfDwell) - first;
        var result = OfflineDemodulator.AnalyzeFiniteBurst(raw, first, maximumOffset, settings);
        if (result.Frames.Count != settings.FramesPerBlock || result.PeakLocations.Count != settings.FramesPerBlock + 1)
            throw new InvalidDataException("有限扫描没有覆盖完整的三帧，不能发布当前轮。");
        var accepted = result.Average.AcceptedFrameCount;
        var high = result.UniformIntegrationStable && accepted == settings.FramesPerBlock;
        var qualities = result.Frames[0].WindowQualities;
        var direction = qualities.Count < 2 ? 0 : (qualities[1].ExpectedReferenceChannel - qualities[0].ExpectedReferenceChannel + 16) % 16;
        var block = new RealtimeDemodulatedBlock(1, first, first + result.PeakLocations[^1], result.PeakLocations[^1],
            result.EstimatedWindowSamples, result.UniformOffsetSamples, qualities[0].ExpectedReferenceChannel + 1,
            direction == 1 ? 1 : direction == 15 ? -1 : 0, accepted, result.Average.RejectedFrameCount,
            result.UniformIntegrationStable ? (double)accepted / settings.FramesPerBlock : 0, high,
            result.Average, result.Frames, result.PeakLocations, result.TrustedPartialAverage, result.DiagnosticAverage,
            result.UniformIntegrationStable, result.UniformIntegrationInstability);
        return new(block, first, checked((int)block.EndSampleIndex));
    }

    public static int FindStartRow(ushort[,] raw, RealtimeDemodulationSettings settings, Pseudo3dFiniteScanWindow window)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(window);
        if (raw.GetLength(1) != 16 || raw.GetLength(0) == 0)
            throw new ArgumentException("Finite scan expects ADC rows with 16 channels.", nameof(raw));
        var values = MemoryMarshal.CreateReadOnlySpan(ref raw[0, 0], raw.Length);
        return new StartSearch(values, settings, window).FindThrough(values);
    }

    internal sealed class StartSearch
    {
        private readonly int cycle;
        private readonly long lastCycleStart;
        private readonly double threshold;
        private int nextRow;
        private int consecutive;
        private int onset = -1;

        internal StartSearch(ReadOnlySpan<ushort> samples, RealtimeDemodulationSettings settings, Pseudo3dFiniteScanWindow window)
        {
            cycle = Math.Max(4, (int)Math.Ceiling(settings.SampleRateHz / settings.ExcitationFrequencyHz));
            nextRow = window.MinimumStartRow;
            lastCycleStart = window.MaximumStartRow + 2L * cycle;
            if (nextRow < cycle || nextRow > samples.Length / 16)
                throw new ArgumentException("A recorded quiet prefix of at least one cycle is required.", nameof(window));
            var baseline = new double[nextRow / cycle];
            for (var i = 0; i < baseline.Length; i++)
                baseline[i] = MaximumRms(samples, i * cycle, cycle);
            Array.Sort(baseline);
            threshold = Math.Max(16, baseline[baseline.Length / 2] * 8);
        }

        // Each call includes the previous prefix. Resume at the first incomplete carrier cycle.
        internal int FindThrough(ReadOnlySpan<ushort> samples)
        {
            var lastFullCycle = samples.Length / 16 - cycle;
            while (onset < 0 && nextRow <= lastFullCycle && nextRow <= lastCycleStart)
            {
                consecutive = MaximumRms(samples, nextRow, cycle) >= threshold ? consecutive + 1 : 0;
                if (consecutive == 3) onset = nextRow - 2 * cycle;
                nextRow += cycle;
            }
            return onset;
        }
    }

    private static double MaximumRms(ReadOnlySpan<ushort> samples, int first, int count)
    {
        var maximum = 0.0;
        for (var channel = 0; channel < 16; channel++)
        {
            double sum = 0, squares = 0;
            for (var row = first; row < first + count; row++)
            {
                double value = samples[row * 16 + channel];
                sum += value; squares += value * value;
            }
            maximum = Math.Max(maximum, Math.Sqrt(Math.Max(0, squares / count - sum * sum / count / count)));
        }
        return maximum;
    }
}
