using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EitHost.App.Localization;
using EitHost.App.ViewModels;
using EitHost.Core.Diagnostics;
using EitHost.Core.Reconstruction;
using Microsoft.Win32;

namespace EitHost.App;

internal partial class BucketPhaseWindow : Window
{
    private readonly ApplicationCoordinatorViewModel vm;
    private readonly ObservableCollection<BucketBracket> cases = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly WindowLanguageController language;
    private BucketPhaseCapture capture;
    private BucketRun? captureRun;
    private BucketPhaseFile? file;
    private BucketBracket? lastCaptured;
    private CancellationTokenSource? job;
    private const string Filter = "EitHost JSON (*.json)|*.json";

    internal BucketPhaseWindow(ApplicationCoordinatorViewModel vm)
    {
        InitializeComponent();
        this.vm = vm;
        capture = vm.NewBucketCapture();
        Cases.ItemsSource = cases;
        language = new WindowLanguageController(this);
        language.SetLanguage(UiLanguageContext.Current);
        InitializePhaseUi();
        Angle.TextChanged += (_, _) => ClearImages();
        foreach (var option in new[] { BracketReference, UseStandard })
        {
            option.Checked += (_, _) => ClearImages();
            option.Unchecked += (_, _) => ClearImages();
        }
        timer.Tick += (_, _) => { RefreshCapture(); RefreshPhaseInput(); };
        timer.Start();
        RefreshCase();
        RefreshCapture();
        Closed += (_, _) => { timer.Stop(); job?.Cancel(); language.Dispose(); };
    }

    private BucketBracket? Selected => Cases.SelectedItem as BucketBracket;
    private (PhaseStandard? Standard, bool Ambiguous) CurrentStandard =>
        file is not null && Selected is { } b ? file.FindStandard(b.Settings) : default;
    private static string Local(string chinese, string english) => UiLanguageContext.Current == UiLanguage.English ? english : chinese;

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = Filter };
        if (picker.ShowDialog(this) != true) return;
        try { LoadData(picker.FileName); }
        catch (Exception ex) { ResultStatus.Text = ex.Message; }
    }

    internal void LoadData(string path)
    {
        var data = BucketPhaseFile.Read(path);
        if (data.Standards.Length > 0) file = data;
        foreach (var bracket in data.Brackets)
        {
            if (!cases.Any(b => b.Source == bracket.Source && b.Settings == bracket.Settings && b.Target.UnixSeconds == bracket.Target.UnixSeconds))
                cases.Add(bracket);
        }
        if (data.Brackets.FirstOrDefault() is { } first)
            Cases.SelectedItem = cases.First(b => b.Source == first.Source && b.Settings == first.Settings && b.Target.UnixSeconds == first.Target.UnixSeconds);
        UseStandard.IsChecked = false;
        RefreshCase();
        LoadPhaseUi(data);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } selected) return;
        var picker = new SaveFileDialog { Filter = Filter, FileName = "bucket-phase.json" };
        if (picker.ShowDialog(this) != true) return;
        var temp = picker.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var data = new BucketPhaseFile(BucketPhaseFile.CurrentSchema, file?.StandardSource ?? "", file?.Standards ?? [], [selected]);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, data, JsonSerializerOptions.Web);
            File.Move(temp, picker.FileName, true);
        }
        catch (Exception ex) { ResultStatus.Text = ex.Message; }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        capture = vm.NewBucketCapture();
        captureRun = null;
        lastCaptured = null;
        RefreshCapture();
    }

    private void Capture_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var run = vm.SelectedBucketRun() ?? throw new InvalidOperationException(Local(
                "请先在所选设备上启动单频二维采集，建立正式的空水参考。", "Start single-frequency 2D acquisition and lock a water-only reference."));
            capture.Begin(run, (string)((ComboBoxItem)Material.SelectedItem).Tag, DateTimeOffset.UtcNow);
            captureRun = run;
            RefreshCapture();
        }
        catch (Exception ex) { CaptureStatus.Text = ex.Message; }
    }

    private void RefreshCapture()
    {
        var s = capture.Snapshot();
        if (s.Result is { } result && result != lastCaptured)
        {
            cases.Add(result);
            lastCaptured = result;
            Cases.SelectedItem = result;
        }
        var run = vm.SelectedBucketRun();
        var changed = captureRun is not null && captureRun != run;
        Capture.IsEnabled = run is not null && !s.Armed && !changed && s.Stage < 3;
        Material.IsEnabled = captureRun is null;
        Capture.Content = s.Stage switch
        {
            0 => Local("采集前空水", "Capture initial water"),
            1 => Local("采集放柱后", "Capture with cylinder"),
            _ => Local("采集取柱后空水", "Capture water after removal")
        };
        CaptureStatus.Text = s.Stage == 3 ? Local("本组夹测已完成。", "Bracket complete.")
            : changed ? Local("设备、会话或参考已改变，请新建夹测。", "Device, run or reference changed. Start a new bracket.")
            : run is null ? Local("等待单频二维采集和正式参考。历史夹测可直接打开。", "Waiting for 2D acquisition and a locked reference. Recorded brackets can be opened now.")
            : s.Status;
    }

    private void Case_Changed(object sender, SelectionChangedEventArgs e)
    {
        UseStandard.IsChecked = false;
        RefreshCase();
    }

    private void RefreshCase()
    {
        ClearImages();
        var b = Selected;
        Save.IsEnabled = b is not null;
        Compare.IsEnabled = b is not null && job is null;
        var (standard, ambiguous) = CurrentStandard;
        UseStandard.IsEnabled = standard?.Validated == true;
        if (!UseStandard.IsEnabled) UseStandard.IsChecked = false;
        if (ambiguous)
            StandardStatus.Text = Local("本组采集设置同时匹配多套标定。请单独载入要使用的标准件。",
                "Multiple calibrations match this acquisition setup. Load a file containing only the intended standard.");
        else if (standard is null && file is not null && b is not null)
            StandardStatus.Text = Local("已打开的标准件与本组频率或采集设置不匹配。", "The loaded standard does not match this frequency or acquisition setup.");
        else if (standard is null)
            StandardStatus.Text = Local("可打开与采集设置匹配的纯电阻及 R91 并联电容标定。", "Open matching resistor and R91 capacitor calibration data.");
        else
            StandardStatus.Text = Local(
                $"纯电阻复测 RMS {standard.ResistiveBeforeRmsDeg:F3}° → {standard.ResistiveAfterRmsDeg:F3}°，RC 留出相对误差 {standard.RcBeforeError:P2} → {standard.RcAfterError:P2}。",
                $"Resistor return RMS {standard.ResistiveBeforeRmsDeg:F3}° → {standard.ResistiveAfterRmsDeg:F3}°. Held-out RC relative error {standard.RcBeforeError:P2} → {standard.RcAfterError:P2}.");
        if (standard is { Validated: false })
            StandardStatus.Text += Local(" 标准件独立复核未通过。", " Independent standard checks failed.");
        StandardStatus.ToolTip = file?.StandardSource;
        WaterStatus.Text = "";
        if (b is null) return;
        var drift = BucketPhaseTest.CompareWater(b);
        var phase = drift.CommonDegrees?.ToString("+0.000;-0.000;0.000") ?? "—";
        var residual = drift.ResidualFraction?.ToString("P3") ?? "—";
        WaterStatus.Text = Local(
            $"前后空水相隔 {b.After.UnixSeconds - b.Before.UnixSeconds:F1} s，复电压相对差 {drift.ReturnFraction:P3}，共同转角 {phase}°，去除该转角后仍差 {residual}。",
            $"Water returns {b.After.UnixSeconds - b.Before.UnixSeconds:F1} s apart. Relative difference {drift.ReturnFraction:P3}, common angle {phase}°, residual after rotation {residual}.") + " " + b.Note;
    }

    private void ClearImages()
    {
        job?.Cancel();
        RawReal.Source = TrialReal.Source = RawImag.Source = TrialImag.Source = null;
        ResultStatus.Text = "";
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } b || job is not null) return;
        if (!double.TryParse(Angle.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var degrees) &&
            !double.TryParse(Angle.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out degrees) ||
            !double.IsFinite(degrees) || Math.Abs(degrees) > 180)
        { ResultStatus.Text = Local("请输入 −180° 至 +180° 之间的偏角。", "Enter an offset between −180° and +180°."); return; }
        ClearImages();
        using var cancellation = new CancellationTokenSource();
        job = cancellation;
        Compare.IsEnabled = false;
        ResultStatus.Text = Local("正在用复值物理后端重构…", "Reconstructing with the complex physics solver…");
        try
        {
            var (raw, trial) = await vm.SolveBucketAsync(b, BracketReference.IsChecked == true,
                UseStandard.IsChecked == true ? CurrentStandard.Standard : null, degrees, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            var reRange = SharedRange(raw.Conductivity, trial.Conductivity);
            var imRange = SharedRange(raw.ImaginaryAdmittivity!, trial.ImaginaryAdmittivity!);
            var raster = new VisualizationRenderer.RealtimeImageRasterCache();
            void Draw(Image image, RealtimeReconstructionResult frame, double[] values, double range) =>
                image.Source = raster.RenderWithPersistedPresentation(frame with { Conductivity = values }, "normal", 1,
                    0, range > 0 ? range : 1, null, 250);
            Draw(RawReal, raw, raw.Conductivity, reRange);
            Draw(TrialReal, trial, trial.Conductivity, reRange);
            Draw(RawImag, raw, raw.ImaginaryAdmittivity!, imRange);
            Draw(TrialImag, trial, trial.ImaginaryAdmittivity!, imRange);
            ResultStatus.Text = Local($"相对空水的模型变化量 · 蓝负红正，白色为零。两列共用实部色标 ±{reRange:G4} 和虚部色标 ±{imRange:G4}。",
                $"Change from water-only reconstruction · blue negative, white zero, red positive. Shared scales: real ±{reRange:G4}, imaginary ±{imRange:G4}.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { ResultStatus.Text = ex.Message; }
        finally { job = null; Compare.IsEnabled = Selected is not null; }
    }

    private static double SharedRange(double[] first, double[] second) =>
        Math.Max(first.Max(v => Math.Abs(v)), second.Max(v => Math.Abs(v)));
}
