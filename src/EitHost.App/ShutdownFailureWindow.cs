using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using EitHost.App.Localization;

namespace EitHost.App;

// Native unowned message boxes do not carry the workstation's window-level shell identity.
internal sealed class ShutdownFailureWindow : Window
{
    private IDisposable? identityRegistration;
    private bool waitingForWrites;

    internal ShutdownFailureWindow(Window owner, string message, bool waitingForWrites = false)
    {
        this.waitingForWrites = waitingForWrites;
        Owner = owner;
        Icon = owner.Icon;
        Title = UiLanguageContext.Localize(waitingForWrites ? "正在结束采集" : "关闭未完成");
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock
        {
            Text = UiLanguageContext.Localize(message),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 16
        });
        var confirm = new Button
        {
            Content = UiLanguageContext.Localize(waitingForWrites ? "立即退出" : "确定"),
            Width = 88,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 20, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsDefault = !waitingForWrites,
            IsCancel = !waitingForWrites
        };
        confirm.Click += (_, _) => FinishWaiting();
        panel.Children.Add(confirm);
        Content = panel;
        Closed += (_, _) =>
        {
            identityRegistration?.Dispose();
            identityRegistration = null;
        };
    }

    internal void FinishWaiting()
    {
        waitingForWrites = false;
        if (IsVisible) Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (waitingForWrites) e.Cancel = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        identityRegistration = WindowsAppIdentity.ApplyToWindow(new WindowInteropHelper(this).Handle);
    }
}
