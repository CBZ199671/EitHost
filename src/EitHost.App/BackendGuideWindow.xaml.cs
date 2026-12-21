using System.Diagnostics;
using System.IO;
using System.Windows;

namespace EitHost.App;

public partial class BackendGuideWindow : Window
{
    private readonly string root;
    private bool english = true;

    internal BackendGuideWindow(string selectedPath, bool canSelect)
    {
        InitializeComponent();
        root = selectedPath;
        OpenGuide.IsEnabled = !string.IsNullOrWhiteSpace(root);
        ChoosePackage.IsEnabled = canSelect;
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        SetText();
    }

    private void SwitchLanguage_Click(object sender, RoutedEventArgs e)
    {
        english = !english;
        SetText();
    }

    private void SetText()
    {
        SwitchLanguage.Content = T("English", "中文");
        Title = T("PyEIDORS 使用指南", "PyEIDORS guide");
        Heading.Text = T("连接成像后端", "Connect an imaging backend");
        InstallTitle.Text = T("01   分别安装或解压", "01   Install or extract separately");
        InstallText.Text = T(
            "运行两个安装程序，或分别完整解压。选择含 pyeidors.backend.json 的 PyEIDORS 目录。默认安装位于 %LOCALAPPDATA%\\Programs\\PyEIDORS-1.5。Windows CPU 版无需另装 Python、WSL 或 Docker。",
            "Run both installers or extract both ZIPs. Choose the folder with pyeidors.backend.json, usually %LOCALAPPDATA%\\Programs\\PyEIDORS-1.5. Windows CPU needs no separate Python, Docker or WSL.");
        SelectTitle.Text = T("02   选择并验证后端", "02   Select and verify a backend");
        SelectText.Text = T(
            "点击下方“选择后端目录”，或在实时成像的“物理运行环境”选择 Windows CPU。首次自检通过后自动保存。使用 docker-pyeidors-1.5 时需先启动 Docker。旧 WSL 后端请选择其 Linux 安装根目录。",
            "Use Select backend folder below or choose Windows CPU in real-time settings. The Windows selection is saved after self-test. Start Docker for docker-pyeidors-1.5. For an older WSL worker select its Linux installation folder.");
        DemoTitle.Text = T("03   无硬件也能体验成像", "03   Try imaging without hardware");
        DemoText.Text = T(
            "在 PyEIDORS.exe 中重构第 549 轮。默认用稳定三邻域插值，选择“原始单元”可复核数值。仅在比对历史五层时勾选“复现旧插值”。切换后端前请先结束采集。",
            "Reconstruct round 549 in PyEIDORS.exe. Stable three-site Kriging is the default. Choose Raw cells to inspect values or Legacy Kriging for the historical five layers. Stop acquisition before switching.");
        SelectedTitle.Text = T("当前目录", "Current folder");
        SelectedPath.Text = string.IsNullOrWhiteSpace(root) ? T("尚未选择后端", "No backend selected") : root;
        CloseGuide.Content = T("关闭", "Close");
        OpenGuide.Content = T("打开随包手册", "Package guide");
        ChoosePackage.Content = T("选择后端目录…", "Select backend folder…");
    }

    private string T(string zh, string en) => english ? en : zh;

    private void ChoosePackage_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OpenGuide_Click(object sender, RoutedEventArgs e)
    {
        // Opening the built-in guide must never wake WSL or probe a network path.
        // Only the user's explicit button click may access the selected package.
        try
        {
            foreach (var name in english ? new[] { "manual.html", "start.html" } : new[] { "manual.zh-CN.html", "start.html", "manual.html" })
            {
                var path = Path.Combine(root, "docs", name);
                if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                    continue;
                using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }
            MessageBox.Show(this, T("此目录未找到离线手册。请检查安装目录，旧版后端可参考随包 README。",
                "No offline guide found. Check the selected folder or see the README of an older package."), Title);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
