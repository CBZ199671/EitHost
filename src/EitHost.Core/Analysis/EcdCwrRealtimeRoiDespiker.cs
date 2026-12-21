namespace EitHost.Core.Analysis;

public enum EcdCwrRoiFilterState
{
    Raw,
    ProvisionalHold,
    RepairedIsolated,
    RepairedShortBurst,
    RestoredNonIsolated,
}

public sealed record EcdCwrRoiCurveSample(
    double RawMeanConductivity,
    double QualityWeight,
    bool IsNoiseBaselineEligible = true);

public sealed record EcdCwrRoiCurveFilterPoint(
    double RawMeanConductivity,
    double DisplayMeanConductivity,
    EcdCwrRoiFilterState State,
    double ExcursionScore,
    double ReturnScore);

public sealed record EcdCwrRealtimeRoiDespikingOptions(
    double LowConfidenceThreshold = 0.65,
    double AbsoluteScaleFloor = 1.0e-8,
    double RelativeScaleFloor = 5.0e-4,
    double ExcursionThreshold = 4.0,
    double HighConfidenceExcursionThreshold = 6.0,
    double ReturnThreshold = 2.5,
    double PersistenceShoulderFraction = 0.08,
    int BaselineSampleCount = 5,
    int FutureConfirmationCount = 2,
    int QualityBaselineSampleCount = 5,
    double RelativeQualityDropThreshold = 0.08,
    double BurstSeedExcursionThreshold = 2.5,
    double BurstRecoveryThreshold = 2.0,
    int BurstMaximumLength = 7,
    int BurstRecoverySampleCount = 2)
{
    public int MaximumDecisionLag => Math.Max(
        FutureConfirmationCount,
        BurstMaximumLength + BurstRecoverySampleCount - 1);
}

public sealed class EcdCwrRealtimeRoiDespiker
{
    public const string PolicyVersion = "ecd-cwr-roi-display-v3:burst7-relativeq+highq-isolated";

    public IReadOnlyList<EcdCwrRoiCurveFilterPoint> Analyze(
        IReadOnlyList<EcdCwrRoiCurveSample> samples,
        EcdCwrRealtimeRoiDespikingOptions? options = null,
        EcdCwrRoiNoiseModel? noiseModel = null)
    {
        ArgumentNullException.ThrowIfNull(samples);
        options ??= new EcdCwrRealtimeRoiDespikingOptions();
        ValidateOptions(options);
        ValidateNoiseModel(noiseModel);

        if (samples.Any(sample =>
                sample is null ||
                !double.IsFinite(sample.RawMeanConductivity) ||
                !double.IsFinite(sample.QualityWeight) ||
                sample.QualityWeight < 0.0 ||
                sample.QualityWeight > 1.0))
        {
            throw new ArgumentException(
                "ROI curve samples require finite conductivity and quality in [0, 1].",
                nameof(samples));
        }

        var filtered = new EcdCwrRoiCurveFilterPoint[samples.Count];
        Span<SeedBaseline> seeds = samples.Count <= 128 ? stackalloc SeedBaseline[samples.Count] : new SeedBaseline[samples.Count];
        for (var index = 0; index < samples.Count; index++)
        {
            var low = IsLowConfidenceSeed(samples, index, options);
            var baseline = low || noiseModel is not null
                ? GetBaseline(samples, index, options, noiseModel?.Sigma ?? 0.0) : default;
            seeds[index] = low ? baseline : default;
            filtered[index] = baseline.Scale > 0
                ? AnalyzeSample(samples, index, options, noiseModel, low, baseline)
                : Raw(samples[index].RawMeanConductivity);
        }

        ApplyShortBurstRepairs(samples, filtered, options, seeds);
        return filtered;
    }

    private static void ApplyShortBurstRepairs(
        IReadOnlyList<EcdCwrRoiCurveSample> samples,
        EcdCwrRoiCurveFilterPoint[] filtered,
        EcdCwrRealtimeRoiDespikingOptions options,
        ReadOnlySpan<SeedBaseline> seeds)
    {
        for (var seed = 0; seed < samples.Count; seed++)
        {
            var (baselineCenter, scale) = seeds[seed];
            if (scale <= 0) continue;
            var seedExcursion = Math.Abs(samples[seed].RawMeanConductivity - baselineCenter) / scale;
            if (seedExcursion < options.BurstSeedExcursionThreshold)
            {
                continue;
            }

            var latestRecoveryStart = samples.Count - options.BurstRecoverySampleCount;
            var lastCandidate = Math.Min(seed + options.BurstMaximumLength, latestRecoveryStart);
            var recoveryStart = -1;
            for (var candidate = seed + 1; candidate <= lastCandidate; candidate++)
            {
                var recovered = true;
                for (var i = candidate; i < candidate + options.BurstRecoverySampleCount; i++)
                {
                    if (Math.Abs(samples[i].RawMeanConductivity - baselineCenter) <= options.BurstRecoveryThreshold * scale)
                        continue;
                    recovered = false;
                    break;
                }
                if (recovered)
                {
                    recoveryStart = candidate;
                    break;
                }
            }

            if (recoveryStart < 0)
            {
                continue;
            }

            var burstLength = recoveryStart - seed;
            var postAnchor = 0.0;
            for (var i = 0; i < options.BurstRecoverySampleCount; i++)
                postAnchor += samples[recoveryStart + i].RawMeanConductivity;
            postAnchor /= options.BurstRecoverySampleCount;
            var returnScore = Math.Abs(postAnchor - baselineCenter) / scale;
            var reportedExcursion = filtered[seed].ExcursionScore > 0.0
                ? filtered[seed].ExcursionScore
                : seedExcursion;
            for (var index = seed; index < recoveryStart; index++)
            {
                var interpolation = (double)(index - seed + 1) / (burstLength + 1);
                var repaired = baselineCenter + ((postAnchor - baselineCenter) * interpolation);
                filtered[index] = new EcdCwrRoiCurveFilterPoint(
                    samples[index].RawMeanConductivity,
                    repaired,
                    EcdCwrRoiFilterState.RepairedShortBurst,
                    reportedExcursion,
                    returnScore);
            }

            seed = recoveryStart - 1;
        }
    }

    private static EcdCwrRoiCurveFilterPoint AnalyzeSample(
        IReadOnlyList<EcdCwrRoiCurveSample> samples,
        int index,
        EcdCwrRealtimeRoiDespikingOptions options,
        EcdCwrRoiNoiseModel? noiseModel,
        bool lowConfidenceSeed,
        SeedBaseline baseline)
    {
        var raw = samples[index].RawMeanConductivity;
        var (baselineCenter, baselineScale) = baseline;
        var initialExcursion = Math.Abs(raw - baselineCenter) / baselineScale;
        var excursionThreshold = lowConfidenceSeed
            ? options.ExcursionThreshold
            : options.HighConfidenceExcursionThreshold;
        if (initialExcursion < excursionThreshold)
        {
            return Raw(raw);
        }

        if (index + options.FutureConfirmationCount >= samples.Count)
        {
            return new EcdCwrRoiCurveFilterPoint(
                raw,
                baselineCenter,
                EcdCwrRoiFilterState.ProvisionalHold,
                initialExcursion,
                0.0);
        }

        // The policy checks two future samples and up to two previous samples.
        var leftCount = Math.Min(2, index);
        Span<double> shoulders = stackalloc double[leftCount + options.FutureConfirmationCount];
        var futureIsTrusted = true;
        for (var i = 0; i < leftCount; i++) shoulders[i] = samples[index - leftCount + i].RawMeanConductivity;
        for (var i = 0; i < options.FutureConfirmationCount; i++)
        {
            var next = samples[index + 1 + i];
            shoulders[leftCount + i] = next.RawMeanConductivity;
            futureIsTrusted &= next.QualityWeight >= options.LowConfidenceThreshold;
        }
        var left = shoulders[..leftCount];
        var right = shoulders[leftCount..];
        var pre = Average(left);
        var post = Average(right);
        var expected = Average(shoulders);
        var scale = RobustScale(shoulders, options, noiseModel?.Sigma ?? 0.0, out _);
        var excursion = Math.Abs(raw - expected) / scale;
        var returnScore = Math.Abs(pre - post) / scale;
        var reversesDirection = (raw - pre) * (post - raw) < 0.0;
        var persistentShoulders = HasPersistentShoulders(left, raw, right, options.PersistenceShoulderFraction);
        var isIsolated = futureIsTrusted &&
            reversesDirection &&
            !persistentShoulders &&
            excursion >= excursionThreshold &&
            returnScore <= options.ReturnThreshold;

        return new EcdCwrRoiCurveFilterPoint(
            raw,
            isIsolated ? expected : raw,
            isIsolated
                ? EcdCwrRoiFilterState.RepairedIsolated
                : EcdCwrRoiFilterState.RestoredNonIsolated,
            excursion,
            returnScore);
    }

    private readonly record struct SeedBaseline(double Center, double Scale);

    private static SeedBaseline GetBaseline(IReadOnlyList<EcdCwrRoiCurveSample> samples, int index,
        EcdCwrRealtimeRoiDespikingOptions options, double noiseFloor)
    {
        var limit = Math.Min(index, options.BaselineSampleCount);
        Span<double> values = limit <= 128 ? stackalloc double[limit] : new double[limit];
        var count = 0;
        for (var prior = index - 1; prior >= 0 && count < limit; prior--)
            if (samples[prior].QualityWeight >= options.LowConfidenceThreshold)
                values[count++] = samples[prior].RawMeanConductivity;

        if (count == 0) return default;
        var scale = RobustScale(values[..count], options, noiseFloor, out var center);
        return new(center, scale);
    }

    private static double Average(ReadOnlySpan<double> values)
    {
        var sum = 0.0;
        foreach (var value in values) sum += value;
        return sum / values.Length;
    }

    private static bool IsLowConfidenceSeed(
        IReadOnlyList<EcdCwrRoiCurveSample> samples,
        int index,
        EcdCwrRealtimeRoiDespikingOptions options)
    {
        var quality = samples[index].QualityWeight;
        if (quality < options.LowConfidenceThreshold)
        {
            return true;
        }

        var start = Math.Max(0, index - options.QualityBaselineSampleCount);
        var length = index - start;
        if (length < 3) return false;
        Span<double> trusted = length <= 128 ? stackalloc double[length] : new double[length];
        var count = 0;
        for (var i = start; i < index; i++)
            if (samples[i].QualityWeight >= options.LowConfidenceThreshold)
                trusted[count++] = samples[i].QualityWeight;
        return count >= 3 && Median(trusted[..count]) - quality >= options.RelativeQualityDropThreshold;
    }

    private static bool HasPersistentShoulders(
        ReadOnlySpan<double> left,
        double center,
        ReadOnlySpan<double> right,
        double minimumFraction)
    {
        var outerBaseline = 0.5 * (left[0] + right[^1]);
        var centerDelta = center - outerBaseline;
        var centerMagnitude = Math.Abs(centerDelta);
        if (centerMagnitude <= double.Epsilon)
        {
            return false;
        }

        var leftDelta = left[^1] - outerBaseline;
        var rightDelta = right[0] - outerBaseline;
        return Math.Sign(leftDelta) == Math.Sign(centerDelta) &&
            Math.Sign(rightDelta) == Math.Sign(centerDelta) &&
            Math.Min(Math.Abs(leftDelta), Math.Abs(rightDelta)) >= minimumFraction * centerMagnitude;
    }

    private static double RobustScale(ReadOnlySpan<double> values,
        EcdCwrRealtimeRoiDespikingOptions options, double externalScaleFloor, out double median)
    {
        Span<double> scratch = values.Length <= 128 ? stackalloc double[values.Length] : new double[values.Length];
        values.CopyTo(scratch);
        median = Median(scratch);
        var relativeScaleFloor = externalScaleFloor;
        if (externalScaleFloor <= 0.0)
        {
            for (var i = 0; i < values.Length; i++) scratch[i] = Math.Abs(values[i]);
            relativeScaleFloor = options.RelativeScaleFloor * Median(scratch);
        }
        for (var i = 0; i < values.Length; i++) scratch[i] = Math.Abs(values[i] - median);
        var mad = Median(scratch);
        return Math.Max(Math.Max(options.AbsoluteScaleFloor, externalScaleFloor),
            Math.Max(relativeScaleFloor, 1.4826 * mad));
    }

    private static double Median(Span<double> values)
    {
        values.Sort();
        var middle = values.Length / 2;
        return values.Length % 2 == 0
            ? 0.5 * (values[middle - 1] + values[middle])
            : values[middle];
    }

    private static EcdCwrRoiCurveFilterPoint Raw(double value)
    {
        return new EcdCwrRoiCurveFilterPoint(
            value,
            value,
            EcdCwrRoiFilterState.Raw,
            0.0,
            0.0);
    }

    private static void ValidateOptions(EcdCwrRealtimeRoiDespikingOptions options)
    {
        if (!double.IsFinite(options.LowConfidenceThreshold) ||
            options.LowConfidenceThreshold <= 0.0 ||
            options.LowConfidenceThreshold > 1.0 ||
            !double.IsFinite(options.AbsoluteScaleFloor) ||
            options.AbsoluteScaleFloor <= 0.0 ||
            !double.IsFinite(options.RelativeScaleFloor) ||
            options.RelativeScaleFloor <= 0.0 ||
            !double.IsFinite(options.ExcursionThreshold) ||
            options.ExcursionThreshold <= 0.0 ||
            !double.IsFinite(options.HighConfidenceExcursionThreshold) ||
            options.HighConfidenceExcursionThreshold <= options.ExcursionThreshold ||
            !double.IsFinite(options.ReturnThreshold) ||
            options.ReturnThreshold < 0.0 ||
            !double.IsFinite(options.PersistenceShoulderFraction) ||
            options.PersistenceShoulderFraction < 0.0 ||
            options.PersistenceShoulderFraction > 1.0 ||
            options.BaselineSampleCount <= 0 ||
            options.FutureConfirmationCount != 2 ||
            options.QualityBaselineSampleCount < 3 ||
            !double.IsFinite(options.RelativeQualityDropThreshold) ||
            options.RelativeQualityDropThreshold <= 0.0 ||
            options.RelativeQualityDropThreshold >= 1.0 ||
            !double.IsFinite(options.BurstSeedExcursionThreshold) ||
            options.BurstSeedExcursionThreshold <= 0.0 ||
            !double.IsFinite(options.BurstRecoveryThreshold) ||
            options.BurstRecoveryThreshold <= 0.0 ||
            options.BurstMaximumLength <= 0 ||
            options.BurstRecoverySampleCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Realtime ROI despiking options are outside their valid ranges.");
        }
    }

    private static void ValidateNoiseModel(EcdCwrRoiNoiseModel? noiseModel)
    {
        if (noiseModel is not null &&
            (!double.IsFinite(noiseModel.Center) ||
             !double.IsFinite(noiseModel.Sigma) ||
             noiseModel.Sigma <= 0.0 ||
             !double.IsFinite(noiseModel.SigmaMultiplier) ||
             noiseModel.SigmaMultiplier <= 0.0 ||
             noiseModel.SampleCount <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(noiseModel));
        }
    }
}
