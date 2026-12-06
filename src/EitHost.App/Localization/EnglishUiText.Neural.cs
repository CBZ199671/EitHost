namespace EitHost.App.Localization;

internal static partial class EnglishUiText
{
    private static readonly IReadOnlyDictionary<string, string> NeuralExact = new Dictionary<string, string>
    {
        ["采集和解调继续，正在等待正式复数参考。参考数据备齐后，可点击“建立参考并开始曲线”。"] = "Acquisition and demodulation continue while the complex reference is prepared. When reference data is ready, click Create Reference & Start Curves.",
        ["采集和解调继续，正在等待合格复数测量；信号恢复后自动成像。"] = "Acquisition and demodulation continue while waiting for qualified complex measurements; imaging resumes when the signal recovers.",
        ["等待正式复数参考"] = "Waiting for a formal complex reference",
        ["等待复数参考"] = "Waiting for a complex reference",
        ["采集和解调继续，正在等待复数参考。参考数据备齐后，可点击“建立参考并开始曲线”。"] = "Acquisition and demodulation continue while the complex reference is prepared. When reference data is ready, click Create Reference & Start Curves.",
        ["等待合格复数测量"] = "Waiting for qualified complex measurements",
        ["求解方法类别"] = "Reconstruction approach",
        ["传统物理方法"] = "Physics-based methods",
        ["复值神经网络"] = "Complex-valued neural networks",
        ["轻量 WCCN · 快速成像"] = "Lightweight WCCN · fast imaging",
        ["深层残差 U-Net · 质量优先"] = "Deep residual U-Net · quality first",
        ["轻量 WCCN · 快速成像 · 47,298 参数"] = "Lightweight WCCN · fast imaging · 47,298 parameters",
        ["深层残差 U-Net · 质量优先 · 4,368,258 参数"] = "Deep residual U-Net · quality first · 4,368,258 parameters",
        ["神经网络权重与设备适配…"] = "Neural weights and device adaptation…",
        ["物理运行环境（规范网格）"] = "Physics runtime (canonical mesh)",
        ["模型设置"] = "Model settings",
        ["当前设备微调"] = "Device fine-tuning",
        ["网络结构"] = "Network architecture",
        ["测量几何 / 电极平面"] = "Acquisition geometry / electrode plane",
        ["原 100 mm 单层模型"] = "Original 100 mm single-plane model",
        ["51.5 mm 单层模型"] = "51.5 mm single-plane model",
        ["94 mm 单层水桶"] = "94 mm single-plane tank",
        ["94 mm 双层（二维近似）"] = "94 mm dual-plane tank (2D approximation)",
        ["94 mm 双层 · 下平面（三维算子）"] = "94 mm dual-plane tank · lower plane (3D operators)",
        ["94 mm 双层 · 上平面（三维算子）"] = "94 mm dual-plane tank · upper plane (3D operators)",
        ["桶内径（mm）"] = "Tank inner diameter (mm)",
        ["电极周向宽度（mm）"] = "Electrode circumferential width (mm)",
        ["采集频率（Hz，现有权重域为 1 / 3 / 10 kHz）"] = "Acquisition frequency (Hz; pretrained domains: 1 / 3 / 10 kHz)",
        ["图像显示分量（两分量均保留）"] = "Displayed component (both components are retained)",
        ["实部"] = "Real part",
        ["切换当前帧的图像分量。ROI 曲线沿用采集设置。"] = "Switch the displayed image component. ROI curves use the acquisition settings.",
        ["中性基线 · 尚未检出可信变化"] = "Baseline · no significant change detected",
        ["参考已建立 · 等待目标帧"] = "Reference ready · waiting for a target frame",
        ["电极诊断 · 正在建立参考"] = "Electrode check · preparing the reference",
        ["虚部"] = "Imaginary part",
        ["权重 WSL 路径（留空使用作者预训练权重）"] = "Checkpoint WSL path (blank: author's pretrained weights)",
        ["WSL 发行版"] = "WSL distribution",
        ["EIT 网络项目的 WSL 路径"] = "EIT neural project WSL path",
        ["后端连接设置"] = "Backend connection settings",
        ["检查模型并保存设备设置"] = "Check model and save device settings",
        ["恢复预训练权重路径"] = "Restore pretrained checkpoint path",
        ["每段有效采集时间（10～300 秒；至少 24 个合格块）"] = "Capture duration per stage (10–300 s; at least 24 qualified blocks)",
        ["当前柱体中心 x（mm，桶心为原点，向右为正）"] = "Target center x (mm; tank center origin, positive right)",
        ["当前柱体中心 y（mm，向上 / 1 号电极方向为正）"] = "Target center y (mm; positive up toward electrode 1)",
        ["当前柱体外径（mm）"] = "Current target outer diameter (mm)",
        ["1  空桶采集"] = "1  Capture empty tank",
        ["2  仅放入亚克力柱后采集"] = "2  Capture acrylic cylinder only",
        ["3  取出亚克力，仅放入金属后采集"] = "3  Remove acrylic; capture metal target only",
        ["新建三段采集（已保存文件保留）"] = "Start a new three-stage capture (saved files retained)",
        ["微调更新次数（建议先用 200）"] = "Fine-tuning updates (start with 200)",
        ["保存三段数据并微调"] = "Save three stages and fine-tune",
        ["启用通过验证的适配权重"] = "Activate validated adapted weights",
        ["取消后台任务 / 当前采集段"] = "Cancel background task / current capture stage",
        ["分别选择轻量 WCCN 或适配残差 U-Net。预训练权重只读；当前设备的适配权重单独保存。模型设置应在停止采集后修改。"] = "Choose lightweight WCCN or adapted residual U-Net. Pretrained weights are read-only; device-adapted weights are saved separately. Stop acquisition before changing model settings.",
        ["输出为无量纲复导纳对比，不是 S/m。物理运行环境负责提供宿主规范网格；模型保留原训练时的物理算子。更换桶、电极结构或未覆盖的频率需要准备匹配算子和权重。"] = "Output is dimensionless complex admittivity contrast, not S/m. The physics runtime supplies the host's canonical mesh; the model retains its training operators. New tanks, electrode layouts or unsupported frequencies require matching operators and weights.",
        ["先保存模型设置。在主窗口启动当前设备采集，保持空桶并锁定参考。随后依次采集三段，中途不换设备、频率或参考。放入下一种目标前先取出上一种；每段前 3 秒用于稳定。"] = "Save model settings first. Start acquisition in the main window and lock an empty-tank reference. Capture all three stages without changing device, frequency or reference. Remove the previous target before inserting the next; the first 3 seconds of each stage are settling time.",
        ["三段完成后停止采集，再开始微调。只更新网络输出头，使用空桶、目标位置与极性弱监督，并混合既有 PyEIDORS 仿真样本。留出后段采集时间和仿真验证集；这里没有实测像素真值，验证通过不代表新场景精度已得到证明。"] = "Stop acquisition after all three stages. Fine-tuning updates network output heads using empty-tank, target-location and polarity weak supervision, mixed with existing PyEIDORS simulations. Later capture windows and simulation validation data are held out. Measured pixel truth is unavailable; passing these checks does not establish accuracy on new scenes.",
        ["请保持同一设备连续采集，先在空桶状态锁定参考。"] = "Keep the same device acquiring continuously; first lock an empty-tank reference.",
        ["正在等待稳定合格数据；前 3 秒用于放置后稳定。"] = "Waiting for stable, qualified data; the first 3 seconds allow settling.",
        ["后台任务仍在运行。"] = "A background task is still running.",
        ["正在加载模型并检查复数推理接口…"] = "Loading the model and checking complex inference…",
        ["已取消，当前模型设置保持不变。"] = "Cancelled; current model settings are unchanged.",
        ["微调已取消，原权重和已保存采集清单保留。"] = "Fine-tuning cancelled; original weights and saved capture manifests are retained.",
        ["请停止采集后再修改模型设置。"] = "Stop acquisition before changing model settings.",
        ["检查期间已启动采集，设置未应用；请停止采集后重试。"] = "Acquisition started during the check; settings were not applied. Stop acquisition and retry.",
        ["请等待后台任务完成。"] = "Wait for the background task to finish.",
        ["请先在主窗口启动当前设备采集并锁定空桶参考。"] = "Start acquisition for this device in the main window and lock an empty-tank reference first.",
        ["三段完成后请先停止采集，再开始微调。"] = "Stop acquisition after the three stages before starting fine-tuning.",
        ["保存期间采集已启动，请停止采集后再微调。"] = "Acquisition started while saving. Stop it before fine-tuning.",
        ["请输入有效数字，小数点使用句点。"] = "Enter a finite number using a decimal point.",
        ["当前分段仍在采集中。"] = "The current stage is still being captured.",
        ["请依次采集空桶、仅亚克力柱、仅金属导体。"] = "Capture empty tank, acrylic only, then metal only.",
        ["每段采集时长应为 10～300 秒。"] = "Capture duration must be 10–300 seconds per stage.",
        ["请填写当前柱体的中心位置和直径。"] = "Enter the current target center and diameter.",
        ["不能将不同设备的数据用于同一次适配，请新建采集。"] = "A single adaptation cannot mix devices. Start a new capture.",
        ["采集会话、参考或频率发生变化，本段已中止；请新建三段采集。"] = "Session, reference or frequency changed; this stage was stopped. Start a new three-stage capture.",
        ["本段已取消，已完成分段保留。"] = "Current stage cancelled; completed stages retained.",
        ["已新建适配采集；请先保持空桶并锁定参考。"] = "New adaptation capture created; keep the tank empty and lock a reference first.",
        ["同一设备的三段采集完成后才能微调。"] = "Complete all three stages for the same device before fine-tuning.",
        ["采集频率与设备档案不一致。"] = "Acquisition frequency does not match the device profile.",
        ["柱体必须完整位于桶内，位置坐标以桶心为原点。"] = "The target must fit inside the tank; positions are relative to the tank center.",
        ["当前几何或频率设置与这组三段采集不一致，请恢复原设置或新建采集。"] = "Geometry or frequency does not match this capture. Restore its settings or start a new capture.",
        ["已清空适配权重路径，请检查模型并保存以恢复预训练权重。"] = "Adapted checkpoint path cleared; check and save to restore pretrained weights.",
        ["设备微调正在使用后端，请等待完成或取消微调后再开始采集。"] = "Device adaptation is using the backend. Wait or cancel it before acquisition.",
        ["请先打开神经网络权重与设备适配，检查模型并保存当前设备的网络设置。"] = "Open Neural weights and device adaptation, check the model and save this device's settings first.",
        ["本次启动后请重新检查并保存当前设备的模型设置，以确认设备配对和权重；相同 USB 位置不能证明硬件未更换。"] = "Check and save this device's model after restarting to confirm pairing and weights; the same USB location does not establish device identity.",
        ["当前设备的神经模型频率与采集频率不一致。"] = "The neural model frequency differs from this device's acquisition frequency."
    };

    private static string TranslateNeuralSegments(string text)
    {
        text = TranslateDeviceAdaptation(text);
        foreach (var pair in NeuralExact)
            text = text.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        text = System.Text.RegularExpressions.Regex.Replace(text, "^神经网络与设备适配 · ", "Neural weights and device adaptation · ");
        text = System.Text.RegularExpressions.Regex.Replace(text, "本段仅 (\\d+) 个合格块（至少 24），请重新采集本段。", "Only $1 qualified blocks (24 required); capture this stage again.");
        text = System.Text.RegularExpressions.Regex.Replace(text, "已完成 (\\d+)/3 段，保留 (\\d+) 个合格块。", "Completed $1/3 stages; retained $2 qualified blocks.");
        text = System.Text.RegularExpressions.Regex.Replace(text, "第 (\\d+)/3 段：(\\d+) 个合格块；保持当前状态。", "Stage $1/3: $2 qualified blocks; keep the current setup.");
        text = System.Text.RegularExpressions.Regex.Replace(text, "已保存当前设备设置；([^\\n]+) 参数。\\n权重：", "Device settings saved; $1 parameters.\nCheckpoint: ");
        text = text.Replace("正在微调输出头并验证保留数据；原权重保持不变。\n采集清单：", "Fine-tuning output heads and validating held-out data; original weights are unchanged.\nCapture manifest: ", StringComparison.Ordinal);
        text = text.Replace("候选通过本次保留约束。校准损失 ", "Candidate passed retention checks. Calibration loss ", StringComparison.Ordinal);
        text = text.Replace("。\n尚未启用；报告：", ".\nNot activated yet; report: ", StringComparison.Ordinal);
        return text.Replace("未找到同时改善校准目标并通过仿真保留约束的候选，继续使用原权重。\n报告：", "No candidate improved calibration while satisfying simulation retention checks; original weights remain active.\nReport: ", StringComparison.Ordinal);
    }
}
