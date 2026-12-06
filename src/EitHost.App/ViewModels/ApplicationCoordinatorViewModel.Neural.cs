using System.Windows;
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

    public string RealtimeSolverFamily
    {
        get => NeuralRoutes.IsNeural(RealtimeReconstructionRoute) ? "neural" : "physical";
        set
        {
            if (value is not ("neural" or "physical")) return;
            if (value == RealtimeSolverFamily) return;
            RealtimeReconstructionRoute = value == "neural" ? NeuralRoutes.Wccn : "noser_rm";
            OnPropertyChanged(nameof(RealtimeSolverFamily));
            OnPropertyChanged(nameof(RealtimeReconstructionRouteOptions));
            OnPropertyChanged(nameof(RealtimeReconstructionRoute));
        }
    }

    internal void OpenNeuralAdaptation(Window owner)
    {
        if (neuralWindow is { IsVisible: true }) { neuralWindow.Activate(); return; }
        var pairing = SelectedBoundPairing ?? SelectedRealtimeDisplayPairing
            ?? throw new InvalidOperationException("请先绑定并选择当前设备。");
        neuralWindow = new NeuralAdaptationWindow(NeuralBackend, NeuralIdentity(pairing), pairing.Title,
            () => realtimeSessions.IsAnyActive,
            NeuralRoutes.Architecture(RealtimeReconstructionRoute),
            () => realtimeSessions.IsSetActive(pairing.Title)) { Owner = owner, Icon = owner.Icon };
        neuralWindow.Closed += (_, _) => neuralWindow = null;
        neuralWindow.Show();
    }
}
