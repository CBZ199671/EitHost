using System.Collections.ObjectModel;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Diagnostics.ElectrodeContact;

namespace EitHost.App.ViewModels.Workspaces;

public sealed class RealtimeWorkspaceViewModel
    : WorkspaceViewModelBase
{
    private readonly Dictionary<string, RealtimeRunSnapshot> snapshots =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ReferenceReconstructionSnapshot> referenceSnapshots =
        new(StringComparer.OrdinalIgnoreCase);
    private RealtimeReferenceActionController? referenceActionController;
    private RealtimeReferenceWindowOption? selectedReferenceWindowOption;
    private string referenceWindowPreview = "自动参考：累计 100 个质量合格帧后，主按钮将综合点击前最近同工况连续段的全部有效帧；无需等待对象静止。";
    private string referenceRelockStateText = "重锁：未启动；当前参考持续用于成像与 ROI。";
    private string synchronizedReferenceSummary = "多集合同步：至少两个实时集合运行后可准备。";

    public RealtimeWorkspaceViewModel()
        : base("realtime")
    {
    }

    public ObservableCollection<RealtimeRunSnapshot> RunSnapshots { get; } = [];

    public ObservableCollection<ReferenceReconstructionSnapshot> ReferenceSnapshots { get; } = [];

    public ObservableCollection<RealtimeReferenceWindowOption> ReferenceWindowOptions { get; } = [];

    public RealtimeReferenceWindowOption? SelectedReferenceWindowOption
    {
        get => selectedReferenceWindowOption;
        set
        {
            if (SetProperty(ref selectedReferenceWindowOption, value))
            {
                referenceActionController?.OnSelectedWindowChanged(value);
            }
        }
    }

    public string ReferenceWindowPreview
    {
        get => referenceWindowPreview;
        internal set => SetProperty(ref referenceWindowPreview, value);
    }

    public string ReferenceRelockStateText
    {
        get => referenceRelockStateText;
        internal set => SetProperty(ref referenceRelockStateText, value);
    }

    public string SynchronizedReferenceSummary
    {
        get => synchronizedReferenceSummary;
        internal set => SetProperty(ref synchronizedReferenceSummary, value);
    }

    internal RealtimeReferenceActionController ReferenceActionController =>
        referenceActionController ?? throw new InvalidOperationException("Realtime reference action controller has not been attached.");

    internal void AttachReferenceActionController(RealtimeReferenceActionController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        if (referenceActionController is not null)
        {
            throw new InvalidOperationException("Realtime reference action controller is already attached.");
        }

        referenceActionController = controller;
    }

    public void ApplyRunSnapshot(RealtimeRunSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        snapshots[snapshot.SetLabel] = snapshot;
        var existingIndex = -1;
        for (var index = 0; index < RunSnapshots.Count; index++)
        {
            if (string.Equals(RunSnapshots[index].SetLabel, snapshot.SetLabel, StringComparison.OrdinalIgnoreCase))
            {
                existingIndex = index;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            RunSnapshots[existingIndex] = snapshot;
        }
        else
        {
            RunSnapshots.Add(snapshot);
        }

        var activeCount = snapshots.Values.Count(item => item.IsActive);
        var failedCount = snapshots.Values.Count(item => item.Phase == RealtimeRunPhase.Faulted);
        var state = failedCount > 0
            ? "error"
            : activeCount > 0
                ? "running"
                : "idle";
        var status = activeCount > 0
            ? $"{activeCount} 套实时实验运行中"
            : failedCount > 0
                ? $"{failedCount} 套实时实验异常结束"
                : "实时实验空闲";
        PublishStatus(state, status, DateTimeOffset.Now);
    }

    public void ApplyReferenceSnapshot(ReferenceReconstructionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        referenceSnapshots[snapshot.SetLabel] = snapshot;
        var existingIndex = -1;
        for (var index = 0; index < ReferenceSnapshots.Count; index++)
        {
            if (string.Equals(
                    ReferenceSnapshots[index].SetLabel,
                    snapshot.SetLabel,
                    StringComparison.OrdinalIgnoreCase))
            {
                existingIndex = index;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            ReferenceSnapshots[existingIndex] = snapshot;
        }
        else
        {
            ReferenceSnapshots.Add(snapshot);
        }
    }
}
