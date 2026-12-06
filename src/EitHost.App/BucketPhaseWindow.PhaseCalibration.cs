using System.Windows;
using System.Windows.Controls;
using EitHost.App.ViewModels;
using EitHost.Core.Diagnostics;

namespace EitHost.App;

internal partial class BucketPhaseWindow
{
    private sealed record ProfileEntry(PhysicsPhaseCalibration Profile, string Label);
    private BucketPhaseFile? imported;
    private ResistivePhaseCapture? quickCapture;
    private PairingSummaryItem? PhasePairing => PhaseSet.SelectedItem as PairingSummaryItem;

    private void InitializePhaseUi()
    {
        PhaseSet.ItemsSource = vm.BoundPairings;
        PhaseSet.SelectedItem = vm.SelectedRealtimeDisplayPairing ?? vm.SelectedBoundPairing ?? vm.BoundPairings.FirstOrDefault();
        ConfirmSource.Checked += (_, _) => RefreshPhaseInput();
        ConfirmSource.Unchecked += (_, _) => RefreshPhaseInput();
        LoadPhaseUi(null);
        if (PhaseSet.SelectedItem is null) LoadPhaseMenu();
        RefreshPhaseInput();
    }

    private void LoadPhaseUi(BucketPhaseFile? data)
    {
        imported = data;
        ConfirmSource.IsChecked = false;
        ImportedAngles.Text = data?.Standards is { Length: > 0 } profiles
            ? Local("已打开的标定", "Loaded calibration") + " · " + string.Join(" / ", profiles.Select(s => $"{s.Settings.FrequencyHz:G7} Hz"))
            : Local("需要使用设备原有标定时，请先打开包含实部和虚部复核记录的标定文件。", "To use an existing calibration, open its standard data above.");
        ImportedAngles.ToolTip = data?.StandardSource;
        RefreshPhaseInput();
    }

    private void PhaseSet_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Phases is null) return;
        vm.CancelResistorCapture();
        quickCapture = null;
        ConfirmSource.IsChecked = false;
        QuickInfo.Text = PhaseInfo.Text = "";
        LoadPhaseMenu();
        RefreshPhaseInput();
    }

    private void LoadPhaseMenu()
    {
        var pairing = PhasePairing;
        HardwareIdentity.Text = pairing is null ? Local("请先在工作站绑定设备。", "Bind a device in the workstation first.")
            : $"{pairing.Usb2070DeviceNumberLine}  ·  {pairing.DdsLine}\n{pairing.Usb2070IdentityLine}\n{pairing.DdsIdentityLine}";
        Phases.ItemsSource = null;
        if (pairing is null) return;
        try
        {
            Phases.ItemsSource = vm.PhaseCalibrations.List(PhysicsPhaseCalibrationStore.DeviceKey(pairing.Pairing))
                .OrderBy(p => p.Settings.FrequencyHz).Select(p => new ProfileEntry(p, string.Format(
                    "{0:G7} Hz · {1} kS/s · PGA {2} · {3} · {4} cyc · {5} · {6:F3}°",
                    p.Settings.FrequencyHz, p.Settings.SampleRateHz / 1000d, p.Settings.Pga, p.Settings.Range,
                    p.Settings.ChannelCycles, p.RcCheck is null ? Local("纯电阻", "Resistor") : Local("纯电阻 + RC", "Resistor + RC"),
                    p.AfterRmsDegrees))).ToArray();
            Phases.SelectedIndex = Phases.Items.Count > 0 ? 0 : -1;
        }
        catch (Exception ex) { PhaseInfo.Text = ex.Message; }
    }

    private void RefreshPhaseInput()
    {
        var pairing = PhasePairing;
        var run = vm.PhaseRun(pairing);
        var setup = run is null ? "" : $"{run.DacSettings.ActualFrequencyHz:G7} Hz";
        Quick.IsEnabled = run?.SupportsPhaseStandard == true;
        ApplyQuick.IsEnabled = false;
        ImportPhase.IsEnabled = pairing is not null && ConfirmSource.IsChecked == true &&
            imported?.Standards is { Length: > 0 } profiles && profiles.All(s => s.Validated);
        Detach.IsEnabled = Phases.SelectedItem is ProfileEntry;
        PhaseOperation.Text = run is null ? "" : setup + " · " + (run.PhysicsComplexPrecision is null ||
            EitHost.Core.Reconstruction.Neural.NeuralRoutes.IsNeural(run.ReconstructionRoute)
            ? Local("本次未使用复值物理校正", "No physics phase correction in this run")
            : run.PhaseCalibration is null ? Local("本次使用原始相位", "Original phase in this run")
            : Local("本次已启用标定", "Calibration active in this run"));
        if (quickCapture is null) return;
        var (count, profile, failure) = quickCapture.Snapshot();
        if (profile is not null)
        {
            QuickInfo.Text = Local($"同次采集后 24 块复核，实轴偏角 RMS {profile.BeforeRmsDegrees:F3}° → {profile.AfterRmsDegrees:F3}°。",
                $"Resistor phase RMS on the second 24 blocks: {profile.BeforeRmsDegrees:F3}° → {profile.AfterRmsDegrees:F3}°.");
            ApplyQuick.IsEnabled = pairing is not null && profile.DeviceKey == PhysicsPhaseCalibrationStore.DeviceKey(pairing.Pairing);
        }
        else if (failure is not null) QuickInfo.Text = failure;
        else if (run?.ImagingRunId != quickCapture.RunId)
        {
            vm.CancelResistorCapture();
            quickCapture = null;
            QuickInfo.Text = Local("采集已停止或重新启动，请重新采集纯电阻。", "Acquisition changed. Start the resistor calibration again.");
        }
        else
        {
            Quick.IsEnabled = false;
            QuickInfo.Text = Local($"已取得 {count}/{ResistivePhaseCapture.RequiredBlocks} 个合格块。前 24 块标定，后 24 块复核。",
                $"Collected {count}/{ResistivePhaseCapture.RequiredBlocks} blocks. The first 24 calibrate and the next 24 verify.");
        }
    }

    private void ImportPhase_Click(object sender, RoutedEventArgs e)
    {
        if (PhasePairing is not { } p || imported is null || !ImportPhase.IsEnabled) return;
        try
        {
            var key = PhysicsPhaseCalibrationStore.DeviceKey(p.Pairing);
            var profiles = imported.Standards.Select(s => PhysicsPhaseCalibration.FromStandard(key, imported.StandardSource, s)).ToArray();
            vm.PhaseCalibrations.Bind(key, profiles);
            ConfirmSource.IsChecked = false;
            ShowBinding(p);
        }
        catch (Exception ex) { PhaseInfo.Text = ex.Message; }
    }

    private void Quick_Click(object sender, RoutedEventArgs e)
    {
        if (PhasePairing is not { } p) return;
        try { quickCapture = vm.StartResistorCapture(p); RefreshPhaseInput(); }
        catch (Exception ex) { QuickInfo.Text = ex.Message; }
    }

    private void ApplyQuick_Click(object sender, RoutedEventArgs e)
    {
        if (PhasePairing is not { } p || quickCapture?.Snapshot().Result is not { } profile) return;
        try
        {
            vm.PhaseCalibrations.Bind(PhysicsPhaseCalibrationStore.DeviceKey(p.Pairing), profile);
            vm.CancelResistorCapture();
            quickCapture = null;
            ShowBinding(p);
        }
        catch (Exception ex) { PhaseInfo.Text = ex.Message; }
    }

    private void Detach_Click(object sender, RoutedEventArgs e)
    {
        if (PhasePairing is not { } p || Phases.SelectedItem is not ProfileEntry entry) return;
        try
        {
            vm.PhaseCalibrations.Unbind(PhysicsPhaseCalibrationStore.DeviceKey(p.Pairing), entry.Profile.Id);
            PhaseInfo.Text = Local("已取消此频点的标定，从下次启动起生效。", "The calibration is removed for subsequent runs.");
            LoadPhaseMenu();
            RefreshPhaseInput();
        }
        catch (Exception ex) { PhaseInfo.Text = ex.Message; }
    }

    private void ShowBinding(PairingSummaryItem pairing)
    {
        PhaseInfo.Text = Local($"{pairing.Title} 已绑定。下次启动复值物理重构时，按该套设备和采集设置自动匹配。",
            $"Bound to {pairing.Title}. Complex physics runs will check this set and its settings at startup.");
        LoadPhaseMenu();
        RefreshPhaseInput();
    }
}
