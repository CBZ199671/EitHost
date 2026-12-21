using System.Windows;
using EitHost.App.ViewModels.Workspaces;
using EitHost.Core.Reconstruction.Neural;

namespace EitHost.App.ViewModels;

public partial class ApplicationCoordinatorViewModel
{
    private NeuralAdaptationWindow? neuralWindow;
    internal NeuralBackendService NeuralBackend { get; private set; } = null!;

    internal static string NeuralIdentity(PairingSummaryItem pairing) =>
        pairing.Title + "|" + pairing.Usb2070IdentityLine + "|" + pairing.DdsIdentityLine;

    public IReadOnlyList<SelectionOption> RealtimeSolverFamilyOptions { get; } =
        [new("传统物理方法", "physical"), new("复值神经网络", "neural")];

    private readonly IReadOnlyList<SelectionOption> neuralRoutes =
        [new("轻量 WCCN · 快速成像", NeuralRoutes.Wccn), new("深层残差 U-Net · 质量优先", NeuralRoutes.ResidualUNet)];
    private readonly IReadOnlyList<SelectionOption> physicalRoutes =
        [new("NOSER RM", "noser_rm"), new("Laplace RM", "laplace_rm"), new("Curvature RM", "curvature_rm")];

    public IReadOnlyList<SelectionOption> RealtimeReconstructionRouteOptions =>
        RealtimeSolverFamily == "neural" ? neuralRoutes : physicalRoutes;

    // StartTimeDivisionGroup uses the lower device's route regardless of which
    // device is selected for viewing or editing the other acquisition parameters.
    private PairingSummaryItem? SolverOwner => Pseudo3dEnabled ? SelectedPseudo3dLowerPairing : SelectedBoundPairing;
    private DeviceRunParameterEditor SolverParameters => runParameters.ForReconstruction(SolverOwner);

    public string RealtimeReconstructionRoute
    {
        get => SolverParameters.RealtimeReconstructionRoute;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                SolverParameters.RealtimeReconstructionRoute = value;
        }
    }

    public string RealtimeSolverFamily
    {
        get => NeuralRoutes.IsNeural(RealtimeReconstructionRoute) ? "neural" : "physical";
        set
        {
            if (value is not ("neural" or "physical")) return;
            if (value == RealtimeSolverFamily) return;
            RealtimeReconstructionRoute = value == "neural" ? NeuralRoutes.Wccn : "noser_rm";
        }
    }

    private void RefreshSolverSelection()
    {
        UpdateExpectedImageComponents();
        OnPropertyChanged(nameof(RealtimeSolverFamily));
        // WPF must see the new choices before it resolves SelectedValue.
        OnPropertyChanged(nameof(RealtimeReconstructionRouteOptions));
        OnPropertyChanged(nameof(RealtimeReconstructionRoute));
        OnPropertyChanged(nameof(CurrentRunParameterProfileSummary));
    }

    internal void OpenNeuralAdaptation(Window owner)
    {
        if (Pseudo3dEnabled)
        {
            if (SelectedPseudo3dLowerPairing is not { } lower || SelectedPseudo3dUpperPairing is not { } upper ||
                lower.Title == upper.Title)
                throw new InvalidOperationException("伪三维需要不同的上下层设备。");
            var architecture = NeuralRoutes.Architecture(RealtimeReconstructionRoute);
            var pair = ShowNeuralPair(owner, lower, upper, architecture, starting: false);
            if (pair is not null)
            {
                RealtimeReconstructionRoute = pair.Lower.Architecture == "resunet"
                    ? NeuralRoutes.ResidualUNet : NeuralRoutes.Wccn;
                StatusMessage = $"上下层模型已确认 · {lower.Title} / {upper.Title} · {pair.Lower.Architecture} · 10 kHz";
            }
            return;
        }
        var pairing = SelectedBoundPairing ?? SelectedRealtimeDisplayPairing
            ?? throw new InvalidOperationException("请先绑定并选择当前设备。");
        if (neuralWindow is { IsVisible: true })
        {
            if (neuralWindow.DeviceIdentity == NeuralIdentity(pairing)) { neuralWindow.Activate(); return; }
            if (neuralWindow.IsBusy) throw new InvalidOperationException("请等待后台任务完成。");
            neuralWindow.Close();
        }
        neuralWindow = new NeuralAdaptationWindow(NeuralBackend, NeuralIdentity(pairing), pairing.Title,
            () => realtimeSessions.IsAnyActive,
            NeuralRoutes.Architecture(RealtimeReconstructionRoute),
            () => realtimeSessions.IsSetActive(pairing.Title),
            () => !Pseudo3dEnabled && ReferenceEquals(pairing, SelectedBoundPairing ?? SelectedRealtimeDisplayPairing))
            { Owner = owner, Icon = owner.Icon };
        neuralWindow.Closed += (_, _) => neuralWindow = null;
        neuralWindow.Show();
    }

    private NeuralPseudo3dPair? PrepareNeuralPair(PairingSummaryItem lower, PairingSummaryItem upper, string architecture)
    {
        var confirmed = NeuralBackend.GetConfirmedPseudo3dPair(NeuralIdentity(lower), NeuralIdentity(upper), architecture);
        if (confirmed is not null) return confirmed;
        if (Application.Current?.MainWindow is not { IsVisible: true } owner)
            throw new InvalidOperationException($"请先确认伪三维上下层的神经网络权重。{lower.Title} / {upper.Title} · {architecture}");
        return ShowNeuralPair(owner, lower, upper, architecture, starting: true);
    }

    private NeuralPseudo3dPair? ShowNeuralPair(Window owner, PairingSummaryItem lower, PairingSummaryItem upper,
        string architecture, bool starting)
    {
        if (realtimeSessions.IsAnyActive) throw new InvalidOperationException("请停止采集后再修改模型设置。");
        if (neuralWindow?.IsBusy == true) throw new InvalidOperationException("请等待后台任务完成。");
        var dialog = new Pseudo3dNeuralWindow(NeuralBackend, lower, upper, architecture, starting,
            () => Pseudo3dEnabled && !realtimeSessions.IsAnyActive &&
                ReferenceEquals(lower, SelectedPseudo3dLowerPairing) && ReferenceEquals(upper, SelectedPseudo3dUpperPairing))
            { Owner = owner, Icon = owner.Icon };
        return dialog.ShowDialog() == true ? dialog.ConfirmedPair : null;
    }
}
