using System.Diagnostics;
using EitHost.Core.Hardware.Dds;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed class DdsRunController : IDisposable
{
    private readonly Action<Action> postToUi;
    private readonly Action<PairingSummaryItem, DdsScanStatus> applyStatus;
    private readonly Func<PairingSummaryItem, DdsScanStatus, Task> completeScan;
    private readonly Action<PairingSummaryItem, Exception> reportMonitorFailure;
    private readonly HashSet<string> activeSetLabels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DdsExecutionReceipt Receipt, bool AcceptUpdates)> executionReceipts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object monitorGate = new();
    private readonly Dictionary<string, DdsMonitorCancellation> monitorCancellations =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> monitorTasks =
        new(StringComparer.OrdinalIgnoreCase);
    private volatile bool disposed;

    internal DdsRunController(
        Action<Action> postToUi,
        Action<PairingSummaryItem, DdsScanStatus> applyStatus,
        Func<PairingSummaryItem, DdsScanStatus, Task> completeScan,
        Action<PairingSummaryItem, Exception> reportMonitorFailure)
    {
        this.postToUi = postToUi ?? throw new ArgumentNullException(nameof(postToUi));
        this.applyStatus = applyStatus ?? throw new ArgumentNullException(nameof(applyStatus));
        this.completeScan = completeScan ?? throw new ArgumentNullException(nameof(completeScan));
        this.reportMonitorFailure = reportMonitorFailure ?? throw new ArgumentNullException(nameof(reportMonitorFailure));
    }

    internal IReadOnlyCollection<string> ActiveSetLabels
    {
        get { lock (monitorGate) return activeSetLabels.ToArray(); }
    }

    internal bool IsActive(string setLabel)
    {
        lock (monitorGate) return activeSetLabels.Contains(setLabel);
    }

    internal void MarkActive(string setLabel)
    {
        lock (monitorGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            activeSetLabels.Add(setLabel);
            executionReceipts.Remove(setLabel);
        }
    }

    internal void MarkStarted(string setLabel, DdsExecutionReceipt execution)
    {
        lock (monitorGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            activeSetLabels.Add(setLabel);
            executionReceipts[setLabel] = (execution, true);
        }
    }

    internal void MarkStopped(string setLabel) => MarkStopped(setLabel, null);

    internal bool MarkStopped(string setLabel, DdsExecutionReceipt? expected)
    {
        lock (monitorGate)
        {
            if (expected is not null && !IsCurrentScan(setLabel, expected)) return false;
            activeSetLabels.Remove(setLabel);
            executionReceipts.Remove(setLabel);
            return true;
        }
    }

    internal bool TryGetExecution(string setLabel, out DdsExecutionReceipt execution)
    {
        lock (monitorGate)
        {
            var found = executionReceipts.TryGetValue(setLabel, out var current);
            execution = current.Receipt;
            return found;
        }
    }

    internal bool IsCurrentScan(string setLabel, DdsExecutionReceipt execution)
    {
        // Each start ACK is a new receipt object, even for identical settings.
        // A completed monitor may still have work queued on the UI dispatcher.
        lock (monitorGate)
            return !disposed && executionReceipts.TryGetValue(setLabel, out var current) &&
                current.AcceptUpdates && ReferenceEquals(current.Receipt, execution);
    }

    internal void PostScanUpdate(string setLabel, DdsExecutionReceipt execution, Action update)
    {
        postToUi(() =>
        {
            if (IsCurrentScan(setLabel, execution)) update();
        });
    }

    internal void StartFiniteScanMonitor(PairingSummaryItem pairing, DdsExecutionReceipt execution)
    {
        CancelMonitor(pairing.Title);
        lock (monitorGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var cancellation = new DdsMonitorCancellation();
            monitorCancellations[pairing.Title] = cancellation;
            try
            {
                monitorTasks[pairing.Title] = Task.Run(
                    () => MonitorFiniteScanAsync(pairing, execution, cancellation));
            }
            catch
            {
                monitorCancellations.Remove(pairing.Title);
                cancellation.Dispose();
                throw;
            }
        }
    }

    internal async Task CancelMonitorAsync(string setLabel)
    {
        DdsMonitorCancellation? cancellation;
        Task? monitorTask;
        lock (monitorGate)
        {
            if (executionReceipts.TryGetValue(setLabel, out var current))
                executionReceipts[setLabel] = (current.Receipt, false);
            monitorCancellations.Remove(setLabel, out cancellation);
            monitorTasks.Remove(setLabel, out monitorTask);
        }

        cancellation?.TryCancel();
        if (monitorTask is not null)
        {
            try
            {
                await monitorTask.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // An explicit stop owns the serial port after monitor cancellation.
            }
        }
    }

    public void Dispose()
    {
        DdsMonitorCancellation[] cancellations;
        lock (monitorGate)
        {
            if (disposed) return;
            disposed = true;
            cancellations = monitorCancellations.Values.ToArray();
            monitorCancellations.Clear();
            monitorTasks.Clear();
            activeSetLabels.Clear();
            executionReceipts.Clear();
        }

        foreach (var cancellation in cancellations)
        {
            try
            {
                cancellation.TryCancel();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"DDS monitor cancellation failed during controller disposal: {ex}");
            }
        }

    }

    private async Task MonitorFiniteScanAsync(
        PairingSummaryItem pairing,
        DdsExecutionReceipt execution,
        DdsMonitorCancellation cancellation)
    {
        try
        {
            var initialDelayMs = Math.Clamp(
                execution.EffectiveTimeUs * 16.0 * execution.ScanTimes * 0.8 / 1000.0,
                20.0,
                1000.0);
            await Task.Delay(TimeSpan.FromMilliseconds(initialDelayMs), cancellation.Token).ConfigureAwait(false);
            var portName = pairing.Pairing.DdsSerialCandidate.PortName ?? throw new InvalidOperationException(
                $"{pairing.Title} 没有可用 DDS 串口。");
            using var transport = new DdsSerialPortTransport(portName);
            var client = new DdsProtocolClient(transport);
            while (!cancellation.IsCancellationRequested)
            {
                var status = await client.GetScanStatusAsync(cancellation.Token).ConfigureAwait(false);
                if (status.TargetCycles != execution.ScanTimes)
                {
                    throw new DdsProtocolException(
                        $"{pairing.Title} 扫描状态目标圈数 {status.TargetCycles} 与启动 ACK {execution.ScanTimes} 不一致。");
                }

                if (status.State == DdsScanState.Completed)
                {
                    PostScanUpdate(pairing.Title, execution, () => _ = completeScan(pairing, status));
                    return;
                }

                if (status.State == DdsScanState.Idle)
                {
                    throw new DdsProtocolException($"{pairing.Title} 有限扫描在完成前意外进入空闲状态。");
                }

                PostScanUpdate(pairing.Title, execution, () => applyStatus(pairing, status));
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Explicit stop or application shutdown owns final state cleanup.
        }
        catch (Exception ex)
        {
            PostScanUpdate(pairing.Title, execution, () => reportMonitorFailure(pairing, ex));
        }
        finally
        {
            lock (monitorGate)
            {
                if (monitorCancellations.TryGetValue(pairing.Title, out var current)
                    && ReferenceEquals(current, cancellation))
                {
                    monitorCancellations.Remove(pairing.Title);
                    monitorTasks.Remove(pairing.Title);
                }
            }

            cancellation.Dispose();
        }
    }

    private void CancelMonitor(string setLabel)
    {
        DdsMonitorCancellation? cancellation = null;
        lock (monitorGate)
        {
            if (monitorCancellations.Remove(setLabel, out var current))
            {
                cancellation = current;
            }
        }

        cancellation?.TryCancel();
    }
}

internal sealed class DdsMonitorCancellation : IDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource source = new();
    private bool disposed;

    internal CancellationToken Token { get; }

    internal bool IsCancellationRequested => Token.IsCancellationRequested;

    internal DdsMonitorCancellation()
    {
        Token = source.Token;
    }

    internal bool TryCancel()
    {
        lock (gate)
        {
            if (disposed)
            {
                return false;
            }

            source.Cancel();
            return true;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            source.Dispose();
        }
    }
}
