namespace EitHost.Core.Acquisition;

public interface IPseudo3dTimeDivisionDevice : IAsyncDisposable
{
    string SetLabel { get; }
    string UsbIdentity { get; }
    string DdsIdentity { get; }
    Task PrepareAsync(CancellationToken cancellationToken);
    // Completes only after StopDAC/Idle confirmation and the output-off guard.
    Task QuiesceAsync(CancellationToken cancellationToken);
    Task<Pseudo3dSlotCapture> CaptureAsync(Guid sessionId, long round, int slot, CancellationToken cancellationToken);
}

public sealed class Pseudo3dTimeDivisionCoordinator
{
    private const int MaximumConsecutiveTimingRetries = 2;
    private readonly IPseudo3dTimeDivisionDevice[] devices;
    private int started;

    public Pseudo3dTimeDivisionCoordinator(Guid sessionId, IReadOnlyList<IPseudo3dTimeDivisionDevice> devices)
    {
        if (sessionId == Guid.Empty) throw new ArgumentException("A time-division session needs an identity.", nameof(sessionId));
        ArgumentNullException.ThrowIfNull(devices);
        if (devices.Count != 2 || devices.Any(device => device is null) ||
            devices.Select(device => device.SetLabel).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2 ||
            devices.Select(device => device.UsbIdentity).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2 ||
            devices.Select(device => device.DdsIdentity).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2)
            throw new ArgumentException("伪三维需要两套不同的设备，USB2070 与 DDS 串口均不能重复。", nameof(devices));
        SessionId = sessionId;
        this.devices = devices.ToArray();
    }

    public Guid SessionId { get; }

    public Task RunAsync(
        Func<Pseudo3dSlotCapture, Pseudo3dSlotCapture, CancellationToken, Task> publishRound,
        CancellationToken cancellationToken,
        int? maximumRounds = null,
        Action<string>? reportTimingRetry = null)
    {
        ArgumentNullException.ThrowIfNull(publishRound);
        return RunCoreAsync(publishRound, null, cancellationToken, maximumRounds, reportTimingRetry);
    }

    public Task RunSlotsAsync(Func<Pseudo3dSlotCapture, Task> acceptSlot,
        CancellationToken cancellationToken, Action<string>? reportTimingRetry = null)
    {
        ArgumentNullException.ThrowIfNull(acceptSlot);
        return RunCoreAsync(null, acceptSlot, cancellationToken, null, reportTimingRetry);
    }

    private async Task RunCoreAsync(
        Func<Pseudo3dSlotCapture, Pseudo3dSlotCapture, CancellationToken, Task>? publishRound,
        Func<Pseudo3dSlotCapture, Task>? acceptSlot,
        CancellationToken cancellationToken, int? maximumRounds, Action<string>? reportTimingRetry)
    {
        if (maximumRounds is <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRounds));
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("A time-division session cannot be restarted.");
        Exception? failure = null;
        try
        {
            // Prepare never enables an electrode path. Both devices must be known
            // quiescent before either is allowed to issue a finite start command.
            foreach (var device in devices) await device.PrepareAsync(cancellationToken).ConfigureAwait(false);
            foreach (var device in devices) await device.QuiesceAsync(cancellationToken).ConfigureAwait(false);
            var consecutiveTimingRetries = 0;
            for (long round = 1; !maximumRounds.HasValue || round <= maximumRounds.Value; round++)
            {
                var roundStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                cancellationToken.ThrowIfCancellationRequested();
                var captures = new Pseudo3dSlotCapture[2];
                try
                {
                    for (var slot = 0; slot < 2; slot++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await devices[1 - slot].QuiesceAsync(cancellationToken).ConfigureAwait(false);
                        Exception? stopFailure = null;
                        try
                        {
                            captures[slot] = await devices[slot].CaptureAsync(SessionId, round, slot, cancellationToken).ConfigureAwait(false);
                        }
                        catch (CompletedSlotShutdownException error)
                        {
                            captures[slot] = error.Capture;
                            stopFailure = error.InnerException!;
                        }
                        if (stopFailure is null)
                        {
                            using var offTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            try { await devices[slot].QuiesceAsync(offTimeout.Token).ConfigureAwait(false); }
                            catch (Exception error) { stopFailure = error; }
                        }
                        var completed = captures[slot].CompletedStatus;
                        var stamp = captures[slot].Block.TimeDivision;
                        if (captures[slot].SetLabel != devices[slot].SetLabel || stamp is null ||
                            stamp.SessionId != SessionId || stamp.Round != round || stamp.Slot != slot ||
                            stamp.Profile != Pseudo3dAcquisitionProfile.Version || stamp.FrequencyTuningWord != Pseudo3dAcquisitionProfile.FrequencyTuningWord)
                            throw new InvalidDataException("分时采集标记不匹配，禁止发布或继续调度。");
                        if (completed.State != Hardware.Dds.DdsScanState.Completed || completed.Running ||
                            completed.CurrentStep != 15 || completed.TargetCycles != Pseudo3dAcquisitionProfile.ScanFrames ||
                            completed.CompletedCycles != completed.TargetCycles)
                            throw new InvalidDataException("分时扫描没有确认精确完成，禁止切换至另一套设备。");
                        if (stopFailure is not null)
                        {
                            // Never hand off to the other device or publish a pair. Retain the
                            // verified finite burst for storage, explicitly excluded from pairing.
                            if (acceptSlot is not null)
                            {
                                var block = captures[slot].Block with { TimeDivision = stamp with { Qualified = false } };
                                try { await acceptSlot(captures[slot] with { Block = block }).ConfigureAwait(false); }
                                catch (Exception error) { throw new AggregateException(stopFailure, error); }
                            }
                            throw new AggregateException($"{devices[slot].SetLabel} 第 {round} 轮已采完，停止确认失败。", stopFailure);
                        }
                        if (acceptSlot is not null) await acceptSlot(captures[slot]).ConfigureAwait(false);
                    }
                }
                catch (Pseudo3dTimingUncertaintyException exception) when (
                    !cancellationToken.IsCancellationRequested && consecutiveTimingRetries < MaximumConsecutiveTimingRetries &&
                    (!maximumRounds.HasValue || round < maximumRounds.Value))
                {
                    // Never reuse the other layer from a rejected round. Cleanup
                    // errors and all non-timing failures still terminate the group.
                    foreach (var device in devices) await device.QuiesceAsync(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    consecutiveTimingRetries++;
                    reportTimingRetry?.Invoke($"分时第 {round} 轮无法配对，两套输出已关闭；" +
                        $"自动重试 {consecutiveTimingRetries}/{MaximumConsecutiveTimingRetries}。{exception.Message}");
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                // Round consumers only see pairs from the same round. Individual slot
                // admission above preserves the first layer if its peer fails.
                if (publishRound is not null)
                    await publishRound(captures[0], captures[1], cancellationToken).ConfigureAwait(false);
                consecutiveTimingRetries = 0;
                var remaining = TimeSpan.FromSeconds(1 / Pseudo3dAcquisitionProfile.TargetVolumesPerSecond) -
                    System.Diagnostics.Stopwatch.GetElapsedTime(roundStarted);
                if (remaining > TimeSpan.Zero && (!maximumRounds.HasValue || round < maximumRounds.Value))
                    await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A slot timeout is a hardware fault, even though the group cancels its
            // members during cleanup. Never finalize that run as an operator stop.
            failure = new TimeoutException("分时设备应答或采集超时，整组已停止。", exception);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            var cleanupFailures = new List<Exception>();
            foreach (var device in devices)
            {
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await device.QuiesceAsync(cleanupTimeout.Token).ConfigureAwait(false); }
                catch (Exception exception) { cleanupFailures.Add(exception); }
            }
            if (cleanupFailures.Count > 0)
            {
                if (failure is not null) cleanupFailures.Insert(0, failure);
                failure = new AggregateException("分时组已停止调度，部分停止确认失败。", cleanupFailures);
            }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
