using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EitHost.Core.Reconstruction.Neural;
using EitHost.App.Localization;

namespace EitHost.App;

internal sealed class NeuralAdaptationWindow : Window
{
    private readonly NeuralBackendService backend;
    private readonly string identity;
    private readonly Func<bool> isActive;
    private readonly Func<bool> isDeviceActive;
    private readonly Func<bool>? isCurrentDevice;
    internal string DeviceIdentity => identity;
    internal bool IsBusy => job is not null || backend.Calibration.IsCapturing;
    private readonly ComboBox architecture = new();
    private readonly ComboBox geometry = new();
    private readonly ComboBox component = new();
    private readonly TextBox distro = new();
    private readonly TextBox repository = new();
    private readonly TextBox checkpoint = new();
    private readonly TextBox diameter = new();
    private readonly TextBox electrode = new();
    private readonly TextBox frequency = new();
    private readonly TextBox duration = new() { Text = "30" };
    private readonly TextBox acrylicDiameter = new() { Text = "15" };
    private readonly TextBox metalDiameter = new() { Text = "15.5" };
    private readonly TextBox metalWall = new() { Text = "0.5" };
    private readonly TextBox sigma = new();
    private readonly TextBox contact = new() { Text = "0.01" };
    private readonly TextBox tolerance = new() { Text = "1" };
    private readonly TextBox steps = new() { Text = "200" };
    private readonly CheckBox fullHeight = new() { Content = "柱体竖直贯穿水深；每次仅放一种目标", Margin = new(0, 8, 0, 6) };
    private readonly CheckBox geometryConfirmed = new() { Content = "已核对下述桶体、电极和水深条件", Margin = new(0, 4, 0, 6) };
    private readonly CheckBox placed = new() { Content = "已按示意图摆放，中心误差不超过设定容差", Margin = new(0, 8, 0, 4) };
    private readonly TextBlock geometryHint = Paragraph("");
    private readonly ComboBox position = new() { MinHeight = 30 };
    private readonly NeuralPlacementView diagram = new() { Height = 380, MinWidth = 340 };
    private readonly TextBlock placementHint = Paragraph("");
    private readonly TextBlock status = Paragraph("");
    private readonly TextBlock captureStatus = Paragraph("");
    private readonly Button capture = new() { Content = "采集当前步骤", Padding = new(10, 6, 10, 6), Margin = new(0, 6, 0, 8) };
    private readonly Button activate = new() { Content = "启用通过验证的适配权重", IsEnabled = false };
    private readonly StackPanel settings = new() { Margin = new(14) };
    private readonly StackPanel setupPanel = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly TabControl tabs = new();
    private CancellationTokenSource? job;
    private string? candidate;
    private NeuralDeviceProfile? candidateProfile;
    private NeuralCalibrationStep[] plan = [];
    private int lastCompleted = -1;
    private bool refreshing;
    private readonly WindowLanguageController language;

    internal NeuralAdaptationWindow(NeuralBackendService backend, string identity, string title,
        Func<bool> isActive, string selectedArchitecture, Func<bool>? isDeviceActive = null, Func<bool>? isCurrentDevice = null)
    {
        this.backend = backend; this.identity = identity; this.isActive = isActive;
        this.isDeviceActive = isDeviceActive ?? isActive;
        this.isCurrentDevice = isCurrentDevice;
        Title = "神经网络与设备适配 · " + title;
        Width = 1040; Height = 860; MinWidth = 900; MinHeight = 700; FontSize = 14;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        foreach (var check in new[] { fullHeight, geometryConfirmed, placed })
            check.Content = new TextBlock { Text = (string)check.Content, TextWrapping = TextWrapping.Wrap,
                MaxWidth = check == placed ? 520 : 265 };
        var root = new DockPanel { Margin = new(20) };
        var footer = new StackPanel();
        footer.Children.Add(Button("取消后台任务 / 当前采集段", () =>
        {
            job?.Cancel(); backend.Calibration.CancelStage(); placed.IsChecked = false;
        }));
        footer.Children.Add(new ScrollViewer { Content = status, MaxHeight = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);

        settings.Children.Add(Paragraph("分别选择轻量 WCCN 或适配残差 U-Net。预训练权重只读；当前设备的适配权重单独保存。模型设置应在停止采集后修改。"));
        architecture.ItemsSource = new[] { "轻量 WCCN · 快速成像 · 47,298 参数", "深层残差 U-Net · 质量优先 · 4,368,258 参数" };
        geometry.ItemsSource = new[] { "原 100 mm 单层模型", "51.5 mm 单层模型", "94 mm 单层水桶", "94 mm 双层（二维近似）", "94 mm 双层 · 下平面（三维算子）", "94 mm 双层 · 上平面（三维算子）" };
        component.ItemsSource = new[] { "实部", "虚部" };
        Field(settings, "网络结构", architecture); Field(settings, "测量几何 / 电极平面", geometry);
        Field(settings, "桶内径（mm）", diameter); Field(settings, "电极周向宽度（mm）", electrode);
        Field(settings, "采集频率（Hz，现有权重域为 1 / 3 / 10 kHz）", frequency);
        Field(settings, "图像显示分量（两分量均保留）", component);
        Field(settings, "权重 WSL 路径（留空使用作者预训练权重）", checkpoint);
        var connection = new StackPanel { Margin = new(0, 6, 0, 6) };
        Field(connection, "WSL 发行版", distro); Field(connection, "EIT 网络项目的 WSL 路径", repository);
        settings.Children.Add(new Expander { Header = "后端连接设置", Content = connection, Margin = new(0, 8, 0, 6) });
        settings.Children.Add(Button("检查模型并保存设备设置", () => _ = CheckAndSaveAsync()));
        settings.Children.Add(Button("恢复并启用作者预训练权重", () => _ = CheckAndSaveAsync(restorePretrained: true)));
        settings.Children.Add(Paragraph("两套作者预训练权重作为固定初始化基准。微调结果另存新文件；恢复预训练不会删除已有适配权重或报告。"));
        settings.Children.Add(Paragraph("输出为无量纲复导纳对比，不是 S/m。物理运行环境负责提供宿主规范网格；模型保留原训练时的物理算子。更换桶、电极结构或未覆盖的频率需要准备匹配算子和权重。"));
        AddTab("模型设置", settings);

        var calibration = new Grid { Margin = new(14) };
        calibration.ColumnDefinitions.Add(new() { Width = new GridLength(290) });
        calibration.ColumnDefinitions.Add(new() { Width = new GridLength(22) });
        calibration.ColumnDefinitions.Add(new());
        setupPanel.Children.Add(Paragraph("固定 14 步：空桶；两种材料各 5 个标定位置和 1 个留出位置；最后空桶复核。全过程保持同一设备、频率、水体和参考。"));
        Field(setupPanel, "每段有效采集时间（10～300 秒；至少 24 个合格块）", duration);
        Field(setupPanel, "亚克力柱外径（mm）", acrylicDiameter);
        Field(setupPanel, "金属外径（mm）", metalDiameter);
        Field(setupPanel, "金属壁厚（mm；实心填 0，铜管内充水）", metalWall);
        Field(setupPanel, "背景水电导率（S/m；须填写测量或已知值）", sigma);
        Field(setupPanel, "摆放中心容差（mm）", tolerance);
        var assumptions = new StackPanel();
        Field(assumptions, "归一化接触参数（仿真假设，默认 0.01）", contact);
        setupPanel.Children.Add(new Expander { Header = "仿真假设", Content = assumptions });
        setupPanel.Children.Add(fullHeight); setupPanel.Children.Add(geometryConfirmed);
        setupPanel.Children.Add(geometryHint);
        calibration.Children.Add(setupPanel);
        var guide = new StackPanel();
        Field(guide, "摆放步骤（可预览；采集须按顺序）", position);
        guide.Children.Add(diagram); guide.Children.Add(placementHint); guide.Children.Add(placed);
        capture.Click += (_, _) => StartStage();
        guide.Children.Add(capture); guide.Children.Add(captureStatus);
        guide.Children.Add(Button("显示待采集位置", () => SelectNext()));
        guide.Children.Add(Button("新建整组标定（已保存文件保留）", () =>
        {
            if (job is not null) return;
            backend.Calibration.Reset(); lastCompleted = -1; RefreshPlan(); Tick();
        }));
        Grid.SetColumn(guide, 2); calibration.Children.Add(guide);
        AddTab("固定位置标定", calibration);

        var training = new StackPanel { Margin = new(14) };
        training.Children.Add(Paragraph("实测标定 → 设备误差估计 → PyEIDORS 多场景仿真 → 全网络小幅微调 → 独立位置复核。"));
        training.Children.Add(Paragraph("实测用于估计复数测量的等效幅相偏差和噪声。主体训练使用带真值的仿真样本，并混合原有仿真样本、约束预训练参数漂移。两种网络均更新全部可学习参数，物理算子保持固定。"));
        training.Children.Add(Paragraph("每次从作者预训练权重开始，生成当前几何的 128 个训练与 32 个验证场景。仿真可能需要数分钟；下方显示进度，可随时取消。两种网络的权重分别保存。"));
        Field(training, "微调更新次数（建议先用 200）", steps);
        training.Children.Add(Paragraph("完成 14 步后停止采集。两个留出位置和最后空桶不参与误差拟合、训练或选权重，仅在最终候选上复核。复核衡量定位、背景伪影和极性，不声称具有实测像素真值。"));
        training.Children.Add(Paragraph("适配权重以标定空桶为输入基准。后续启动仍须锁定空桶参考；新参考与标定基准偏差过大时须重新标定。更换水体、频率、接线、桶体或测量设置后重新适配。"));
        training.Children.Add(Button("保存标定并开始仿真适配", () => _ = AdaptAsync()));
        activate.Margin = new(0, 12, 0, 6); activate.Padding = new(10, 6, 10, 6);
        activate.Click += (_, _) =>
        {
            if (candidate is null || candidateProfile is null) return;
            var current = ReadProfile();
            if (current with { Checkpoint = candidateProfile.Checkpoint } != candidateProfile)
            { status.Text = "模型设置已改变，请重新进行适配。"; return; }
            checkpoint.Text = candidate; tabs.SelectedIndex = 0; _ = CheckAndSaveAsync();
        };
        training.Children.Add(activate);
        AddTab("仿真适配与验证", training);
        root.Children.Add(tabs); Content = root;

        var profile = backend.GetProfile(identity, selectedArchitecture);
        architecture.SelectedIndex = profile.Architecture == "resunet" ? 1 : 0;
        ApplyProfile(profile);
        if (backend.Calibration.CapturedProfile is { } captured && captured.DeviceIdentity == identity
            && backend.Calibration.CapturedSetup is { } previous)
        {
            ApplyProfile(captured with { Architecture = profile.Architecture, Checkpoint = profile.Checkpoint, Component = profile.Component });
            acrylicDiameter.Text = Format(previous.AcrylicDiameterMm); metalDiameter.Text = Format(previous.MetalDiameterMm);
            metalWall.Text = Format(previous.MetalWallMm); sigma.Text = Format(previous.BackgroundSigmaSm);
            tolerance.Text = Format(previous.PositionToleranceMm); contact.Text = Format(previous.NormalizedContact);
            fullHeight.IsChecked = previous.FullHeightColumnsConfirmed; geometryConfirmed.IsChecked = previous.GeometryConfirmed;
        }
        distro.Text = backend.Settings.Distro; repository.Text = backend.Settings.Repository;
        geometry.SelectionChanged += (_, _) =>
        {
            if (refreshing) return;
            diameter.Text = geometry.SelectedIndex switch { 0 => "100", 1 => "51.5", _ => "94" };
            electrode.Text = geometry.SelectedIndex == 1 ? "2.5" : "5";
            InvalidateCandidate(); RefreshPlan();
        };
        architecture.SelectionChanged += (_, _) =>
        {
            if (refreshing) return;
            var selected = backend.GetProfile(identity, architecture.SelectedIndex == 1 ? "resunet" : "wccn");
            if (backend.Calibration.CapturedProfile is null) ApplyProfile(selected);
            else checkpoint.Text = selected.Checkpoint;
            InvalidateCandidate(); RefreshPlan();
        };
        foreach (var field in new[] { diameter, electrode, frequency, acrylicDiameter, metalDiameter, metalWall, sigma, contact, tolerance })
            field.TextChanged += (_, _) => { InvalidateCandidate(); RefreshPlan(); };
        position.SelectionChanged += (_, _) => { placed.IsChecked = false; DrawPlacement(); };
        language = new WindowLanguageController(this); language.SetLanguage(UiLanguageContext.Current);
        RefreshPlan(); Tick();
        timer.Tick += (_, _) => Tick(); timer.Start();
        Closed += (_, _) => { timer.Stop(); language.Dispose(); job?.Cancel(); backend.Calibration.CancelStage(); };
    }

    private void ApplyProfile(NeuralDeviceProfile profile)
    {
        refreshing = true;
        geometry.SelectedIndex = profile.Geometry; component.SelectedIndex = profile.Component == "imaginary" ? 1 : 0;
        diameter.Text = Format(profile.TankDiameterMm); electrode.Text = Format(profile.ElectrodeWidthMm);
        frequency.Text = Format(profile.FrequencyHz); checkpoint.Text = profile.Checkpoint;
        refreshing = false;
    }

    private void AddTab(string title, UIElement content) => tabs.Items.Add(new TabItem
    { Header = title, Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });

    private NeuralDeviceProfile ReadProfile() => new(identity,
        architecture.SelectedIndex == 1 ? "resunet" : "wccn", checkpoint.Text.Trim(), geometry.SelectedIndex,
        Number(diameter), Number(electrode), Number(frequency), component.SelectedIndex == 1 ? "imaginary" : "real");

    private NeuralCalibrationSetup ReadSetup(bool preview = false) => new(Number(acrylicDiameter), Number(metalDiameter),
        Number(metalWall), preview && string.IsNullOrWhiteSpace(sigma.Text) ? 0.01 : Number(sigma),
        Number(contact), Number(tolerance), fullHeight.IsChecked == true, geometryConfirmed.IsChecked == true);

    private void RefreshPlan()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            var profile = ReadProfile();
            plan = NeuralCalibrationProtocol.Create(profile, ReadSetup(preview: true));
            position.ItemsSource = plan.Select((s, i) => $"{i + 1:00} / 14  {s.Label}").ToArray();
            geometryHint.Text = profile.Geometry >= 4
                ? "三维预设：水深 85 mm；环距 32.5 mm；下环距底 32.5 mm；电极高度 5.5 mm；上下同号对齐。其余几何不适用。"
                : "二维预设：圆桶、16 电极、柱体贯穿水深。明显的三维效应需选择匹配三维模型。";
            SelectNext();
        }
        catch (Exception ex) { plan = []; position.ItemsSource = null; placementHint.Text = ex.Message; capture.IsEnabled = false; }
        finally { refreshing = false; }
    }

    private void SelectNext()
    {
        if (plan.Length == 0) return;
        position.SelectedIndex = Math.Min(backend.Calibration.CompletedStages, plan.Length - 1);
        DrawPlacement();
    }

    private void DrawPlacement()
    {
        if (position.SelectedIndex < 0 || position.SelectedIndex >= plan.Length) return;
        var current = plan[position.SelectedIndex];
        diagram.SetPlacement(ReadProfile(), ReadSetup(preview: true), current);
        var role = current.Role == "holdout" ? "独立留出：不参与误差拟合、训练或权重选择。" : "标定位置：用于估计当前设备误差。";
        var placement = current.Target is { } target
            ? $"仅放当前目标：中心 x = {target.Xmm:F2} mm，y = {target.Ymm:F2} mm；外径 {target.DiameterMm:G} mm。"
            : "移除全部目标，水体与电极保持不变。";
        placementHint.Text = placement + "\n" + role + "\n俯视图：1 号电极朝上，5 号在左；x 向右、y 向上。屏幕非 1:1，按坐标用尺或定位架摆放。\n灰点为固定位置；A*、M*为留出位置；圆盘为当前目标，虚线为摆放容差。";
    }

    private void Tick()
    {
        captureStatus.Text = backend.Calibration.Status;
        var completed = backend.Calibration.CompletedStages;
        if (completed != lastCompleted) { lastCompleted = completed; placed.IsChecked = false; SelectNext(); }
        setupPanel.IsEnabled = job is null && backend.Calibration.CapturedProfile is null;
        settings.IsEnabled = job is null && !backend.Calibration.IsCapturing;
        foreach (var control in new Control[] { geometry, diameter, electrode, frequency })
            control.IsEnabled = backend.Calibration.CapturedProfile is null;
        position.IsEnabled = job is null && !backend.Calibration.IsCapturing;
        capture.IsEnabled = job is null && !backend.Calibration.IsCapturing && completed < plan.Length
            && position.SelectedIndex == completed && placed.IsChecked == true;
        if (language.CurrentLanguage != UiLanguageContext.Current) language.SetLanguage(UiLanguageContext.Current);
    }

    private void StartStage()
    {
        try
        {
            if (job is not null) throw new InvalidOperationException("请等待后台任务完成。");
            if (!isDeviceActive()) throw new InvalidOperationException("请先在主窗口启动当前设备采集并锁定空桶参考。");
            if (placed.IsChecked != true || position.SelectedIndex != backend.Calibration.CompletedStages)
                throw new InvalidOperationException("请确认已按待采集步骤摆放目标。");
            backend.Calibration.Begin(identity, plan[position.SelectedIndex].Id, Number(duration), ReadProfile(), ReadSetup());
            InvalidateCandidate(); placed.IsChecked = false; Tick();
        }
        catch (Exception ex) { status.Text = ex.Message; }
    }

    private void InvalidateCandidate() { candidate = null; candidateProfile = null; activate.IsEnabled = false; }

    private async Task CheckAndSaveAsync(bool restorePretrained = false)
    {
        if (job is not null) { status.Text = "后台任务仍在运行。"; return; }
        using var cancellation = new CancellationTokenSource(); job = cancellation;
        try
        {
            if (isActive()) throw new InvalidOperationException("请停止采集后再修改模型设置。");
            EnsureCurrentDevice();
            var profile = ReadProfile();
            if (restorePretrained) profile = profile with { Checkpoint = "" };
            var runtime = new NeuralRuntimeSettings(distro.Text.Trim(), repository.Text.Trim());
            status.Text = "正在加载模型并检查复数推理接口…";
            using var inspector = new NeuralWorkerClient(runtime);
            var result = await inspector.CallAsync(new { action = "inspect", profile }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            EnsureCurrentDevice();
            if (isActive()) throw new InvalidOperationException("检查期间已启动采集，设置未应用；请停止采集后重试。");
            backend.SaveProfile(runtime, profile);
            if (restorePretrained)
            {
                checkpoint.Text = "";
                status.Text = "已恢复并启用作者预训练权重；已有适配权重和报告保留。\n权重：" + result.GetProperty("checkpoint").GetString();
            }
            else status.Text = $"已保存当前设备设置；{result.GetProperty("parameters").GetInt32():N0} 参数。\n权重：{result.GetProperty("checkpoint").GetString()}";
            status.Text += $"\nWSL · {runtime.Distro} · {runtime.Repository}";
        }
        catch (OperationCanceledException) { status.Text = "已取消，当前模型设置保持不变。"; }
        catch (Exception ex) { status.Text = ex.Message; }
        finally { job = null; Tick(); }
    }

    private void EnsureCurrentDevice()
    {
        if (isCurrentDevice?.Invoke() == false)
            throw new InvalidOperationException("设备或成像模式已切换，请重新打开权重设置。");
    }

    private async Task AdaptAsync()
    {
        if (job is not null) { status.Text = "后台任务仍在运行。"; return; }
        using var cancellation = new CancellationTokenSource(); job = cancellation; InvalidateCandidate();
        try
        {
            if (isActive()) throw new InvalidOperationException("标定完成后请先停止采集，再开始微调。");
            var profile = ReadProfile(); var setup = ReadSetup();
            var updateValue = Number(steps);
            if (updateValue != Math.Truncate(updateValue) || updateValue is < 1 or > 2000)
                throw new ArgumentException("微调更新次数须为 1～2000 的整数。");
            var manifest = await Task.Run(() => backend.Calibration.Save(backend.CalibrationDirectory, profile, setup), cancellation.Token);
            if (isActive()) throw new InvalidOperationException("保存期间采集已启动，请停止采集后再微调。");
            status.Text = "正在准备设备误差估计与仿真适配；原权重保持不变。\n采集清单：" + manifest;
            var progress = new Progress<string>(message => { if (job == cancellation) status.Text = message; });
            var result = await backend.AdaptAsync(manifest, profile, (int)updateValue, cancellation.Token, progress);
            if (result.GetProperty("eligible").GetBoolean())
            {
                candidate = result.GetProperty("checkpoint").GetString(); candidateProfile = profile; activate.IsEnabled = true;
                status.Text = $"候选通过仿真保留与独立位置复核。参与微调：{result.GetProperty("trainable_parameters").GetInt32():N0} 参数。\n尚未启用；报告：{result.GetProperty("report").GetString()}";
            }
            else status.Text = "本次候选未通过全部复核，继续使用原权重。\n原因：" +
                result.GetProperty("reason").GetString() + "\n报告：" + result.GetProperty("report").GetString();
        }
        catch (OperationCanceledException) { status.Text = "微调已取消，原权重和已保存采集清单保留。"; }
        catch (Exception ex) { status.Text = ex.Message; }
        finally { job = null; Tick(); }
    }

    private static double Number(TextBox field) => double.TryParse(field.Text, NumberStyles.Float,
        CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
        ? value : throw new ArgumentException("请输入有效数字，小数点使用句点。");
    private static string Format(double value) => value.ToString("G", CultureInfo.InvariantCulture);
    private static TextBlock Paragraph(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };
    private static void Field(Panel parent, string label, Control control)
    {
        parent.Children.Add(new TextBlock { Text = label, Margin = new(0, 5, 0, 3), TextWrapping = TextWrapping.Wrap });
        control.Margin = new(0, 0, 0, 3); control.MinHeight = 28; parent.Children.Add(control);
    }
    private static Button Button(string label, Action action)
    {
        var button = new Button { Content = label, Margin = new(0, 6, 0, 0), Padding = new(10, 6, 10, 6) };
        button.Click += (_, _) => action(); return button;
    }
}
