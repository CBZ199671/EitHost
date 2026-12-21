using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using EitHost.App.Localization;
using EitHost.App.ViewModels;

namespace EitHost.App;

public partial class MainWindow : Window
{
    private void BackendGuide_Click(object sender, RoutedEventArgs e)
    {
        var select = viewModel.BrowseRealtimeBackendPathCommand;
        var guide = new BackendGuideWindow(viewModel.RealtimeBackendDisplayPath,
            select.CanExecute(null)) { Owner = this };
        if (guide.ShowDialog() == true && select.CanExecute(null))
            select.Execute(null);
    }

    private void BucketPhase_Click(object sender, RoutedEventArgs e) => viewModel.OpenBucketPhase(this);

    private void NeuralAdaptation_Click(object sender, RoutedEventArgs e)
    {
        try { viewModel.OpenNeuralAdaptation(this); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "神经网络与设备适配", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private const int DwmWindowAttributeBorderColor = 34;
    private const int DwmWindowAttributeWindowCornerPreference = 33;
    private const int DwmWindowCornerPreferenceRound = 2;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);
    private static readonly TimeSpan MainWindowShutdownWait = ApplicationCoordinatorViewModel.ShutdownDrainTimeout;

    // A 1080p laptop at 125-150% scaling arranges the shell at roughly 1536x824 or
    // 1280x672 DIP. Below this height the 实测 workbench trades prose rows and chrome
    // height for plot area so the four canvases stay near their 520x220 aspect.
    internal const double ShortLayoutHeightThreshold = 880.0;

    private static readonly DependencyPropertyKey IsShortLayoutPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsShortLayout),
            typeof(bool),
            typeof(MainWindow),
            new PropertyMetadata(false));

    public static readonly DependencyProperty IsShortLayoutProperty = IsShortLayoutPropertyKey.DependencyProperty;

    private readonly MainWindowViewModel viewModel;
    private readonly WindowLanguageController languageController;
    private IDisposable? windowIdentityRegistration;
    private Canvas? roiCapturedCanvas;
    private bool closeAfterShutdown;
    private bool shutdownStarted;
    private readonly TaskCompletionSource fontLayoutFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MainWindow()
        : this(new MainWindowViewModel())
    {
    }

    public MainWindow(MainWindowViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current is null)
        {
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(
                    "pack://application:,,,/EitHost.App;component/Themes/EitHostTheme.xaml",
                    UriKind.Absolute)
            });
        }

        InitializeComponent();
        this.viewModel = viewModel;
        DataContext = viewModel;
        languageController = new WindowLanguageController(this);
        // App.OnStartup already resolved the stored choice or the system default; adopt it
        // without writing it back, so the file records only what the user picked.
        SetUiLanguage(UiLanguageContext.Current, persist: false);
        ShowPage(NavRealtime);
        ShellRoot.SizeChanged += ShellRoot_SizeChanged;
        ApplyLayoutDensity(new Size(ShellRoot.ActualWidth, ShellRoot.ActualHeight));
        Closing += MainWindow_Closing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DisableWindows11AccentBorder();
        EnableRoundedCorners();

        var hwnd = new WindowInteropHelper(this).Handle;
        windowIdentityRegistration = WindowsAppIdentity.ApplyToWindow(hwnd);
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        FitInitialBoundsToWorkArea(hwnd);
    }

    internal static Size ConstrainInitialWindowSize(Size requested, Size minimum, Size workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workArea), "Work area must be positive.");
        }

        var minimumWidth = Math.Min(minimum.Width, workArea.Width);
        var minimumHeight = Math.Min(minimum.Height, workArea.Height);
        return new Size(
            Math.Clamp(requested.Width, minimumWidth, workArea.Width),
            Math.Clamp(requested.Height, minimumHeight, workArea.Height));
    }

    private void FitInitialBoundsToWorkArea(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return;
        }

        var monitorInfo = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)
            || HwndSource.FromHwnd(hwnd)?.CompositionTarget is not { } compositionTarget)
        {
            return;
        }

        var work = monitorInfo.rcWork;
        var topLeft = compositionTarget.TransformFromDevice.Transform(
            new System.Windows.Point(work.left, work.top));
        var bottomRight = compositionTarget.TransformFromDevice.Transform(
            new System.Windows.Point(work.right, work.bottom));
        var workArea = new Size(
            Math.Max(1.0, bottomRight.X - topLeft.X),
            Math.Max(1.0, bottomRight.Y - topLeft.Y));
        var constrained = ConstrainInitialWindowSize(
            new Size(Width, Height),
            new Size(MinWidth, MinHeight),
            workArea);

        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = constrained.Width;
        Height = constrained.Height;
        Left = topLeft.X + ((workArea.Width - Width) / 2.0);
        Top = topLeft.Y + ((workArea.Height - Height) / 2.0);
    }

    // Ask the DWM to round the window corners (Windows 11 22000+). Maximized
    // windows fall back to square automatically.
    private void EnableRoundedCorners()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        var preference = DwmWindowCornerPreferenceRound;
        _ = DwmSetWindowAttribute(hwnd, DwmWindowAttributeWindowCornerPreference, ref preference, Marshal.SizeOf<int>());
    }

    // Keep a borderless (WindowStyle=None) maximized window inside the monitor
    // work area so it never covers the taskbar or clips content off-screen.
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmGetMinMaxInfo = 0x0024;
        const int WmPowerBroadcast = 0x0218;
        const int PbtApmSuspend = 4;
        if (msg == WmPowerBroadcast && wParam == PbtApmSuspend)
        {
            viewModel.OnSystemSuspending();
        }
        if (msg == WmGetMinMaxInfo)
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var monitorInfo = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref monitorInfo))
                {
                    var minMax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                    var work = monitorInfo.rcWork;
                    var area = monitorInfo.rcMonitor;
                    minMax.ptMaxPosition.X = work.left - area.left;
                    minMax.ptMaxPosition.Y = work.top - area.top;
                    minMax.ptMaxSize.X = work.right - work.left;
                    minMax.ptMaxSize.Y = work.bottom - work.top;
                    var compositionTarget = HwndSource.FromHwnd(hwnd)?.CompositionTarget;
                    var scaleX = compositionTarget?.TransformToDevice.M11 ?? 1.0;
                    var scaleY = compositionTarget?.TransformToDevice.M22 ?? 1.0;
                    minMax.ptMinTrackSize.X = Math.Min(
                        (int)Math.Ceiling(MinWidth * scaleX),
                        work.right - work.left);
                    minMax.ptMinTrackSize.Y = Math.Min(
                        (int)Math.Ceiling(MinHeight * scaleY),
                        work.bottom - work.top);
                    Marshal.StructureToPtr(minMax, lParam, true);
                }
            }
        }

        return IntPtr.Zero;
    }

    private void DisableWindows11AccentBorder()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        var borderColor = DwmColorNone;
        _ = DwmSetWindowAttribute(hwnd, DwmWindowAttributeBorderColor, ref borderColor, Marshal.SizeOf<int>());
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (closeAfterShutdown)
        {
            return;
        }

        e.Cancel = true;
        if (!shutdownStarted && viewModel.HasPendingCaptureRecovery &&
            MessageBox.Show(this,
                UiLanguageContext.Localize("自动保存失败，仍有采集数据只保留在内存中。建议取消退出，检查磁盘后点击“保存全部”。要放弃这些数据并退出吗？"),
                "EitHost", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        BeginShutdown();
        await Task.CompletedTask.ConfigureAwait(true);
    }

    internal void StopAfterFontFailure()
    {
        fontLayoutFailed.TrySetResult();
        BeginShutdown();
    }

    private void BeginShutdown()
    {
        if (shutdownStarted)
        {
            return;
        }

        shutdownStarted = true;
        try
        {
            IsEnabled = false;
            Hide();
        }
        finally
        {
            _ = ShutdownAndExitProcessAsync();
        }
    }

    private async Task ShutdownAndExitProcessAsync()
    {
        var exitCode = 0;
        Task<MessageBoxResult>? nativeWaitPrompt = null;
        try
        {
            var drain = viewModel.DisposeResourcesAsync();
            try
            {
                await drain.WaitAsync(MainWindowShutdownWait);
            }
            catch (TimeoutException) when (!drain.IsCompleted)
            {
                if (!fontLayoutFailed.Task.IsCompleted)
                {
                    var warning = new ShutdownFailureWindow(this,
                        "采集正在收尾，写入完成后将自动退出。立即退出可能丢失尚未写入的数据。", waitingForWrites: true);
                    var forceExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    warning.Closed += (_, _) => forceExit.TrySetResult();
                    try
                    {
                        warning.Show();
                        if (await Task.WhenAny(drain, forceExit.Task, fontLayoutFailed.Task) == forceExit.Task && !drain.IsCompleted)
                        {
                            exitCode = 1;
                            return;
                        }
                    }
                    finally
                    {
                        warning.FinishWaiting();
                    }
                }

                if (fontLayoutFailed.Task.IsCompleted && !drain.IsCompleted)
                {
                    // A native prompt on a separate thread cannot stall the UI dispatcher or the writers.
                    nativeWaitPrompt = Task.Run(() => MessageBox.Show(
                        UiLanguageContext.Localize("字体显示失败，采集正在收尾。是否立即退出并放弃尚未写入的数据？"),
                        "EitHost", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No));
                    if (await Task.WhenAny(drain, nativeWaitPrompt) == nativeWaitPrompt &&
                        await nativeWaitPrompt == MessageBoxResult.Yes && !drain.IsCompleted)
                    {
                        exitCode = 1;
                        return;
                    }
                }
                await drain;
            }
            if (fontLayoutFailed.Task.IsCompleted)
            {
                GlobalExceptionDiagnostics.RecordRealtimeMessage("Font recovery shutdown: acquisition and pending writes drained.");
                if (nativeWaitPrompt is null || nativeWaitPrompt.IsCompleted)
                    MessageBox.Show(UiLanguageContext.Localize("字体显示仍不可用。采集已停止，待写数据已完成收尾，可以重新打开工作站。"),
                        "EitHost", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            exitCode = 1;
            GlobalExceptionDiagnostics.Record("shutdown", ex);
            var message = $"关闭时发生错误：{ex.GetBaseException().Message}\n请核查本次采集的保存状态。";
            if (fontLayoutFailed.Task.IsCompleted)
                MessageBox.Show(UiLanguageContext.Localize(message), "EitHost", MessageBoxButton.OK, MessageBoxImage.Error);
            else
                new ShutdownFailureWindow(this, message).ShowDialog();
        }
        finally
        {
            try
            {
                windowIdentityRegistration?.Dispose();
                windowIdentityRegistration = null;
            }
            finally
            {
                closeAfterShutdown = true;
                Environment.Exit(exitCode);
            }
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!ArePagesInitialized())
        {
            return;
        }

        if (sender is RadioButton radioButton)
        {
            ShowPage(radioButton);
        }
    }

    private void GuideToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton activeToggle || activeToggle.IsChecked != true)
        {
            return;
        }

        foreach (var toggle in new[] { GuideConnectToggle, GuideSettingsToggle, GuideAcquireToggle })
        {
            if (!ReferenceEquals(toggle, activeToggle))
            {
                toggle.IsChecked = false;
            }
        }
    }

    /// <summary>
    /// True while the shell is arranged short enough that the 实测 plot cards must
    /// give up their prose rows. Read from XAML triggers, never set from markup.
    /// </summary>
    public bool IsShortLayout => (bool)GetValue(IsShortLayoutProperty);

    private void ShellRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyLayoutDensity(e.NewSize);
    }

    // Density follows the arranged shell, not the monitor: an unmaximized window on a
    // 4K panel is still short, and the layout tests measure the shell root directly.
    private void ApplyLayoutDensity(Size shell)
    {
        SetValue(IsShortLayoutPropertyKey, shell.Height > 0.0 && shell.Height < ShortLayoutHeightThreshold);
    }

    /// <summary>
    /// Reports the space the conductivity surface actually occupies so the renderer rasterises at
    /// that resolution instead of upscaling a fixed square. The Viewbox sizes itself from its
    /// parent, so feeding its measurement back cannot drive a layout loop.
    /// </summary>
    private void ImageSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement surface)
        {
            return;
        }

        viewModel.VisualizationWorkspace.ApplyImageSurfaceSize(
            Math.Min(surface.ActualWidth, surface.ActualHeight));
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(surface);
        viewModel.UpdatePseudo3dRenderSize((int)Math.Ceiling(
            Math.Min(surface.ActualWidth, surface.ActualHeight) * dpi.DpiScaleX));
    }

    private void ReplayRoiCurve_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is Canvas canvas)
        {
            viewModel.VisualizationWorkspace.PreviewReplayRoiPoint(e.GetPosition(canvas).X);
        }
    }

    private void ReplayRoiCurve_MouseLeave(object sender, MouseEventArgs e) =>
        viewModel.VisualizationWorkspace.LeaveReplayRoiCurve();

    private void ReplayRoiCurve_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Canvas canvas)
        {
            viewModel.VisualizationWorkspace.SelectReplayRoiPoint(e.GetPosition(canvas).X);
            e.Handled = true;
        }
    }

    private void RoiCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Canvas canvas)
        {
            return;
        }

        roiCapturedCanvas = canvas;
        canvas.CaptureMouse();
        UpdateRoiCenterFromCanvas(canvas, e);
        e.Handled = true;
    }

    private void RoiCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (roiCapturedCanvas is not { } canvas || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        UpdateRoiCenterFromCanvas(canvas, e);
        e.Handled = true;
    }

    private void RoiCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (roiCapturedCanvas is not { } canvas)
        {
            return;
        }

        UpdateRoiCenterFromCanvas(canvas, e);
        canvas.ReleaseMouseCapture();
        roiCapturedCanvas = null;
        e.Handled = true;
    }

    private void UpdateRoiCenterFromCanvas(Canvas canvas, MouseEventArgs e)
    {
        var point = e.GetPosition(canvas);
        viewModel.SetRoiCenterFromImagePoint(point.X, point.Y, canvas.ActualWidth, canvas.ActualHeight);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleWindowState();
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleWindowState();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    internal UiLanguage CurrentUiLanguage => languageController.CurrentLanguage;

    internal void SetUiLanguage(UiLanguage language)
    {
        SetUiLanguage(language, persist: false);
    }

    private void SetUiLanguage(UiLanguage language, bool persist)
    {
        languageController.SetLanguage(language);
        UpdateLanguageMenuSelection();
        if (persist)
        {
            // A preference that cannot be written must not interrupt the session; the
            // selection still applies until the workstation is restarted.
            UiLanguagePreference.Save(language);
        }
    }

    private void LanguageMenuItem_Click(object sender, RoutedEventArgs e)
    {
        SetUiLanguage(
            ReferenceEquals(sender, EnglishMenuItem)
                ? UiLanguage.English
                : UiLanguage.SimplifiedChinese,
            persist: true);
        e.Handled = true;
    }

    private void UpdateLanguageMenuSelection()
    {
        SimplifiedChineseMenuItem.IsChecked = CurrentUiLanguage == UiLanguage.SimplifiedChinese;
        EnglishMenuItem.IsChecked = CurrentUiLanguage == UiLanguage.English;
    }

    private void ShowDashboardMenu_Click(object sender, RoutedEventArgs e)
    {
        NavDashboard.IsChecked = true;
        ShowPage(NavDashboard);
    }

    private void ShowPairingMenu_Click(object sender, RoutedEventArgs e)
    {
        NavPairing.IsChecked = true;
        ShowPage(NavPairing);
    }

    private void ShowControlMenu_Click(object sender, RoutedEventArgs e)
    {
        NavControl.IsChecked = true;
        ShowPage(NavControl);
    }

    private void ShowRealtimeMenu_Click(object sender, RoutedEventArgs e)
    {
        NavRealtime.IsChecked = true;
        ShowPage(NavRealtime);
    }

    private void ShowDataMenu_Click(object sender, RoutedEventArgs e)
    {
        NavData.IsChecked = true;
        ShowPage(NavData);
    }

    private void ShowLogMenu_Click(object sender, RoutedEventArgs e)
    {
        NavLog.IsChecked = true;
        ShowPage(NavLog);
    }

    private void ShowPage(RadioButton selected)
    {
        if (!ArePagesInitialized())
        {
            return;
        }

        ViewDashboard.Visibility = selected == NavDashboard ? Visibility.Visible : Visibility.Collapsed;
        ViewPairing.Visibility = selected == NavPairing ? Visibility.Visible : Visibility.Collapsed;
        ViewControl.Visibility = selected == NavControl ? Visibility.Visible : Visibility.Collapsed;
        ViewRealtime.Visibility = selected == NavRealtime ? Visibility.Visible : Visibility.Collapsed;
        ViewData.Visibility = selected == NavData ? Visibility.Visible : Visibility.Collapsed;
        ViewLog.Visibility = selected == NavLog ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool ArePagesInitialized()
    {
        return ViewDashboard is not null
            && ViewPairing is not null
            && ViewControl is not null
            && ViewRealtime is not null
            && ViewData is not null
            && ViewLog is not null;
    }

    private void ToggleWindowState()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    private const int MonitorDefaultToNearest = 0x00000002;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point ptReserved;
        public Point ptMaxSize;
        public Point ptMaxPosition;
        public Point ptMinTrackSize;
        public Point ptMaxTrackSize;
    }
}
