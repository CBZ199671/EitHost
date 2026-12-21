using System.IO;
using EitHost.Core.Analysis;

namespace EitHost.App.ViewModels.Workspaces;

/// <summary>
/// Observations that aged out before their run supplied a mesh. Store only the
/// evidence. The spatial measurement of the unit field is shared by every such
/// frame. Expand it on the export thread, never on the acquisition thread.
/// </summary>
internal sealed class DeferredNeutralHistory(Action<string> report) : IDisposable
{
    private readonly RoiSessionHistory<RealtimeNeutralRoiSample> history = new(report);
    private readonly List<RealtimeNeutralRoiSample> initial = [];

    internal int Count { get; private set; }
    internal IReadOnlyList<RealtimeNeutralRoiSample> Initial => initial;

    internal void Append(RealtimeNeutralRoiSample sample)
    {
        // Supply the real times of the initial map baseline and noise warm-up.
        if (initial.Count < RoiVisualizationEngine.NoiseWarmupSampleCount) initial.Add(sample);
        history.Append(sample);
        Count++;
    }

    internal RoiHistorySnapshot<FixedRoiTemporalSample> WithFixedHistory(RoiHistorySnapshot<FixedRoiTemporalSample> recent)
        => Join(recent, static (source, template) => source.Select((sample, i) => template with
        {
            FrameIndex = i + 1, BlockNumber = sample.BlockNumber, CapturedAt = sample.ObservedAt,
            QualityWeight = sample.QualityWeight, ReferenceEpoch = sample.ReferenceEpoch,
            ReferenceLockKind = sample.ReferenceLockKind, MeasurementFlag = null, TrustedNeutral = true
        }));

    internal RoiHistorySnapshot<RoiCurvePoint> WithCurveHistory(RoiHistorySnapshot<RoiCurvePoint> recent)
        => Join(recent, ExpandCurve);

    private static IEnumerable<RoiCurvePoint> ExpandCurve(IEnumerable<RealtimeNeutralRoiSample> source, RoiCurvePoint template)
    {
        var measurement = new RoiConductivityMeasurement(template.RawMeanConductivity,
            template.SelectedCellCount, template.AreaWeight, template.MinConductivity, template.MaxConductivity);
        var window = new List<RoiCurvePoint>();
        var index = 0;
        foreach (var sample in source)
        {
            var point = RoiVisualizationEngine.CreateRoiCurvePointFromMeasurement(template.SetLabel,
                ++index, sample.BlockNumber, sample.ObservedAt, sample.QualityWeight, sample.ReferenceEpoch,
                sample.ReferenceLockKind, measurement, template.RoiSelection, RoiValueSource.TrustedNeutral)!;
            window.Add(point);
            RoiVisualizationEngine.ApplyRealtimeRoiFilteringUnsafe(window);
            if (window.Count <= RealtimeRoiController.SeriesLimit) continue;
            yield return window[0];
            window.RemoveAt(0);
        }
        foreach (var point in window) yield return point;
    }

    private RoiHistorySnapshot<T> Join<T>(RoiHistorySnapshot<T> recent,
        Func<IEnumerable<RealtimeNeutralRoiSample>, T, IEnumerable<T>> expand)
    {
        // The first few observations were also played through the live window
        // to establish its baseline. Emit those from the archive exactly once.
        var primed = initial.Count;
        if (recent.Count <= primed) return recent;
        var saved = history.Capture();
        return new(Read, () => { saved.Dispose(); recent.Dispose(); }, checked(saved.Count + recent.Count - primed));

        IEnumerable<T> Read()
        {
            using var iterator = recent.Read().GetEnumerator();
            if (!iterator.MoveNext()) throw new InvalidDataException("缺少可信中性帧的网格测量。");
            foreach (var old in expand(saved.Read(), iterator.Current)) yield return old;
            for (var i = 1; i < primed; i++)
                if (!iterator.MoveNext()) throw new InvalidDataException("可信中性基线未完整保存。");
            while (iterator.MoveNext()) yield return iterator.Current;
        }
    }

    public void Dispose() => history.Dispose();
}
