namespace EitHost.Core.Reconstruction.Neural;

public sealed record NeuralCalibrationSetup(double AcrylicDiameterMm, double MetalDiameterMm,
    double MetalWallMm, double BackgroundSigmaSm, double NormalizedContact = 0.01,
    double PositionToleranceMm = 1, bool FullHeightColumnsConfirmed = false,
    bool GeometryConfirmed = false);

public sealed record NeuralCalibrationStep(string Id, string Kind, string Role,
    string Label, CalibrationTarget? Target);

/// <summary>One prospective protocol shared by capture, illustration and the training manifest.</summary>
public static class NeuralCalibrationProtocol
{
    public const string Method = "device_simulation_adaptation_v2";
    public const int StageCount = 14;

    public static NeuralCalibrationStep[] Create(NeuralDeviceProfile profile, NeuralCalibrationSetup setup)
    {
        var radius = profile.TankDiameterMm / 2;
        if (!double.IsFinite(radius) || radius <= 0 || profile.Geometry is < 0 or > 5)
            throw new ArgumentException("请先选择有效的测量几何。");
        if (!double.IsFinite(setup.AcrylicDiameterMm) || !double.IsFinite(setup.MetalDiameterMm)
            || setup.AcrylicDiameterMm <= 0 || setup.MetalDiameterMm <= 0
            || !double.IsFinite(setup.MetalWallMm) || setup.MetalWallMm < 0
            || setup.MetalWallMm >= setup.MetalDiameterMm / 2)
            throw new ArgumentException("请填写柱体外径；实心金属的壁厚填 0，铜管壁厚须小于半径。");
        if (!double.IsFinite(setup.BackgroundSigmaSm) || setup.BackgroundSigmaSm is < 1e-4 or > 0.03)
            throw new ArgumentException("背景水电导率须为 0.0001～0.03 S/m；超出当前仿真范围需另建模型。");
        if (!double.IsFinite(setup.NormalizedContact) || setup.NormalizedContact is < 0.003 or > 0.03)
            throw new ArgumentException("归一化接触参数须为 0.003～0.03，这是仿真假设而非实测值。");
        if (!double.IsFinite(setup.PositionToleranceMm) || setup.PositionToleranceMm is <= 0 or > 3)
            throw new ArgumentException("摆放容差须为 0～3 mm（不含 0）。");
        if (0.6 * radius + Math.Max(setup.AcrylicDiameterMm, setup.MetalDiameterMm) / 2
            + setup.PositionToleranceMm >= radius)
            throw new ArgumentException("柱体过大，无法按固定位置摆放并保持离壁间隙。");
        var result = new List<NeuralCalibrationStep>
        {
            new("empty-start", "empty", "fit", "空桶基线（水体保留）", null)
        };
        foreach (var (kind, material, diameter) in new[]
        {
            ("acrylic", "亚克力柱", setup.AcrylicDiameterMm),
            ("metal", "金属导体", setup.MetalDiameterMm)
        })
        {
            foreach (var (id, label, x, y) in new[]
            {
                ("center", "桶心", 0.0, 0.0), ("north", "上方", 0.0, 0.45),
                ("east", "右方", 0.45, 0.0), ("south", "下方", 0.0, -0.45),
                ("west", "左方", -0.45, 0.0)
            })
                result.Add(new($"{kind}-{id}", kind, "fit", $"{material} · {label}",
                    new(x * radius, y * radius, diameter)));
            var q = 0.6 * radius / Math.Sqrt(2) * (kind == "acrylic" ? 1 : -1);
            result.Add(new($"{kind}-holdout", kind, "holdout", $"{material} · 独立留出位置",
                new(q, q, diameter)));
        }
        result.Add(new("empty-end", "empty", "holdout", "移除目标 · 空桶复核", null));
        return result.ToArray();
    }

    public static void ValidateForCapture(NeuralDeviceProfile profile, NeuralCalibrationSetup setup)
    {
        _ = Create(profile, setup);
        if (!setup.FullHeightColumnsConfirmed || !setup.GeometryConfirmed)
            throw new ArgumentException("请确认柱体贯穿水深、桶体与电极几何符合所选模型。");
    }
}
