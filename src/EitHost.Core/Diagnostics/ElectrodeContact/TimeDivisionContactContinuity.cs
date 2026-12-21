using EitHost.Core.Acquisition;
using EitHost.Core.Reconstruction;

namespace EitHost.Core.Diagnostics.ElectrodeContact;

/// <summary>
/// A reference-relative contact alarm is not itself a zero boundary voltage.
/// Keep the alarm, but permit a low-confidence physical image during a continuous
/// field change. Each instance belongs to one layer. No prior voltage is used
/// as an inverse input, and a hard fault cannot start or renew continuity.
/// </summary>
public sealed class TimeDivisionContactContinuity
{
    public const string Policy = "tdm-contact-continuity-v1";
    public const string PreviewSummary = "接触信号整体偏移 · 本轮测量连续，保留低置信度重构，仅供观察";
    public static bool IsPreview(ElectrodeContactDiagnosticResult? result) =>
        result is { SystemLevel: true } && result.WeightPolicyVersion.EndsWith("+" + Policy, StringComparison.Ordinal);

    private const int RequiredHistory = 3;
    private static readonly ElectrodeContactMonitorOptions Limits = new();
    private readonly double[] previousReal = new double[256];
    private readonly double[] previousImaginary = new double[256];
    private Pseudo3dAcquisitionStamp? previousStamp;
    private int previousEpoch;
    private int history;

    public ElectrodeContactDiagnosticResult? Resolve(
        ElectrodeContactDiagnosticResult? contact, int epoch, Pseudo3dAcquisitionStamp? stamp,
        bool highQuality, double[]? real, double[]? imaginary, double[]? referencePrecision)
    {
        if (!highQuality || epoch <= 0 || stamp is not { Qualified: true } ||
            contact is not { ReferenceInvalidated: false, RedLikeElectrodeCount: 0,
                RuntimeEvidence: { EvidenceDHardFaultCount: 0, SaturationRatio: 0 } evidence } ||
            contact.MultiFaultConsensus is { SystemLevelTriggered: true } ||
            contact.MultiFaultConsensus?.Confirmed.Contains(true) == true ||
            real is not { Length: 256 } || imaginary is not { Length: 256 } ||
            referencePrecision is not { Length: 208 } ||
            referencePrecision.Any(w => !double.IsFinite(w) || w is <= 0 or > 1))
        {
            Reset();
            return contact;
        }

        var continuous = previousEpoch == epoch &&
            Pseudo3dTimeDivisionContract.AreConsecutiveAcquisitions(previousStamp, stamp) &&
            IsContinuous(real, imaginary);
        if (!continuous) history = 0;

        if (!contact.SystemLevel)
        {
            // Only an already-established, spatially varying field with no
            // masked electrodes can qualify. Never lift an individual mask.
            if (!contact.PhysicalFieldGuardApplied ||
                contact.RetainedMedianRelativeChange < Limits.PhysicalFieldMedianRelativeThreshold ||
                contact.RetainedP90RelativeChange - contact.RetainedMedianRelativeChange < Limits.PhysicalFieldP90MedianSpreadThreshold ||
                Math.Max(evidence.RawContact48MedianZ, evidence.RawDriveMedianZ) < Limits.CandidateZThreshold ||
                contact.MeasurementWeight208.Length != 208 || contact.MeasurementWeight208.Any(w => w != 1))
            {
                Reset();
                return contact;
            }
            history = Math.Min(RequiredHistory, history + 1);
        }
        else
        {
            if (history < RequiredHistory || !evidence.RawGlobalSentinelTriggered ||
                contact.MeasurementWeight208.Length != 208 ||
                // Older diagnostics used a zero sentinel. New ones distinguish
                // global drift (all channels eligible) from local exclusions.
                !(contact.MeasurementWeight208.All(w => w == 1) || contact.MeasurementWeight208.All(w => w == 0)))
            {
                Reset();
                return contact;
            }

            // The 48 drive/contact values are excluded from the 208 measurements.
            // Use the measured reference precision for the 208 independent channels.
            // The same min cap is applied after despiking, so it is not squared.
            // State, confidence and raw diagnostic evidence stay intact.
            contact = contact with
            {
                MeasurementWeight208 = referencePrecision.ToArray(),
                WeightPolicyVersion = $"{contact.WeightPolicyVersion}+{Policy}",
                Summary = PreviewSummary
            };
        }

        previousStamp = stamp;
        previousEpoch = epoch;
        real.CopyTo(previousReal, 0);
        imaginary.CopyTo(previousImaginary, 0);
        return contact;
    }

    private void Reset()
    {
        history = 0;
        previousStamp = null;
    }

    private bool IsContinuous(double[] real, double[] imaginary)
    {
        // Relative complex RMS keeps phase jumps visible. Evaluate the 48 contact
        // channels separately so a change in one drive cannot hide in the 208.
        double contactEnergy = 0, contactStep = 0, fieldEnergy = 0, fieldStep = 0;
        for (var row = 0; row < 16; row++)
        {
            double rowEnergy = 0, rowStep = 0;
            for (var col = 0; col < 16; col++)
            {
                var k = row * 16 + col;
                var energy = Square(previousReal[k]) + Square(previousImaginary[k]);
                var step = Square(real[k] - previousReal[k]) + Square(imaginary[k] - previousImaginary[k]);
                if (!double.IsFinite(energy) || !double.IsFinite(step)) return false;
                if (col is 0 or 1 or 15)
                {
                    rowEnergy += energy;
                    rowStep += step;
                }
                else
                {
                    fieldEnergy += energy;
                    fieldStep += step;
                }
            }
            if (rowEnergy <= 0 || rowStep > rowEnergy * Square(Limits.CandidateZThreshold * Limits.RelativeNoiseFloor))
                return false;
            contactEnergy += rowEnergy;
            contactStep += rowStep;
        }

        return contactStep <= contactEnergy * Square(Limits.RelativeNoiseFloor) &&
            fieldEnergy > 0 && fieldStep <= fieldEnergy * Square(Limits.CandidateZThreshold * Limits.RelativeNoiseFloor);
    }

    private static double Square(double value) => value * value;
}
