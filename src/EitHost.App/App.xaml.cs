using System.Configuration;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using EitHost.App.Localization;
using EitHost.App.ViewModels;
using EitHost.Core.Storage.Catalog;
using EitHost.Core.Storage.Hdf5;

namespace EitHost.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private DataRootSingleInstanceLease? singleInstanceLease;
    private readonly UiFontRecovery fontRecovery = new((source, error) => GlobalExceptionDiagnostics.Record(source, error));
    private (Type Type, string Message, System.Reflection.MethodBase? Origin)? lastDispatcherError;
    private long lastDispatcherErrorAt;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Resolve the language before anything can fail: the startup dialogs below run
        // long before the main window exists, so they have no other source for it.
        UiLanguageContext.Set(UiLanguagePreference.LoadOrSystemDefault());

        if (Hdf5SmokeTestCommand.TryRun(e.Args, out var smokeTestExitCode) ||
            NeuralSmokeTestCommand.TryRun(e.Args, out smokeTestExitCode))
        {
            Shutdown(smokeTestExitCode);
            return;
        }

        try
        {
            WindowsAppIdentity.Apply();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                UiLanguageContext.Localize($"无法初始化 Windows 应用身份，程序将退出。\n\n{exception.Message}"),
                UiLanguageContext.Localize("EIT 工作站启动失败"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
            return;
        }

        DataRootLayout dataLayout;
        try
        {
            dataLayout = DataRootLayout.Create();
            singleInstanceLease = DataRootSingleInstanceLease.TryAcquire(dataLayout.RootPath);
            if (singleInstanceLease is null)
            {
                MessageBox.Show(
                    UiLanguageContext.Localize($"数据目录已有一个 EIT 工作站实例正在运行。\n\n{dataLayout.RootPath}"),
                    UiLanguageContext.Localize("EIT 工作站已在运行"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Shutdown(-1);
                return;
            }
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                UiLanguageContext.Localize($"无法锁定统一数据目录，程序将退出。\n\n{exception.Message}"),
                UiLanguageContext.Localize("EIT 工作站启动失败"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
            return;
        }

        try
        {
            Hdf5RuntimeProbe.Verify(Path.Combine(dataLayout.RootPath, "diagnostics"));
        }
        catch (Exception exception)
        {
            singleInstanceLease.Dispose();
            singleInstanceLease = null;
            MessageBox.Show(
                UiLanguageContext.Localize($"HDF5 存储运行库不可用，程序将退出。请重新解压完整发布包，确认 HDF.PInvoke.dll、hdf5.dll 和 hdf5_hl.dll 与主程序位于同一目录。\n\n{exception.Message}"),
                UiLanguageContext.Localize("EIT 工作站启动失败"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
            return;
        }

        base.OnStartup(e);

        MainWindowViewModel? viewModel = null;
        try
        {
            viewModel = new MainWindowViewModel(dataLayout);
            singleInstanceLease.ValidateDataRoot(viewModel.DataRootPath);
            var window = new MainWindow(viewModel);
            EventHandler? firstRenderHandler = null;
            firstRenderHandler = async (_, _) =>
            {
                window.ContentRendered -= firstRenderHandler;
                await viewModel.InitializeAfterFirstRenderAsync().ConfigureAwait(true);
            };
            window.ContentRendered += firstRenderHandler;
            MainWindow = window;
            window.Show();
        }
        catch (Exception exception)
        {
            viewModel?.Dispose();
            singleInstanceLease?.Dispose();
            singleInstanceLease = null;
            MessageBox.Show(
                UiLanguageContext.Localize($"无法创建工作站主窗口，程序将退出。\n\n{exception.Message}"),
                UiLanguageContext.Localize("EIT 工作站启动失败"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
        singleInstanceLease?.Dispose();
        singleInstanceLease = null;
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e)
    {
        if (GlobalExceptionDiagnostics.IsFatal(e.Exception))
        {
            GlobalExceptionDiagnostics.Record("dispatcher", e.Exception, terminating: true);
            return;
        }

        if (MainWindow?.DataContext is not MainWindowViewModel viewModel)
        {
            GlobalExceptionDiagnostics.Record("dispatcher", e.Exception);
            return;
        }

        e.Handled = true;
        if (MainWindow is MainWindow window && fontRecovery.TryHandle(e.Exception, () =>
            {
                UiFontRecovery.ApplyTo(this);
                viewModel.ReportFontRecovery();
            }, window.StopAfterFontFailure))
            return;

        var signature = (e.Exception.GetType(), e.Exception.Message, e.Exception.TargetSite);
        if (lastDispatcherError == signature &&
            System.Diagnostics.Stopwatch.GetElapsedTime(lastDispatcherErrorAt) < TimeSpan.FromSeconds(30))
            return;

        lastDispatcherError = signature;
        lastDispatcherErrorAt = System.Diagnostics.Stopwatch.GetTimestamp();
        GlobalExceptionDiagnostics.Record("dispatcher", e.Exception);
        try
        {
            viewModel.ReportDispatcherFailure(e.Exception);
        }
        catch
        {
            // The persistent diagnostic is the final fallback if UI reporting fails.
        }
    }

    private static void OnUnobservedTaskException(
        object? sender,
        UnobservedTaskExceptionEventArgs e)
    {
        GlobalExceptionDiagnostics.Record("unobserved-task", e.Exception);
        e.SetObserved();
    }

    private static void OnAppDomainUnhandledException(
        object sender,
        UnhandledExceptionEventArgs e)
    {
        GlobalExceptionDiagnostics.Record(
            "app-domain",
            e.ExceptionObject,
            terminating: e.IsTerminating);
    }
}

