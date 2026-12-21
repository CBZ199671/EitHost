using EitHost.Core.Diagnostics;
using EitHost.Core.Demodulation;

namespace EitHost.Core.Reconstruction;

public record BoundaryVoltagePhasors
{
    public BoundaryVoltagePhasors(double[] referenceReal, double[] referenceImaginary,
        double[] targetReal, double[] targetImaginary)
    {
        ReferenceReal = CopyVoltage(referenceReal);
        ReferenceImaginary = CopyVoltage(referenceImaginary);
        TargetReal = CopyVoltage(targetReal);
        TargetImaginary = CopyVoltage(targetImaginary);
    }

    public double[] ReferenceReal { get; }
    public double[] ReferenceImaginary { get; }
    public double[] TargetReal { get; }
    public double[] TargetImaginary { get; }

    // Partial physics reconstruction is permitted only for observations that
    // passed the normal support and angular coverage tests. Padding is confined
    // to excluded channels and cannot contribute to the weighted inverse.
    public static BoundaryVoltagePhasors? FromTrustedPartial(
        DemodulatedObservationAggregate? partial,
        EcdCwrDegradedDemodulationSelection selection,
        double[]? referenceReal, double[]? referenceImaginary,
        IReadOnlyList<double> processedAmplitude, PhysicsPhaseCalibration? phaseCalibration = null) =>
        FromPartialMeasurements(TrustedPartialMeasurements.From(partial), selection,
            referenceReal, referenceImaginary, processedAmplitude, phaseCalibration);

    internal static BoundaryVoltagePhasors? FromPartialMeasurements(
        TrustedPartialMeasurements? partial, EcdCwrDegradedDemodulationSelection selection,
        double[]? referenceReal, double[]? referenceImaginary,
        IReadOnlyList<double> processedAmplitude, PhysicsPhaseCalibration? phaseCalibration = null)
    {
        if (partial is not { Amplitudes.Length: 208, Real.Length: 208, Imaginary.Length: 208, Counts.Length: 208 } ||
            !selection.CanReconstruct ||
            selection.MeasurementWeight208.Length != 208 || referenceReal is not { Length: 208 } ||
            referenceImaginary is not { Length: 208 } || processedAmplitude.Count != 208)
            return null;

        var real = partial.Real.ToArray();
        var imaginary = partial.Imaginary.ToArray();
        var counts = partial.Counts;
        var amplitudes = partial.Amplitudes.ToArray();
        var processed = processedAmplitude.ToArray();
        var effective = 0;
        for (var i = 0; i < real.Length; i++)
        {
            var weight = selection.MeasurementWeight208[i];
            if (weight == 0)
            {
                real[i] = referenceReal[i];
                imaginary[i] = referenceImaginary[i];
                amplitudes[i] = processed[i] = 0;
                continue;
            }

            if (!double.IsFinite(weight) || weight is < 0 or > 1 || counts[i] <= 0 ||
                !double.IsFinite(real[i]) || !double.IsFinite(imaginary[i]) ||
                (real[i] == 0 && imaginary[i] == 0) ||
                !double.IsFinite(amplitudes[i]) || amplitudes[i] <= 0 ||
                !double.IsFinite(processed[i]) || processed[i] <= 0) return null;
            if (weight >= EcdCwrDegradedDemodulationSelector.MinimumEffectiveWeight) effective++;
        }

        return effective >= EcdCwrDegradedDemodulationSelector.MinimumEffectiveMeasurementCount
            ? ForPhysics(referenceReal, referenceImaginary, real, imaginary, amplitudes, processed, phaseCalibration)
            : null;
    }

    // Apply the same amplitude normalization and temporal repairs as the selected
    // center block, preserving each observed phase. A zero phasor has no phase.
    public static BoundaryVoltagePhasors ForPhysics(double[] referenceReal, double[] referenceImaginary,
        double[] targetReal, double[] targetImaginary, IReadOnlyList<double> measuredAmplitude,
        IReadOnlyList<double> processedAmplitude, PhysicsPhaseCalibration? phaseCalibration = null)
    {
        var voltages = new BoundaryVoltagePhasors(referenceReal, referenceImaginary, targetReal, targetImaginary);
        phaseCalibration?.Validate();
        if (measuredAmplitude.Count != targetReal.Length || processedAmplitude.Count != targetReal.Length)
            throw new ArgumentException("复值目标与幅值处理结果必须包含相同的 208 个通道。");
        for (var i = 0; i < voltages.TargetReal.Length; i++)
        {
            if (!double.IsFinite(measuredAmplitude[i]) || !double.IsFinite(processedAmplitude[i]) ||
                measuredAmplitude[i] < 0 || processedAmplitude[i] < 0)
                throw new ArgumentException("复值目标的幅值必须是有限非负数。");
            var scale = measuredAmplitude[i] > 0 ? processedAmplitude[i] / measuredAmplitude[i] : 1;
            voltages.TargetReal[i] *= scale;
            voltages.TargetImaginary[i] *= scale;
            if (phaseCalibration is not null)
            {
                var (sin, cos) = Math.SinCos(phaseCalibration.OffsetDegrees[i] * Math.PI / 180);
                (voltages.ReferenceReal[i], voltages.ReferenceImaginary[i]) =
                    (cos * referenceReal[i] + sin * referenceImaginary[i], cos * referenceImaginary[i] - sin * referenceReal[i]);
                var re = voltages.TargetReal[i];
                var im = voltages.TargetImaginary[i];
                (voltages.TargetReal[i], voltages.TargetImaginary[i]) = (cos * re + sin * im, cos * im - sin * re);
                if (!double.IsFinite(voltages.ReferenceReal[i]) || !double.IsFinite(voltages.ReferenceImaginary[i]))
                    throw new ArgumentException("复值参考相位校正超出数值范围。");
            }
            if (!double.IsFinite(voltages.TargetReal[i]) || !double.IsFinite(voltages.TargetImaginary[i]))
                throw new ArgumentException("复值目标的幅值换算超出数值范围。");
        }
        return voltages;
    }

    private static double[] CopyVoltage(double[] vector)
    {
        if (vector.Length != RealtimeReconstructionRequest.BoundaryVoltageCount || vector.Any(v => !double.IsFinite(v)))
            throw new ArgumentException("复值重构需要完整、有限的 208 点参考和测量相量。");
        return (double[])vector.Clone();
    }
}
