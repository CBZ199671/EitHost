using System.Collections.Concurrent;
using EitHost.Core.Acquisition;
using EitHost.Core.Domain;
using EitHost.Core.Hardware.Dds;
using EitHost.Core.Hardware.Usb2070;
using EitHost.Core.Storage.Hdf5;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed class AcquisitionSessionController : IDisposable
{
    private static readonly TimeSpan DefaultOperatorStopWaitTimeout = TimeSpan.FromMilliseconds(2800);

    private readonly IUsb2070NativeApi nativeApi;
    private readonly Func<bool> memoryPressureProbe;
    private readonly Func<ActiveBufferedAcquisitionSession<PairingSummaryItem>, ushort[], DateTimeOffset, string, BufferedAcquisitionAutoFlushResult> autoFlush;
    private readonly Action<ActiveBufferedAcquisitionSession<PairingSummaryItem>, long, long>? valuesDropped;
    private readonly Action<string> log;
    private readonly TimeSpan operatorStopWaitTimeout;
    private readonly ConcurrentDictionary<string, ActiveBufferedAcquisitionSession<PairingSummaryItem>> sessions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ActiveBufferedAcquisitionSession<PairingSummaryItem>> stoppingSessions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CapturedRawBlock> captures =
        new(StringComparer.OrdinalIgnoreCase);
    // Writes can finish out of order. Never join two failed buffers, since a
    // successfully saved run may separate them. Only failed writes need a retry.
    private readonly ConcurrentDictionary<CapturedRawBlock, byte> pendingRecovery =
        new(ReferenceEqualityComparer.Instance);
    private int disposeStarted;
    private PendingHardwareOperation? pendingOperation;

    // A scan opens USB handles, and sync-start owns them before the sessions
    // can be handed off. Neither phase is represented by the live session map.
    internal bool IsHardwareBusy => Volatile.Read(ref pendingOperation) is not null || IsStoppingAll;
    internal bool IsStoppingAll { get; set; }

    internal async Task RunExclusiveAsync(
        Func<CancellationToken, Task> action, Action notifyState, bool requireIdleReaders = true)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        using var cancellation = new CancellationTokenSource();
        var pending = new PendingHardwareOperation(cancellation, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if ((requireIdleReaders && ActiveCount != 0) || IsStoppingAll ||
            Interlocked.CompareExchange(ref pendingOperation, pending, null) is not null)
            throw new InvalidOperationException("设备正在使用，请等待当前操作完成。");
        try
        {
            notifyState();
            await action(cancellation.Token).ConfigureAwait(true);
        }
        finally
        {
            Interlocked.CompareExchange(ref pendingOperation, null, pending);
            pending.Completion.TrySetResult();
            if (!IsDisposed) notifyState();
        }
    }

    internal Task CancelPendingOperationAsync()
    {
        var pending = Volatile.Read(ref pendingOperation);
        if (pending is null) return Task.CompletedTask;
        try { pending.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        return pending.Completion.Task;
    }

    private sealed record PendingHardwareOperation(CancellationTokenSource Cancellation, TaskCompletionSource Completion);

    internal AcquisitionSessionController(
        IUsb2070NativeApi nativeApi,
        Func<bool> memoryPressureProbe,
        Func<ActiveBufferedAcquisitionSession<PairingSummaryItem>, ushort[], DateTimeOffset, string, BufferedAcquisitionAutoFlushResult> autoFlush,
        Action<ActiveBufferedAcquisitionSession<PairingSummaryItem>, long, long>? valuesDropped,
        Action<string> log,
        TimeSpan? operatorStopWaitTimeout = null)
    {
        this.nativeApi = nativeApi ?? throw new ArgumentNullException(nameof(nativeApi));
        this.memoryPressureProbe = memoryPressureProbe ?? throw new ArgumentNullException(nameof(memoryPressureProbe));
        this.autoFlush = autoFlush ?? throw new ArgumentNullException(nameof(autoFlush));
        this.valuesDropped = valuesDropped;
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        if (operatorStopWaitTimeout is { } configuredOperatorStopWaitTimeout &&
            configuredOperatorStopWaitTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(operatorStopWaitTimeout));
        }

        this.operatorStopWaitTimeout = operatorStopWaitTimeout ?? DefaultOperatorStopWaitTimeout;
    }

    internal int ActiveCount => sessions.Count + stoppingSessions.Count;

    internal int CaptureCount => pendingRecovery.IsEmpty ? captures.Count : GetCaptures().Count;

    internal bool HasPendingRecovery => !pendingRecovery.IsEmpty;
    internal bool IsAutoSavePaused => sessions.Values.Any(s => s.AutoSaveWriteFailed);

    internal void RetainFailedWrite(CapturedRawBlock capture) => pendingRecovery.TryAdd(capture, 0);

    internal IReadOnlyList<CapturedRawBlock> PendingRecovery(string setLabel) =>
        pendingRecovery.Keys.Where(capture => string.Equals(capture.Pairing.Title, setLabel, StringComparison.OrdinalIgnoreCase))
            .OrderBy(capture => capture.CapturedAt).ToArray();

    internal void AcknowledgeSavedCapture(CapturedRawBlock capture)
    {
        if (pendingRecovery.TryRemove(capture, out _))
            captures.TryRemove(new KeyValuePair<string, CapturedRawBlock>(capture.Pairing.Title, capture));
    }

    internal Task DrainTask { get; private set; } = Task.CompletedTask;

    internal event Action<string, string?>? BackgroundStopFinished;

    internal IReadOnlyCollection<string> ActiveSetLabels => sessions.Keys
        .Concat(stoppingSessions.Keys)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal bool IsActive(string setLabel) => sessions.ContainsKey(setLabel) || stoppingSessions.ContainsKey(setLabel);

    internal bool IsStopping(string setLabel) => stoppingSessions.ContainsKey(setLabel);

    internal bool CanStop(string setLabel) =>
        sessions.ContainsKey(setLabel) && !stoppingSessions.ContainsKey(setLabel);

    internal bool HasCapture(string setLabel) => captures.ContainsKey(setLabel) ||
        pendingRecovery.Any(pair => string.Equals(pair.Key.Pairing.Title, setLabel, StringComparison.OrdinalIgnoreCase));

    internal bool TryGetCapture(string setLabel, out CapturedRawBlock capture) =>
        captures.TryGetValue(setLabel, out capture!);

    internal IReadOnlyList<CapturedRawBlock> GetCaptures()
    {
        var retry = pendingRecovery.Keys;
        var recovering = retry.Select(item => item.Pairing.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return captures.Values.Where(item => !recovering.Contains(item.Pairing.Title)).Concat(retry)
            .OrderBy(capture => capture.Pairing.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(capture => capture.CapturedAt)
            .ToArray();
    }

    internal HardwareSyncController CreateSyncController(
        PairingSummaryItem pairing,
        Usb2070Device usbDevice,
        string ddsPortName,
        DdsExcitationSettings excitationSettings,
        Usb2070AcquisitionSettings acquisitionSettings,
        Usb2070AcquisitionMetadata fallbackAcquisitionMetadata,
        Hdf5ExcitationMetadata excitationMetadata,
        AcquisitionBufferPolicy bufferPolicy)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        ArgumentNullException.ThrowIfNull(usbDevice);
        ArgumentException.ThrowIfNullOrWhiteSpace(ddsPortName);
        ArgumentNullException.ThrowIfNull(excitationSettings);
        ArgumentNullException.ThrowIfNull(acquisitionSettings);
        ArgumentNullException.ThrowIfNull(fallbackAcquisitionMetadata);
        ArgumentNullException.ThrowIfNull(excitationMetadata);
        ArgumentNullException.ThrowIfNull(bufferPolicy);
        return new HardwareSyncController(
            pairing,
            nativeApi,
            usbDevice,
            ddsPortName,
            excitationSettings,
            acquisitionSettings,
            fallbackAcquisitionMetadata,
            excitationMetadata,
            bufferPolicy.ReadValueCount,
            bufferPolicy.AutoFlushByteThreshold,
            bufferPolicy.MaxBufferedByteCount,
            bufferPolicy.ReadLoopIdleDelay,
            bufferPolicy.CompressionStartByteThreshold,
            bufferPolicy.CompressionYieldDelay,
            memoryPressureProbe,
            autoFlush,
            valuesDropped);
    }

    internal void RecordCapture(CapturedRawBlock capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        captures[capture.Pairing.Title] = capture;
    }

    internal void Start(
        PairingSummaryItem pairing,
        Usb2070Device device,
        Usb2070AcquisitionSettings settings,
        Usb2070AcquisitionMetadata fallbackMetadata,
        Hdf5ExcitationMetadata excitation,
        AcquisitionBufferPolicy bufferPolicy)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (IsHardwareBusy)
            throw new InvalidOperationException("设备正在使用，请等待当前操作完成。");
        if (IsActive(pairing.Title))
        {
            throw new InvalidOperationException($"{pairing.Title} 已经在采集中。");
        }

        Usb2070Session? session = null;
        try
        {
            session = new Usb2070Service(nativeApi).Open(device);
            session.StartAcquisition(settings);
            var metadata = session.LastAcquisitionMetadata ?? fallbackMetadata;
            var activeSession = new ActiveBufferedAcquisitionSession<PairingSummaryItem>(
                pairing,
                session,
                metadata,
                excitation,
                bufferPolicy.ReadValueCount,
                bufferPolicy.AutoFlushByteThreshold,
                bufferPolicy.MaxBufferedByteCount,
                bufferPolicy.ReadLoopIdleDelay,
                bufferPolicy.CompressionStartByteThreshold,
                bufferPolicy.CompressionYieldDelay,
                memoryPressureProbe,
                autoFlush,
                valuesDropped);
            session = null;
            if (!sessions.TryAdd(pairing.Title, activeSession))
            {
                activeSession.Dispose();
                throw new InvalidOperationException($"{pairing.Title} 已经在采集中。");
            }

            _ = ObserveReaderAsync(activeSession);
            log($"{DateTime.Now:HH:mm:ss} {pairing.Title} AD buffer start {settings.SampleRateHz}Hz {settings.Range}");
        }
        catch
        {
            session?.Dispose();
            throw;
        }
    }

    internal void AdoptStartedSession(
        string setLabel,
        ActiveBufferedAcquisitionSession<PairingSummaryItem> session)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(setLabel);
        ArgumentNullException.ThrowIfNull(session);
        if (IsActive(setLabel))
        {
            throw new InvalidOperationException($"{setLabel} 已经在采集中。");
        }

        if (!sessions.TryAdd(setLabel, session))
        {
            throw new InvalidOperationException($"{setLabel} 已经在采集中。");
        }
        _ = ObserveReaderAsync(session);
    }

    private async Task ObserveReaderAsync(ActiveBufferedAcquisitionSession<PairingSummaryItem> session)
    {
        // The controller is started/adopted on the UI context. Return to it
        // even if the first read failed before the session could be registered.
        await Task.Yield();
        await session.ReaderCompletion.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (IsDisposed || (session.ReaderFailure is null && !session.ReaderCompletion.IsFaulted)) return;
        var pairing = session.Pairing;
        string? summary;
        try
        {
            var result = await StopAsync(pairing, "AD reader stopped", session).ConfigureAwait(true);
            if (!result.WasActive || result.IsDraining) return;
            summary = result.CaptureSummary;
        }
        catch (Exception ex)
        {
            summary = $"{pairing.Title} 采集中断：{ex.Message}";
            LogLifecycleBestEffort(summary);
        }
        if (!IsDisposed && !IsActive(pairing.Title))
            BackgroundStopFinished?.Invoke(pairing.Title, summary);
    }

    internal async Task<CapturedRawBlock> CaptureAsync(
        PairingSummaryItem pairing,
        Usb2070Device device,
        Usb2070AcquisitionSettings settings,
        Usb2070AcquisitionMetadata fallbackMetadata,
        Hdf5ExcitationMetadata excitation,
        int readSampleRows)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (IsHardwareBusy)
            throw new InvalidOperationException("设备正在使用，请等待当前操作完成。");
        if (IsStopping(pairing.Title))
            throw new InvalidOperationException($"{pairing.Title} 正在停止采集，请等待清理完成。");
        if (sessions.TryGetValue(pairing.Title, out var activeSession))
        {
            await activeSession.WaitForBufferedDataAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
            if (!sessions.TryGetValue(pairing.Title, out var current) || !ReferenceEquals(current, activeSession))
                throw new InvalidOperationException($"{pairing.Title} 采集会话已结束，请重新读取。");
            if (activeSession.BufferedValueCount <= 0)
            {
                throw new InvalidOperationException($"{pairing.Title} 当前内存缓存为空，数据可能已自动保存为 HDF5。");
            }

            return CaptureBuffered(activeSession, "AD memory snapshot");
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(readSampleRows);
        Usb2070Session? session = null;
        try
        {
            session = new Usb2070Service(nativeApi).Open(device);
            session.StartAcquisition(settings);
            var metadata = session.LastAcquisitionMetadata ?? fallbackMetadata;
            var rawValueCount = checked((uint)(readSampleRows * Usb2070Constants.RequiredMeasurementChannelCount));
            var buffer = new ushort[rawValueCount];
            var readCount = session.ReadContiguous(buffer, rawValueCount);
            var capture = CreateCapturedRawBlock(
                pairing,
                DateTimeOffset.Now,
                buffer.Take((int)readCount).ToArray(),
                excitation,
                metadata);
            captures[pairing.Title] = capture;
            log($"{DateTime.Now:HH:mm:ss} {pairing.Title} AD one-shot read {readCount} values / {capture.AdcCounts.GetLength(0)} rows");
            session.StopAcquisition();
            return capture;
        }
        finally
        {
            session?.Dispose();
        }
    }

    internal async Task<AcquisitionStopOutcome> StopAsync(PairingSummaryItem pairing, string? logMessage,
        ActiveBufferedAcquisitionSession<PairingSummaryItem>? expectedSession = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (!sessions.TryGetValue(pairing.Title, out var activeSession)
            || (expectedSession is not null && !ReferenceEquals(expectedSession, activeSession))
            || !stoppingSessions.TryAdd(pairing.Title, activeSession))
        {
            return new AcquisitionStopOutcome(false, null);
        }

        if (!sessions.TryRemove(new KeyValuePair<string, ActiveBufferedAcquisitionSession<PairingSummaryItem>>(pairing.Title, activeSession)))
        {
            stoppingSessions.TryRemove(pairing.Title, out _);
            return new AcquisitionStopOutcome(false, null);
        }

        var stopTask = activeSession.StopAsync();
        if (!stopTask.IsCompleted)
        {
            var completed = await Task.WhenAny(
                stopTask,
                Task.Delay(operatorStopWaitTimeout)).ConfigureAwait(true);
            if (completed != stopTask)
            {
                _ = FinalizeStoppingInBackgroundAsync(pairing, activeSession, stopTask, logMessage);
                var drainingSummary =
                    $"{pairing.Title} 停止请求已发送；读取或自动落盘任务仍在退出，正在后台安全清理，完成前不可重新启动。";
                LogLifecycleBestEffort(
                    $"{DateTime.Now:HH:mm:ss} {pairing.Title} AD stop draining in background");
                return new AcquisitionStopOutcome(true, drainingSummary, IsDraining: true);
            }
        }

        return await FinalizeStoppingSessionAsync(
            pairing,
            activeSession,
            stopTask,
            logMessage).ConfigureAwait(true);
    }

    private async Task FinalizeStoppingInBackgroundAsync(
        PairingSummaryItem pairing,
        ActiveBufferedAcquisitionSession<PairingSummaryItem> activeSession,
        Task stopTask,
        string? logMessage)
    {
        string? summary = null;
        try
        {
            var result = await FinalizeStoppingSessionAsync(
                pairing,
                activeSession,
                stopTask,
                logMessage).ConfigureAwait(true);
            summary = result.CaptureSummary;
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                LogLifecycleBestEffort(
                    $"{DateTime.Now:HH:mm:ss} {pairing.Title} AD background stop failed {ex.Message}");
                summary = $"{pairing.Title} 采集收尾失败：{ex.Message}";
            }
        }
        finally
        {
            if (!IsDisposed && !IsActive(pairing.Title))
                BackgroundStopFinished?.Invoke(pairing.Title, summary);
        }
    }

    private async Task<AcquisitionStopOutcome> FinalizeStoppingSessionAsync(
        PairingSummaryItem pairing,
        ActiveBufferedAcquisitionSession<PairingSummaryItem> activeSession,
        Task stopTask,
        string? logMessage)
    {
        try
        {
            await stopTask.ConfigureAwait(true);
            string summary;
            var recovery = activeSession.AutoSaveWriteFailed || PendingRecovery(pairing.Title).Count > 0;
            if (activeSession.BufferedValueCount > 0)
            {
                var capture = CaptureBuffered(activeSession, logMessage ?? "AD buffer stop");
                if (recovery) RetainFailedWrite(capture);
                summary = $"{pairing.Title} 内存采集 {capture.AdcCounts.GetLength(0)} 行 x {capture.AdcCounts.GetLength(1)} 通道";
            }
            else if (activeSession.AutoFlushResults.Count > 0)
            {
                var savedRows = activeSession.AutoFlushResults.Sum(result => result.RowCount);
                summary = $"{pairing.Title} 已自动保存 {savedRows} 行 x {Usb2070Constants.RequiredMeasurementChannelCount} 通道，内存缓存已清空。";
                log($"{DateTime.Now:HH:mm:ss} {logMessage ?? $"{pairing.Title} AD buffer stop"} auto-saved {activeSession.AutoFlushResults.Count} files / {savedRows} rows");
            }
            else if (recovery)
            {
                summary = pairing.Title;
            }
            else
            {
                summary = $"{pairing.Title} 未采集到有效数据。";
                log($"{DateTime.Now:HH:mm:ss} {logMessage ?? $"{pairing.Title} AD buffer stop"} no buffered data");
            }

            if (recovery && PendingRecovery(pairing.Title).Count > 0)
                summary += " · 自动保存失败，未写入的数据已转入补存列表。";
            if (activeSession.DroppedValueCount > 0)
                summary += $" · 缓冲区已覆盖 {activeSession.DroppedValueCount / Usb2070Constants.RequiredMeasurementChannelCount} 行。";
            if (activeSession.ReaderFailure is { } readError)
                summary += $" · 采集中断：{readError.Message}";
            return new AcquisitionStopOutcome(true, summary, IsDraining: false);
        }
        finally
        {
            try
            {
                if (!IsDisposed)
                {
                    LogStopWarnings(pairing, activeSession);
                }
            }
            finally
            {
                try { activeSession.Dispose(); }
                finally { stoppingSessions.TryRemove(pairing.Title, out _); }
            }
        }
    }

    internal Task<BufferedAcquisitionAutoFlushResult> WaitForFirstAutoFlushAsync(
        string setLabel,
        TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(setLabel);
        if (!sessions.TryGetValue(setLabel, out var activeSession)
            && !stoppingSessions.TryGetValue(setLabel, out activeSession))
        {
            throw new InvalidOperationException($"{setLabel} 当前没有正在采集或停止中的会话。");
        }

        return activeSession.WaitForFirstAutoFlushAsync(timeout);
    }

    internal bool TryGetRecentPreview(
        string? preferredSetLabel,
        int maxValueCount,
        out BufferedAcquisitionPreviewData preview)
    {
        preview = default!;
        KeyValuePair<string, ActiveBufferedAcquisitionSession<PairingSummaryItem>> selected;
        if (!string.IsNullOrWhiteSpace(preferredSetLabel)
            && sessions.TryGetValue(preferredSetLabel, out var preferred))
        {
            selected = new KeyValuePair<string, ActiveBufferedAcquisitionSession<PairingSummaryItem>>(
                preferredSetLabel,
                preferred);
        }
        else
        {
            selected = sessions.FirstOrDefault();
            if (selected.Value is null)
            {
                return false;
            }
        }

        preview = new BufferedAcquisitionPreviewData(
            selected.Key,
            selected.Value.SnapshotRecentValues(maxValueCount),
            selected.Value.Excitation,
            selected.Value.Acquisition);
        return true;
    }

    internal IReadOnlyList<PairingSummaryItem> GetActivePairings() =>
        sessions.Values.Concat(stoppingSessions.Values).Select(session => session.Pairing)
            .DistinctBy(pairing => pairing.Title, StringComparer.OrdinalIgnoreCase).ToArray();

    internal void UpdateExcitationMetadata(
        string setLabel,
        DdsExecutionReceipt execution,
        DdsScanStatus? status)
    {
        if (!sessions.TryGetValue(setLabel, out var activeSession))
        {
            return;
        }

        activeSession.UpdateExcitationMetadata(
            activeSession.Excitation with
            {
                Execution = execution,
                ScanStatus = status
            });
    }

    internal long GetBufferedValueCount(string setLabel)
    {
        if (sessions.TryGetValue(setLabel, out var session)
            || stoppingSessions.TryGetValue(setLabel, out session))
        {
            return session.BufferedValueCount;
        }

        return 0;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0)
        {
            return;
        }

        var sessionsToDispose = sessions.Values
            .Concat(stoppingSessions.Values)
            .DistinctBy(session => session, ReferenceEqualityComparer.Instance)
            .ToArray();
        // Dispose has a short synchronous wait, but process shutdown must observe
        // the real stop tasks, including in-flight writes and their UI receipts.
        DrainTask = Task.WhenAll(sessionsToDispose.Select(async session =>
        {
            await session.StopAsync().ConfigureAwait(false);
            if (session.AutoFlushFailures.Count > 0)
            {
                throw new AggregateException($"{session.Pairing.Title} 自动保存失败。", session.AutoFlushFailures);
            }
        }));
        sessions.Clear();
        stoppingSessions.Clear();
        foreach (var session in sessionsToDispose)
        {
            session.Dispose();
        }
    }

    private bool IsDisposed => Volatile.Read(ref disposeStarted) != 0;

    private CapturedRawBlock CaptureBuffered(
        ActiveBufferedAcquisitionSession<PairingSummaryItem> activeSession,
        string actionName)
    {
        var values = activeSession.SnapshotValues();
        var capture = CreateCapturedRawBlock(
            activeSession.Pairing,
            activeSession.StartedAt,
            values,
            activeSession.Excitation,
            activeSession.Acquisition);
        captures[activeSession.Pairing.Title] = capture;
        log($"{DateTime.Now:HH:mm:ss} {activeSession.Pairing.Title} {actionName} {values.Length} values / {capture.AdcCounts.GetLength(0)} rows");
        return capture;
    }

    private void LogStopWarnings(
        PairingSummaryItem pairing,
        ActiveBufferedAcquisitionSession<PairingSummaryItem> activeSession)
    {
        if (activeSession.ReaderFailure is not null)
        {
            log($"{DateTime.Now:HH:mm:ss} {pairing.Title} AD reader warning {activeSession.ReaderFailure.Message}");
        }

        if (activeSession.StopFailure is not null)
        {
            log($"{DateTime.Now:HH:mm:ss} {pairing.Title} AD stop warning {activeSession.StopFailure.Message}");
        }

        if (activeSession.DroppedValueCount > 0)
        {
            log($"{DateTime.Now:HH:mm:ss} {pairing.Title} memory ring dropped {activeSession.DroppedValueCount} oldest values");
        }

        foreach (var failure in activeSession.AutoFlushFailures)
        {
            log($"{DateTime.Now:HH:mm:ss} {pairing.Title} auto-save warning {failure.Message}");
        }

        foreach (var failure in activeSession.CompressionFailures)
        {
            log($"{DateTime.Now:HH:mm:ss} {pairing.Title} memory compression warning {failure.Message}");
        }
    }

    private void LogLifecycleBestEffort(string message)
    {
        try
        {
            log(message);
        }
        catch
        {
            // A UI/log sink cannot own or interrupt the USB cleanup lifecycle.
        }
    }

    internal static CapturedRawBlock CreateCapturedRawBlock(
        PairingSummaryItem pairing,
        DateTimeOffset capturedAt,
        IReadOnlyList<ushort> values,
        Hdf5ExcitationMetadata excitation,
        Usb2070AcquisitionMetadata acquisition)
    {
        ArgumentNullException.ThrowIfNull(values);
        var usableValueCount = values.Count - (values.Count % Usb2070Constants.RequiredMeasurementChannelCount);
        if (usableValueCount <= 0)
        {
            throw new InvalidOperationException($"{pairing.Title} 尚未采集到完整的 16 通道数据行。");
        }

        var matrix = RawAdcMatrix.FromInterleaved(values, usableValueCount);
        return new CapturedRawBlock(pairing, capturedAt, matrix, excitation, acquisition);
    }
}

internal sealed record AcquisitionBufferPolicy(
    int ReadValueCount,
    long AutoFlushByteThreshold,
    long MaxBufferedByteCount,
    TimeSpan ReadLoopIdleDelay,
    long CompressionStartByteThreshold,
    TimeSpan CompressionYieldDelay);

internal sealed record AcquisitionStopOutcome(
    bool WasActive,
    string? CaptureSummary,
    bool IsDraining = false);

internal sealed record BufferedAcquisitionPreviewData(
    string SetLabel,
    ushort[] Values,
    Hdf5ExcitationMetadata Excitation,
    Usb2070AcquisitionMetadata Acquisition);

internal sealed record CapturedRawBlock(
    PairingSummaryItem Pairing,
    DateTimeOffset CapturedAt,
    ushort[,] AdcCounts,
    Hdf5ExcitationMetadata Excitation,
    Usb2070AcquisitionMetadata Acquisition);
