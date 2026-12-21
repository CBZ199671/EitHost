using EitHost.Core.Demodulation;

namespace EitHost.Core.Diagnostics.ElectrodeContact;

/// <summary>
/// Diagnostic confidence, usable measurements and eligibility for quantitative analysis
/// are independent. Never feed an alarm's all-zero mask into an inverse solver.
/// </summary>
public static class ContactImagingPolicy
{
    public const string Version = "contact-observation-v3";
    public const string SystemAlarm = "contact_system";
    public const string Recovered = "contact_recovered";
    public const string MaskedStartup = "contact_startup";
    public const string LocalAlarm = "contact_electrode";
    public const string Saturation = "contact_saturation";
    public const string Watch = "contact_watch";
    public const string Missing = "no_measurement";
    public const string ReconstructionFailed = "reconstruction_failed";
    public const string ReconstructionTimeout = "reconstruction_timeout";
    public const string GlobalSpike = "temporal_global_spike";

    public static bool IsGap(string? flag) =>
        flag is Missing or ReconstructionFailed or ReconstructionTimeout or GlobalSpike;
    public const string Partial = "demod_partial";
    public const string DemodChanged = "demod_state_changed";
    public const string DiagnosticUnavailable = "diagnostic_unavailable";

    // The global detector compares the 48 contact voltages to the reference.
    // A threshold crossing there does not invalidate all 208 retained channels.
    // Keep the current localized evidence even if the display state is SystemLevel.
    internal static bool[] LocalExclusions(ElectrodeContactState[] states,
        ElectrodeEvidenceKind[]? kinds, bool[]? confirmed)
    {
        var excluded = new bool[16];
        for (var e = 0; e < excluded.Length; e++)
            excluded[e] = states[e] is ElectrodeContactState.Red or ElectrodeContactState.DarkRed ||
                kinds is { Length: 16 } && (kinds[e] & ElectrodeEvidenceKind.Saturation) != 0 ||
                confirmed is { Length: 16 } && confirmed[e];
        return excluded;
    }

    internal static double[] SystemWeights(ElectrodeContactState[] states,
        ElectrodeEvidenceKind[]? kinds, bool[]? confirmed) =>
        ExcludeElectrodes(LocalExclusions(states, kinds, confirmed));

    public static bool RequiresCoverage(string? flag) =>
        flag == SystemAlarm || flag?.StartsWith(SystemAlarm + ":", StringComparison.Ordinal) == true ||
        flag?.StartsWith(Saturation + ":", StringComparison.Ordinal) == true;

    internal static double[]? RecordedExclusions(string? flag) =>
        RecordedMask(flag, SystemAlarm) ?? RecordedMask(flag, Saturation);

    // Keep a legacy diagnostic's all-zero sentinel distinct from a real mask.
    // Never revive an excluded channel, or an unlocalized hardware fault.
    public static ElectrodeContactDiagnosticResult? Resolve(
        ElectrodeContactDiagnosticResult? contact, bool complete, double[] target,
        double[]? real, double[]? imaginary, double[]? precision)
    {
        if (contact is not { SystemLevel: true, MeasurementWeight208.Length: 208,
            States.Length: 16, RuntimeEvidence: { } evidence } || !complete ||
            target.Length != 208 || real is not { Length: 256 } || imaginary is not { Length: 256 } ||
            precision is not { Length: 208 } || TimeDivisionContactContinuity.IsPreview(contact))
            return contact;

        var saturated = contact.CandidateEvidenceKinds?.Any(k => (k & ElectrodeEvidenceKind.Saturation) != 0) == true ||
            contact.States.Contains(ElectrodeContactState.DarkRed);
        if ((evidence.EvidenceDHardFaultCount > 0 || evidence.SaturationRatio > 0) && !saturated)
            return contact;

        var weights = SystemWeights(contact.States, contact.CandidateEvidenceKinds, contact.MultiFaultConsensus?.Confirmed);
        var legacySentinel = contact.MeasurementWeight208.All(w => w == 0);
        for (var k = 0; k < weights.Length; k++)
        {
            var full = k / 13 * 16 + 2 + k % 13;
            if (!double.IsFinite(target[k]) || !double.IsFinite(real[full]) || !double.IsFinite(imaginary[full]))
                return contact;
            var cap = legacySentinel ? 1d : contact.MeasurementWeight208[k];
            if (target[k] <= 0 || (real[full] == 0 && imaginary[full] == 0) ||
                !double.IsFinite(cap) || cap is <= 0 or > 1 ||
                !double.IsFinite(precision[k]) || precision[k] is <= 0 or > 1)
                weights[k] = 0;
            else
                weights[k] = Math.Min(weights[k], Math.Min(cap, precision[k]));
        }

        if (legacySentinel && !HasUsableSignal(target, weights, requireCoverage: true)) return contact;
        var policy = contact.WeightPolicyVersion.EndsWith("+" + Version, StringComparison.Ordinal)
            ? contact.WeightPolicyVersion : $"{contact.WeightPolicyVersion}+{Version}";
        return contact with
        {
            MeasurementWeight208 = weights,
            WeightPolicyVersion = policy,
            Summary = $"{Describe(Flag(contact))} · 保留 {weights.Count(w => w > 0)}/208 路测量，低置信度"
        };
    }

    // A startup reference is only defined outside its original fault set. Allow
    // additional confirmed exclusions to come and go without widening that domain.
    public static EcdCwrStartupDegradedReference? StartupForFrame(
        EcdCwrStartupDegradedReference? original, ElectrodeContactDiagnosticResult? contact)
    {
        if (original is null || contact is null || contact.States.Length != 16) return original;
        var safety = contact.PreReferenceConsensus?.SafetyMask ?? contact.PreReferenceConsensus?.Confirmed;
        var faults = original.FaultSet.ToArray();
        var changed = false;
        for (var i = 0; i < faults.Length; i++)
        {
            if (faults[i] || !(contact.States[i] is ElectrodeContactState.Red or ElectrodeContactState.DarkRed ||
                safety is { Length: 16 } && safety[i] ||
                contact.CandidateEvidenceKinds is { Length: 16 } kinds &&
                    (kinds[i] & ElectrodeEvidenceKind.Saturation) != 0)) continue;
            faults[i] = true;
            changed = true;
        }
        if (!changed) return original;

        var numbers = Enumerable.Range(1, 16).Where(e => faults[e - 1]).ToArray();
        var weights = ExcludeElectrodes(faults);
        for (var i = 0; i < weights.Length; i++)
            weights[i] = Math.Min(weights[i], original.MeasurementWeight208[i]);
        return original with
        {
            FaultSet = faults,
            FaultElectrodes = numbers,
            MeasurementWeight208 = weights,
            ImageQualityCap = Math.Min(original.ImageQualityCap, 0.65 * weights.Count(w => w > 0) / 208),
            WeightPolicyVersion = $"{original.WeightPolicyVersion}+{Version}:{string.Join('+', numbers)}"
        };
    }

    public static bool HasUsableSignal(IReadOnlyList<double> amplitude, IReadOnlyList<double>? weights,
        IReadOnlyList<double>? precision = null, IReadOnlyList<double>? real = null,
        IReadOnlyList<double>? imaginary = null, bool requireCoverage = false)
    {
        var complex = real is not null || imaginary is not null;
        if (amplitude.Count != 208 || weights is { Count: not 208 } || precision is { Count: not 208 } ||
            complex && (real is not { Count: 208 } || imaginary is not { Count: 208 }))
            return false;
        var count = 0;
        var rows = 0;
        var previousRow = -1;
        for (var i = 0; i < amplitude.Count; i++)
        {
            if (!double.IsFinite(amplitude[i]) || amplitude[i] < 0 ||
                weights is not null && (!double.IsFinite(weights[i]) || weights[i] is < 0 or > 1) ||
                precision is not null && (!double.IsFinite(precision[i]) || precision[i] is < 0 or > 1))
                return false;
            // A magnitude and a nonzero phasor must occur on the same active channel.
            // A purely real or purely imaginary observation is valid.
            if (complex && (!double.IsFinite(real![i]) || !double.IsFinite(imaginary![i]))) return false;
            if (amplitude[i] <= 0 || complex && real![i] == 0 && imaginary![i] == 0 ||
                weights?[i] == 0 || precision?[i] == 0) continue;
            if (requireCoverage && Math.Min(weights?[i] ?? 1, precision?[i] ?? 1) <
                EcdCwrDegradedDemodulationSelector.MinimumEffectiveWeight) continue;
            count++;
            if (i / 13 == previousRow) continue;
            rows++;
            previousRow = i / 13;
        }
        return requireCoverage
            ? count >= EcdCwrDegradedDemodulationSelector.MinimumEffectiveMeasurementCount &&
                rows >= EcdCwrDegradedDemodulationSelector.MinimumTrustedStimulationCount
            : count != 0;
    }

    public static string? Flag(ElectrodeContactDiagnosticResult? diagnostic,
        EcdCwrStartupDegradedReference? startup = null)
    {
        if (startup is not null)
            return $"{MaskedStartup}:{string.Join('+', startup.FaultElectrodes)}";
        if (diagnostic is null) return null;
        if (diagnostic.SystemLevel)
        {
            var excluded = LocalExclusions(diagnostic.States, diagnostic.CandidateEvidenceKinds,
                diagnostic.MultiFaultConsensus?.Confirmed ?? diagnostic.PreReferenceConsensus?.SafetyMask);
            var numbers = Enumerable.Range(1, 16).Where(n => excluded[n - 1]);
            return excluded.Contains(true) ? $"{SystemAlarm}:{string.Join('+', numbers)}" : SystemAlarm;
        }
        if (diagnostic.States.Contains(ElectrodeContactState.DarkRed)) return WithElectrodes(Saturation, diagnostic.States);
        if (diagnostic.RedLikeElectrodeCount > 0) return WithElectrodes(LocalAlarm, diagnostic.States);
        if (diagnostic.ReferenceInvalidated) return Recovered;
        return diagnostic.States.Contains(ElectrodeContactState.Yellow)
            ? WithElectrodes(Watch, diagnostic.States) : null;
    }

    private static string WithElectrodes(string code, ElectrodeContactState[] states) =>
        code + ":" + string.Join('+', Enumerable.Range(0, states.Length)
            .Where(i => code switch
            {
                Watch => states[i] == ElectrodeContactState.Yellow,
                Saturation => states[i] == ElectrodeContactState.DarkRed,
                _ => states[i] is ElectrodeContactState.Red or ElectrodeContactState.DarkRed
            })
            .Select(i => i + 1));

    public static string? FromEvidence(string? recorded, IEnumerable<string>? states)
    {
        if (!string.IsNullOrWhiteSpace(recorded)) return recorded;
        if (states is null) return null;
        var parsed = states.Select(s => Enum.TryParse<ElectrodeContactState>(s, true, out var state)
            ? state : ElectrodeContactState.Green).ToArray();
        if (parsed.Contains(ElectrodeContactState.SystemLevel)) return SystemAlarm;
        if (parsed.Any(s => s is ElectrodeContactState.Red or ElectrodeContactState.DarkRed))
            return WithElectrodes(LocalAlarm, parsed);
        return parsed.Contains(ElectrodeContactState.Yellow) ? WithElectrodes(Watch, parsed) : null;
    }

    public static double[]? StartupWeights(string? flag) => RecordedMask(flag, MaskedStartup);

    internal static double[]? RecordedMask(string? flag, string code)
    {
        var prefix = code + ":";
        if (flag?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        var masked = new bool[16];
        foreach (var token in flag[prefix.Length..].Split('+'))
        {
            if (!int.TryParse(token, out var electrode) || electrode is < 1 or > 16)
                throw new InvalidDataException("记录中的故障电极编号无效。");
            masked[electrode - 1] = true;
        }
        return ExcludeElectrodes(masked);
    }

    internal static double[] ExcludeElectrodes(bool[] masked)
    {
        var weights = new double[208];
        for (var k = 0; k < weights.Length; k++)
        {
            var drive = k / 13;
            var sense = (drive + 2 + k % 13) % 16;
            if (!masked[drive] && !masked[(drive + 1) % 16] &&
                !masked[sense] && !masked[(sense + 1) % 16]) weights[k] = 1;
        }
        return weights;
    }

    public static string Describe(string? flag)
    {
        if (string.IsNullOrEmpty(flag)) return string.Empty;
        var parts = flag.Split(':', 2);
        var electrodes = parts.Length > 1 ? " " + parts[1].Replace("+", "、", StringComparison.Ordinal) : "";
        return parts[0] switch
        {
            SystemAlarm when parts.Length > 1 => $"接触异常 · 整体告警，关联电极{electrodes}",
            Saturation => $"采样饱和 · 关联电极{electrodes}",
            SystemAlarm => "接触异常 · 整体信号偏移",
            LocalAlarm => $"接触异常 · 电极{electrodes}",
            Watch => $"接触不稳定 · 电极{electrodes}",
            MaskedStartup => $"接触异常 · 启动时屏蔽电极{electrodes}",
            Recovered => "接触恢复 · 请复核参考",
            Missing => "无有效测量",
            ReconstructionFailed => "重构失败",
            ReconstructionTimeout => "重构超时",
            GlobalSpike => "孤立全局尖峰",
            Partial => "解调不完整",
            DemodChanged => "解调状态改变",
            DiagnosticUnavailable => "接触诊断暂不可用",
            _ => "测量质量待复核"
        };
    }
}
