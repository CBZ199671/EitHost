using System.Globalization;
using EitHost.Core.Demodulation;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed class RealtimePairingRecoveryController
{
    private const int ConsecutiveMismatchBlocks = 2;
    private const int MinimumRejectedWindows = 8;
    private const double MinimumMismatchRatio = 0.5;
    private const double PeakToBackgroundThreshold = 20.0;
    private readonly HardwareWorkspaceViewModel workspace;
    private readonly RealtimePairingRecoveryCallbacks callbacks;

    internal RealtimePairingRecoveryController(
        HardwareWorkspaceViewModel workspace,
        RealtimePairingRecoveryCallbacks callbacks)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
    }

    internal void UpdateSelfCheck(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block)
    {
        if (block.IsHighQuality)
        {
            state.ConsecutivePairingMismatchBlocks = 0;
            return;
        }

        if (!LooksLikeMismatch(block, out var evidence))
        {
            state.ConsecutivePairingMismatchBlocks = 0;
            return;
        }

        state.ConsecutivePairingMismatchBlocks++;
        var evidenceLine = FormatEvidence(evidence);
        callbacks.AddDiagnostic(
            $"{config.SetLabel} pairing self-check mismatch block={block.BlockNumber} dds={config.DdsPortName} usb=#{config.UsbDevice.DeviceNumber} {evidenceLine}");
        if (state.PairingMismatchWarningRaised || state.ConsecutivePairingMismatchBlocks < ConsecutiveMismatchBlocks)
        {
            return;
        }

        state.PairingMismatchWarningRaised = true;
        var mapping = string.IsNullOrWhiteSpace(config.PairingMapSummary)
            ? string.Empty
            : $" 当前绑定：{config.PairingMapSummary}。";
        // Interference can produce the same topology evidence as a wrong binding.
        // A signal heuristic must never mutate the operator's hardware mapping.
        var message =
            $"{config.SetLabel} 配套自检疑似失败：DDS {config.DdsPortName} + USB2070 #{config.UsbDevice.DeviceNumber} 捕获到强信号，但参考电极拓扑不匹配；同频干扰也可能造成此现象，请核对信号与设备绑定。当前采集和绑定保持不变。{mapping}";
        callbacks.PublishWarning(config.SetLabel, message);
        callbacks.PostToUi(() => callbacks.SetStatus(message));
    }

    internal string CreatePairingMapSummary() =>
        string.Join(
            "；",
            workspace.BoundPairings.Select(pairing =>
                $"{pairing.Title}=USB#{pairing.Pairing.Usb2070DeviceNumber}+{pairing.Pairing.DdsSerialCandidate.PortName ?? "COM?"}"));

    private static bool LooksLikeMismatch(
        RealtimeDemodulatedBlock block,
        out RealtimePairingMismatchEvidence evidence)
    {
        var rejectedWindows = block.Frames.SelectMany(frame => frame.WindowQualities).Where(quality => quality.Rejected).ToArray();
        var mismatchWindows = rejectedWindows
            .Where(quality => quality.RejectReason == DemodulatedWindowRejectReason.ExpectedReferenceNotInTop3)
            .ToArray();
        var finitePeakToBackground = mismatchWindows
            .Select(quality => quality.PeakToBackgroundRatio)
            .Where(double.IsFinite)
            .ToArray();
        var maxPeakToBackground = finitePeakToBackground.Length == 0 ? 0.0 : finitePeakToBackground.Max();
        var firstMismatch = mismatchWindows.FirstOrDefault();
        evidence = new RealtimePairingMismatchEvidence(
            rejectedWindows.Length,
            mismatchWindows.Length,
            rejectedWindows.Length == 0 ? 0.0 : (double)mismatchWindows.Length / rejectedWindows.Length,
            maxPeakToBackground,
            firstMismatch?.WindowIndex + 1,
            firstMismatch?.ExpectedReferenceChannel + 1,
            firstMismatch?.DetectedTop1Channel + 1,
            firstMismatch?.Top3Channels.Select(channel => channel + 1).ToArray() ?? []);
        return block.AcceptedFrameCount == 0
            && mismatchWindows.Length >= MinimumRejectedWindows
            && evidence.MismatchRatio >= MinimumMismatchRatio
            && maxPeakToBackground >= PeakToBackgroundThreshold;
    }

    private static string FormatEvidence(RealtimePairingMismatchEvidence evidence)
    {
        var top3 = evidence.FirstTop3Channels.Length == 0
            ? "-"
            : string.Join("/", evidence.FirstTop3Channels.Select(channel => channel.ToString(CultureInfo.InvariantCulture)));
        return FormattableString.Invariant(
            $"mismatch={evidence.ExpectedReferenceNotInTop3Count}/{evidence.RejectedWindowCount} ratio={evidence.MismatchRatio:P0} pbg_max={evidence.MaxPeakToBackgroundRatio:G3} first w{evidence.FirstWindowIndex?.ToString(CultureInfo.InvariantCulture) ?? "-"} exp={evidence.FirstExpectedReferenceChannel?.ToString(CultureInfo.InvariantCulture) ?? "-"} top1={evidence.FirstDetectedTop1Channel?.ToString(CultureInfo.InvariantCulture) ?? "-"} top3={top3}");
    }

}

internal sealed record RealtimePairingRecoveryCallbacks(
    Action<Action> PostToUi,
    Action<string> AddDiagnostic,
    Action<string> SetStatus,
    Action<string, string> PublishWarning);

internal sealed record RealtimePairingMismatchEvidence(
    int RejectedWindowCount,
    int ExpectedReferenceNotInTop3Count,
    double MismatchRatio,
    double MaxPeakToBackgroundRatio,
    int? FirstWindowIndex,
    int? FirstExpectedReferenceChannel,
    int? FirstDetectedTop1Channel,
    int[] FirstTop3Channels);
