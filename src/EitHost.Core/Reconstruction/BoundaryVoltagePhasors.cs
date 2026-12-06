using EitHost.Core.Diagnostics;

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
