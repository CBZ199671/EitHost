using System.Windows;
using System.Windows.Controls;
using EitHost.App.Localization;
using EitHost.App.ViewModels;
using EitHost.Core.Reconstruction.Neural;

namespace EitHost.App;

internal sealed class Pseudo3dNeuralWindow : Window
{
    private readonly NeuralBackendService backend;
    private readonly Func<bool> stillCurrent;
    private readonly string lowerIdentity;
    private readonly string upperIdentity;
    private readonly string[] labels;
    private readonly ComboBox architecture = new();
    private readonly ComboBox geometry = new();
    private readonly ComboBox component = new();
    private readonly TextBox lowerPath = new();
    private readonly TextBox upperPath = new();
    private readonly TextBox distro = new();
    private readonly TextBox repository = new();
    private readonly StackPanel fields = new();
    private readonly TextBlock status = Paragraph("");
    private readonly Button save = new() { Padding = new(16, 7, 16, 7), IsDefault = true };
    private CancellationTokenSource? job;

    internal NeuralPseudo3dPair? ConfirmedPair { get; private set; }

    internal Pseudo3dNeuralWindow(NeuralBackendService backend, PairingSummaryItem lower, PairingSummaryItem upper,
        string selectedArchitecture, bool starting, Func<bool> stillCurrent)
    {
        this.backend = backend;
        this.stillCurrent = stillCurrent;
        lowerIdentity = ApplicationCoordinatorViewModel.NeuralIdentity(lower);
        upperIdentity = ApplicationCoordinatorViewModel.NeuralIdentity(upper);
        labels = [DeviceLabel("下层设备", lower), DeviceLabel("上层设备", upper)];
        Title = "伪三维 · 上下层神经网络权重";
        Width = 720; Height = 720; MinWidth = 540; MinHeight = 450; FontSize = 14;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new(20) };
        var footer = new StackPanel { Margin = new(0, 10, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", Padding = new(16, 7, 16, 7), Margin = new(8, 0, 0, 0), IsCancel = true };
        save.Content = starting ? "检查两层并开始采集" : "检查并启用两层权重";
        save.Click += async (_, _) => await CheckAsync();
        buttons.Children.Add(save); buttons.Children.Add(cancel);
        footer.Children.Add(new ScrollViewer { Content = status, MaxHeight = 95, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        fields.Children.Add(Paragraph("两层共用下层的网络架构和 10 kHz 频率。请核对上下层接线，权重路径留空时使用所选网络的作者预训练权重。单设备权重设置单独保留。"));
        architecture.ItemsSource = new[] { "轻量 WCCN · 快速成像", "深层残差 U-Net · 质量优先" };
        architecture.SelectedIndex = selectedArchitecture == "resunet" ? 1 : 0;
        architecture.IsEnabled = !starting;
        geometry.ItemsSource = new[] { "94 mm 双层 · 下平面和上平面分别使用三维算子", "94 mm 双层（二维近似）" };
        component.ItemsSource = new[] { "实部", "虚部" };
        Field(fields, "网络结构", architecture);
        Field(fields, "测量几何 / 电极平面", geometry);
        Field(fields, "图像显示分量（两分量均保留）", component);
        Field(fields, labels[0], lowerPath);
        Field(fields, labels[1], upperPath);
        var connection = new StackPanel();
        distro.Text = backend.Settings.Distro;
        repository.Text = backend.Settings.Repository;
        Field(connection, "WSL 发行版", distro);
        Field(connection, "EIT 网络项目的 WSL 路径", repository);
        fields.Children.Add(new Expander { Header = "后端连接设置", Content = connection, Margin = new(0, 6, 0, 6) });
        LoadPair();
        architecture.SelectionChanged += (_, _) => LoadPair();
        var language = new WindowLanguageController(this);
        language.SetLanguage(UiLanguageContext.Current);
        Closed += (_, _) => { job?.Cancel(); language.Dispose(); };
    }

    private static string DeviceLabel(string layer, PairingSummaryItem device) =>
        $"{layer} · {device.Title} · USB2070 #{device.Pairing.Usb2070DeviceNumber} · {device.Pairing.DdsSerialCandidate.PortName}";

    private string Architecture => architecture.SelectedIndex == 1 ? "resunet" : "wccn";

    private void LoadPair()
    {
        var pair = backend.GetPseudo3dPair(lowerIdentity, upperIdentity, Architecture);
        geometry.SelectedIndex = pair.Lower.Geometry == 3 ? 1 : 0;
        component.SelectedIndex = pair.Lower.Component == "imaginary" ? 1 : 0;
        lowerPath.Text = pair.Lower.Checkpoint;
        upperPath.Text = pair.Upper.Checkpoint;
        status.Text = "";
    }

    internal NeuralPseudo3dPair ReadPair()
    {
        var pair = backend.GetPseudo3dPair(lowerIdentity, upperIdentity, Architecture);
        var part = component.SelectedIndex == 1 ? "imaginary" : "real";
        return new(pair.Lower with { Geometry = geometry.SelectedIndex == 1 ? 3 : 4, Component = part, Checkpoint = lowerPath.Text.Trim() },
            pair.Upper with { Geometry = geometry.SelectedIndex == 1 ? 3 : 5, Component = part, Checkpoint = upperPath.Text.Trim() });
    }

    private async Task CheckAsync()
    {
        if (job is not null) return;
        using var cancellation = new CancellationTokenSource();
        job = cancellation;
        fields.IsEnabled = save.IsEnabled = false;
        var layer = "";
        try
        {
            var pair = ReadPair();
            var settings = new NeuralRuntimeSettings(distro.Text.Trim(), repository.Text.Trim());
            using var inspector = settings == backend.Settings ? null : new NeuralWorkerClient(settings);
            for (var slot = 0; slot < 2; slot++)
            {
                layer = labels[slot] + " · " + Architecture;
                status.Text = layer + "\n正在加载模型并检查复数推理接口…";
                var profile = pair.ForSlot(slot);
                if (inspector is null) await backend.InspectAsync(profile, cancellation.Token);
                else await inspector.CallAsync(new { action = "inspect", profile }, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
            }
            layer = "";
            if (!stillCurrent()) throw new InvalidOperationException("设备或成像模式已切换，请重新打开权重设置。");
            backend.SavePseudo3dPair(settings, pair);
            ConfirmedPair = pair;
            DialogResult = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { status.Text = (layer.Length == 0 ? "" : layer + "\n") + ex.Message; }
        finally { job = null; fields.IsEnabled = save.IsEnabled = true; }
    }

    private static TextBlock Paragraph(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) };

    private static void Field(Panel parent, string label, Control control)
    {
        parent.Children.Add(Paragraph(label));
        control.MinHeight = 30;
        control.Margin = new(0, 0, 0, 10);
        parent.Children.Add(control);
    }
}
