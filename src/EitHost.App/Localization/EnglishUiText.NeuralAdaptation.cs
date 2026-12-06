namespace EitHost.App.Localization;

internal static partial class EnglishUiText
{
    private static readonly IReadOnlyDictionary<string, string> NeuralAdaptationExact = new Dictionary<string, string>
    {
        ["固定位置标定"] = "Fixed-position calibration",
        ["恢复并启用作者预训练权重"] = "Restore and activate author's pretrained weights",
        ["两套作者预训练权重作为固定初始化基准。微调结果另存新文件；恢复预训练不会删除已有适配权重或报告。"] = "The author's two pretrained models are fixed initialization baselines. Adapted weights are saved as new files; restoring the baseline retains all adapted weights and reports.",
        ["已恢复并启用作者预训练权重；已有适配权重和报告保留。\n权重："] = "Author's pretrained weights restored and activated; adapted weights and reports retained.\nCheckpoint: ",
        ["仿真适配与验证"] = "Simulation adaptation and validation",
        ["固定 14 步：空桶；两种材料各 5 个标定位置和 1 个留出位置；最后空桶复核。全过程保持同一设备、频率、水体和参考。"] = "14 fixed stages: empty tank; five calibration positions and one held-out position per material; final empty-tank check. Keep the same device, frequency, water and reference throughout.",
        ["亚克力柱外径（mm）"] = "Acrylic cylinder diameter (mm)",
        ["金属外径（mm）"] = "Metal outer diameter (mm)",
        ["金属壁厚（mm；实心填 0，铜管内充水）"] = "Metal wall (mm; 0 for solid, water-filled copper tube)",
        ["背景水电导率（S/m；须填写测量或已知值）"] = "Water conductivity (S/m; enter measured or known value)",
        ["摆放中心容差（mm）"] = "Target-center placement tolerance (mm)",
        ["归一化接触参数（仿真假设，默认 0.01）"] = "Normalized contact parameter (simulation assumption; default 0.01)",
        ["仿真假设"] = "Simulation assumptions",
        ["柱体竖直贯穿水深；每次仅放一种目标"] = "Vertical full-water-depth columns; one target at a time",
        ["已核对下述桶体、电极和水深条件"] = "Tank, electrodes and water depth match the conditions below",
        ["已按示意图摆放，中心误差不超过设定容差"] = "Target placed as shown, within the specified center tolerance",
        ["摆放步骤（可预览；采集须按顺序）"] = "Placement stage (preview allowed; capture in order)",
        ["采集当前步骤"] = "Capture this stage",
        ["显示待采集位置"] = "Show next capture position",
        ["新建整组标定（已保存文件保留）"] = "New calibration sequence (saved files retained)",
        ["实测标定 → 设备误差估计 → PyEIDORS 多场景仿真 → 全网络小幅微调 → 独立位置复核。"] = "Measured calibration → device mismatch estimation → PyEIDORS simulations → full-network fine-tuning → held-out position checks.",
        ["实测用于估计复数测量的等效幅相偏差和噪声。主体训练使用带真值的仿真样本，并混合原有仿真样本、约束预训练参数漂移。两种网络均更新全部可学习参数，物理算子保持固定。"] = "Measurements estimate effective complex gain/phase mismatch and noise. Training uses labeled simulations, original simulation replay and a pretrained-parameter anchor. Both networks update all learnable parameters; physical operators remain fixed.",
        ["每次从作者预训练权重开始，生成当前几何的 128 个训练与 32 个验证场景。仿真可能需要数分钟；下方显示进度，可随时取消。两种网络的权重分别保存。"] = "Each run starts from the author's pretrained weights, using 128 training and 32 validation scenes for the current geometry. Simulation may take several minutes; progress is shown below and cancellation is available. Weights are saved separately for each network.",
        ["完成 14 步后停止采集。两个留出位置和最后空桶不参与误差拟合、训练或选权重，仅在最终候选上复核。复核衡量定位、背景伪影和极性，不声称具有实测像素真值。"] = "Stop acquisition after all 14 stages. The two held-out positions and final empty tank are excluded from fitting, training and checkpoint selection. Final checks assess localization, background artifacts and polarity; measured pixel truth is unavailable.",
        ["适配权重以标定空桶为输入基准。后续启动仍须锁定空桶参考；新参考与标定基准偏差过大时须重新标定。更换水体、频率、接线、桶体或测量设置后重新适配。"] = "Adapted weights use the calibration empty tank as input baseline. Lock an empty-tank reference on later runs; recalibrate if it differs too much. Re-adapt after changing water, frequency, wiring, tank or acquisition settings.",
        ["保存标定并开始仿真适配"] = "Save calibration and start simulation adaptation",
        ["三维预设：水深 85 mm；环距 32.5 mm；下环距底 32.5 mm；电极高度 5.5 mm；上下同号对齐。其余几何不适用。"] = "3D preset: water depth 85 mm; ring spacing 32.5 mm; lower ring 32.5 mm above bottom; electrode height 5.5 mm; matching electrodes vertically aligned. Other geometries are unsupported.",
        ["二维预设：圆桶、16 电极、柱体贯穿水深。明显的三维效应需选择匹配三维模型。"] = "2D preset: circular tank, 16 electrodes, full-depth columns. Significant 3D effects require a matching 3D model.",
        ["独立留出：不参与误差拟合、训练或权重选择。"] = "Held out: excluded from error fitting, training and checkpoint selection.",
        ["标定位置：用于估计当前设备误差。"] = "Calibration position: used to estimate device mismatch.",
        ["移除全部目标，水体与电极保持不变。"] = "Remove all targets; keep water and electrodes unchanged.",
        ["俯视图：1 号电极朝上，5 号在左；x 向右、y 向上。屏幕非 1:1，按坐标用尺或定位架摆放。"] = "Top view: electrode 1 up, 5 left; +x right, +y up. Display is not 1:1; use the coordinates with a ruler or jig.",
        ["灰点为固定位置；A*、M*为留出位置；圆盘为当前目标，虚线为摆放容差。"] = "Gray dots: fixed positions; A*/M*: holdouts; disk: current target; dashed circle: placement tolerance.",
        ["先配置固定位置标定，再保持空桶并锁定参考。"] = "Configure fixed-position calibration, then lock an empty-tank reference.",
        ["请先选择有效的测量几何。"] = "Select a valid acquisition geometry first.",
        ["请填写柱体外径；实心金属的壁厚填 0，铜管壁厚须小于半径。"] = "Enter target diameters; use wall 0 for solid metal, or a tube wall smaller than its radius.",
        ["背景水电导率须为 0.0001～0.03 S/m；超出当前仿真范围需另建模型。"] = "Water conductivity must be 0.0001–0.03 S/m; values outside this simulation range need another model.",
        ["归一化接触参数须为 0.003～0.03，这是仿真假设而非实测值。"] = "Normalized contact must be 0.003–0.03; this is a simulation assumption, not a measured value.",
        ["摆放容差须为 0～3 mm（不含 0）。"] = "Placement tolerance must be greater than 0 and at most 3 mm.",
        ["柱体过大，无法按固定位置摆放并保持离壁间隙。"] = "The target is too large for the fixed positions and required wall clearance.",
        ["请确认柱体贯穿水深、桶体与电极几何符合所选模型。"] = "Confirm full-depth columns and tank/electrode geometry matching the selected model.",
        ["会话或参考已改变，请新建整组标定。"] = "Session or reference changed; start a new calibration sequence.",
        ["请按固定位置向导顺序采集，不能跳过留出位置。"] = "Follow the fixed-position order; held-out stages cannot be skipped.",
        ["采集会话、参考或频率发生变化，请新建整组标定。"] = "Session, reference or frequency changed; start a new calibration sequence.",
        ["采集频率与设备档案不一致，请新建整组标定。"] = "Acquisition frequency differs from the profile; start a new calibration sequence.",
        ["完成同一设备的全部固定位置标定后才能微调。"] = "Complete all fixed-position stages for the same device before fine-tuning.",
        ["几何、频率或标定物设置已改变，请恢复原设置或新建整组标定。"] = "Geometry, frequency or target settings changed; restore them or start a new sequence.",
        ["请确认已按待采集步骤摆放目标。"] = "Confirm placement for the next required capture stage.",
        ["模型设置已改变，请重新进行适配。"] = "Model settings changed; run adaptation again.",
        ["标定完成后请先停止采集，再开始微调。"] = "Stop acquisition after calibration before fine-tuning.",
        ["微调更新次数须为 1～2000 的整数。"] = "Fine-tuning updates must be an integer from 1 to 2000.",
        ["正在准备设备误差估计与仿真适配；原权重保持不变。\n采集清单："] = "Preparing device mismatch estimation and simulation adaptation; original weights retained.\nCapture manifest: ",
        ["本次候选未通过全部复核，继续使用原权重。\n原因："] = "Candidate did not pass all checks; original weights remain active.\nReason: ",
        ["空桶基线（水体保留）"] = "Empty baseline (water retained)",
        ["移除目标 · 空桶复核"] = "Remove target · empty-tank check",
        ["独立留出位置"] = "Held-out position",
        ["亚克力柱 · 桶心"] = "Acrylic · center", ["亚克力柱 · 上方"] = "Acrylic · north",
        ["亚克力柱 · 右方"] = "Acrylic · east", ["亚克力柱 · 下方"] = "Acrylic · south",
        ["亚克力柱 · 左方"] = "Acrylic · west", ["亚克力柱 · "] = "Acrylic · ",
        ["金属导体 · 桶心"] = "Metal · center", ["金属导体 · 上方"] = "Metal · north",
        ["金属导体 · 右方"] = "Metal · east", ["金属导体 · 下方"] = "Metal · south",
        ["金属导体 · 左方"] = "Metal · west", ["金属导体 · "] = "Metal · "
    };

    private static string TranslateDeviceAdaptation(string text)
    {
        foreach (var pair in NeuralAdaptationExact) text = text.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(text,
            "仅放当前目标：中心 x = ([^，]+)，y = ([^；]+)；外径 ([^。]+)。",
            "Current target only: center x = $1, y = $2; diameter $3.");
        text = System.Text.RegularExpressions.Regex.Replace(text,
            "已完成 (\\d+)/(\\d+) 段，保留 (\\d+) 个合格块。", "Completed $1/$2 stages; retained $3 qualified blocks.");
        text = System.Text.RegularExpressions.Regex.Replace(text,
            "第 (\\d+)/(\\d+) 段：(\\d+) 个合格块；保持当前状态。", "Stage $1/$2: $3 qualified blocks; keep the setup unchanged.");
        text = text.Replace("PyEIDORS 标定响应：", "PyEIDORS calibration response: ", StringComparison.Ordinal)
            .Replace("PyEIDORS 训练场景：", "PyEIDORS training scene: ", StringComparison.Ordinal)
            .Replace("PyEIDORS 验证场景：", "PyEIDORS validation scene: ", StringComparison.Ordinal)
            .Replace("全网络微调：", "Full-network fine-tuning: ", StringComparison.Ordinal)
            .Replace("；仿真验证损失 ", "; simulation validation loss ", StringComparison.Ordinal)
            .Replace("；原域保留 ", "; original-domain retention ", StringComparison.Ordinal)
            .Replace("正在最终复核独立位置：", "Final held-out position check: ", StringComparison.Ordinal)
            .Replace("候选通过仿真保留与独立位置复核。参与微调：", "Candidate passed retention and held-out position checks. Trainable: ", StringComparison.Ordinal)
            .Replace(" 参数。\n尚未启用；报告：", " parameters.\nNot activated yet; report: ", StringComparison.Ordinal);
        return text;
    }
}
