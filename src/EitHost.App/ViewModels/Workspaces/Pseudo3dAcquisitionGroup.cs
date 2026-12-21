using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using EitHost.Core.Acquisition;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Demodulation;
using EitHost.Core.Hardware.Dds;
using EitHost.Core.Hardware.Usb2070;
using EitHost.Core.Reconstruction.Neural;
using EitHost.Core.Storage.Hdf5;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed record Pseudo3dRunSelection(bool Enabled, PairingSummaryItem? Lower, PairingSummaryItem? Upper);

internal sealed class Pseudo3dAcquisitionGroup
{
    private readonly object gate = new();
    private readonly string[] labels;
    private readonly Func<RealtimeImagingRunConfig, IUsb2070NativeApi, IPseudo3dTimeDivisionDevice>? createDevice;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Dictionary<string, Member> members = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? run;
    private Exception? processingFailure;
    private Exception? reportedFailure;
    private int exitedMembers;

    internal Pseudo3dAcquisitionGroup(string lower, string upper,
        Func<RealtimeImagingRunConfig, IUsb2070NativeApi, IPseudo3dTimeDivisionDevice>? createDevice = null)
    {
        if (string.IsNullOrWhiteSpace(lower) || string.IsNullOrWhiteSpace(upper) ||
            string.Equals(lower, upper, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("伪三维需要不同的上下层设备。");
        labels = [lower, upper];
        this.createDevice = createDevice;
    }

    internal Guid SessionId { get; } = Guid.NewGuid();
    internal NeuralPseudo3dPair? NeuralPair { get; init; }
    internal NeuralDeviceProfile? GetNeuralProfile(string label) => NeuralPair?.ForSlot(GetSlot(label));
    internal bool HasReported(Exception failure) => ReferenceEquals(Volatile.Read(ref reportedFailure), failure);
    internal int GetSlot(string label) => Array.FindIndex(labels, item => string.Equals(item, label, StringComparison.OrdinalIgnoreCase)) is var slot && slot >= 0
        ? slot : throw new ArgumentException("设备不是当前伪三维组成员。", nameof(label));
    internal bool Contains(string label) => labels.Contains(label, StringComparer.OrdinalIgnoreCase);
    internal void Cancel()
    {
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { ready.TrySetCanceled(); }
    }

    internal static DeviceRunParameterProfile ApplyProfile(DeviceRunParameterProfile parameters) => parameters with
    {
        DdsDacChannel = 1, DdsFrequencyHz = Pseudo3dAcquisitionProfile.FrequencyHz,
        DdsGain = Pseudo3dAcquisitionProfile.CurrentUa / 100, DdsPhaseDegrees = 0, DdsPgaGain = 1,
        ExcitationMode = DdsExcitationMode.Adjacent, ExcitationChannelCycles = Pseudo3dAcquisitionProfile.ChannelCycles,
        ExcitationScanTimes = Pseudo3dAcquisitionProfile.ScanFrames, ExcitationOverheadUs = 0,
        DemodDiscardLeadingCycles = Pseudo3dAcquisitionProfile.DiscardLeadingCycles,
        DemodDiscardTrailingCycles = Pseudo3dAcquisitionProfile.DiscardTrailingCycles,
        AcquisitionSampleRateHz = Pseudo3dAcquisitionProfile.SampleRateHz, AcquisitionRange = Usb2070AdRange.Bipolar5V,
        AcquisitionTriggerMode = Usb2070TriggerMode.Continue, AcquisitionTriggerSource = Usb2070TriggerSource.Software,
        AcquisitionTriggerDelay = 0, AcquisitionTriggerLength = 1024, AcquisitionTriggerLevel = 2048,
        AcquisitionReadSampleRows = 2048, RealtimeFramesPerBlock = 3, RealtimeMinimumAcceptedFrames = 3,
        RealtimeUseFrequencyDivisionLockIn = false
    };

    internal async Task RunMemberAsync(RealtimeImagingRunConfig config, RealtimeRunState state,
        IUsb2070NativeApi nativeApi, RealtimeAcquisitionLoopCallbacks callbacks, CancellationToken memberToken)
    {
        using var registration = memberToken.Register(Cancel);
        var member = new Member(config, state);
        Exception? failure = null;
        try
        {
            callbacks.BeginExperimentRun(config, state);
            callbacks.PublishSummary(config.SetLabel, $"{config.SetLabel} 同频分时启动中：等待两套就绪。");
            lock (gate)
            {
                if (!Contains(config.SetLabel) || !members.TryAdd(config.SetLabel, member))
                    throw new InvalidOperationException("分时组成员重复或不匹配。");
                if (members.Count == 2 && !cancellation.IsCancellationRequested) ready.TrySetResult();
            }
            // Cancellation can unblock an incomplete pair, but once ready both members
            // must join the same task before either finalizes its files and run status.
            await ready.Task.ConfigureAwait(false);
            Task shared;
            lock (gate) shared = run ??= Task.Run(() => RunCoreAsync(nativeApi, callbacks));
            await shared.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            failure = exception;
            Cancel();
            // Both members await the same task. One group fault should raise one alert.
            if (!ReferenceEquals(Interlocked.CompareExchange(ref reportedFailure, exception, null), exception))
            {
                callbacks.PublishStatus($"双设备分时组已停止，采集失败：{exception.Message}");
                callbacks.Diagnostic($"time-division group failure session={SessionId:D}: {exception}");
            }
        }
        finally
        {
            state.RequestStop();
            try { await state.RunCoordinator.WaitForConsumerAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception exception) { failure ??= exception; }
            if (state.ReconstructionTask is { IsCompleted: false } reconstructionTask)
            {
                try { await reconstructionTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (TimeoutException) { callbacks.Diagnostic($"{config.SetLabel} backend still stopping after hardware shutdown"); }
                catch (Exception exception) { failure ??= exception; }
            }
            var awaitingGeometry = state.FlushRemainingNeutral is not null;
            if (!awaitingGeometry)
                await state.CompleteVisualizationAsync(callbacks.Diagnostic).ConfigureAwait(false);
            if (config.PersistRawAcquisitionHdf5)
            {
                try
                {
                    await callbacks.CompleteRawPersistence(config, state, !member.RawWriteFailed).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                    callbacks.Diagnostic($"{config.SetLabel} raw persistence final checkpoint failed: {exception}");
                }
            }
            try { await callbacks.DrainDerivedPersistence().ConfigureAwait(false); }
            catch (Exception exception)
            {
                failure ??= exception;
                callbacks.Diagnostic($"{config.SetLabel} derived persistence queue failed: {exception}");
            }
            if (awaitingGeometry)
                await state.CompleteVisualizationAsync(callbacks.Diagnostic).ConfigureAwait(false);
            try
            {
                callbacks.CompleteExperimentRun(config, state, failure);
                callbacks.PublishSummary(config.SetLabel,
                    $"{config.SetLabel} 分时组已停止：blocks={state.BlocksProcessed}, high={state.HighQualityBlocks}, recon={state.ReconstructionFrames}。");
            }
            finally
            {
                try { await callbacks.CompleteUi(config, state).ConfigureAwait(false); }
                finally { if (Interlocked.Increment(ref exitedMembers) == 2) cancellation.Dispose(); }
            }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task RunCoreAsync(IUsb2070NativeApi nativeApi, RealtimeAcquisitionLoopCallbacks callbacks)
    {
        if (callbacks.ConsumeBlockStream is null) throw new InvalidOperationException("分时解调消费入口未配置。");
        var pair = labels.Select(label => members[label]).ToArray();
        var devices = new List<IPseudo3dTimeDivisionDevice>(2);
        var errors = new List<Exception>();
        var token = cancellation.Token;
        // Admit each confirmed slot independently. Disk writes normally overlap the next
        // scan. A full queue applies backpressure between slots with both outputs off.
        var captured = new RealtimePersistenceQueue<Pseudo3dSlotCapture>(4, async capture =>
        {
            var member = pair[capture.Block.TimeDivision!.Slot];
            if (member.SlotProcessingFailed) return;
            try { await ProcessSlotAsync(member, capture, callbacks, token).ConfigureAwait(false); }
            catch (Exception exception)
            {
                member.SlotProcessingFailed = true;
                RecordProcessingFailure(exception);
                // The other layer may already have completed its burst. Keep draining it.
            }
        });
        try
        {
            token.ThrowIfCancellationRequested();
            foreach (var member in pair)
            {
                var config = member.Config;
                devices.Add(createDevice?.Invoke(config, nativeApi) ?? new Pseudo3dTimeDivisionDevice(
                    nativeApi, config.UsbDevice, config.SetLabel, config.DdsPortName, diagnostic: callbacks.Diagnostic,
                    publishStatus: callbacks.PublishStatus));
            }
            var coordinator = new Pseudo3dTimeDivisionCoordinator(SessionId, devices);
            await coordinator.RunSlotsAsync(capture => captured.EnqueueAsync(capture).AsTask(), token, message =>
            {
                callbacks.Diagnostic(message);
                callbacks.PanelLog(message);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { errors.Add(exception); }
        finally
        {
            Cancel();
            try { await captured.CompleteAsync().ConfigureAwait(false); }
            catch (Exception exception) { errors.Add(exception); }
            foreach (var member in pair) member.Blocks.Writer.TryComplete();
            foreach (var device in devices)
            {
                try { await device.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { errors.Add(exception); }
            }
        }
        if (Volatile.Read(ref processingFailure) is { } failure) errors.Add(failure);
        if (errors.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors.Count > 1) throw new AggregateException("分时采集或清理时出现多个错误。", errors);
    }

    private void RecordProcessingFailure(Exception exception)
    {
        var failure = exception is OperationCanceledException
            ? new IOException("分时采集的数据处理意外取消。", exception) : exception;
        Interlocked.CompareExchange(ref processingFailure, failure, null);
        Cancel();
    }

    private async Task ProcessSlotAsync(Member member, Pseudo3dSlotCapture capture,
        RealtimeAcquisitionLoopCallbacks callbacks, CancellationToken token)
    {
        var config = member.Config;
        var state = member.State;
        if (state.ExecutionReceipt is null)
        {
            state.ExecutionReceipt = capture.Execution;
            callbacks.InitializeAdaptiveContact(config, state, capture.Execution);
            callbacks.RegisterExperimentConfig(config, state);
            state.RawRingAcquisitionMetadata = new Usb2070AcquisitionMetadata(
                config.AcquisitionSettings.SampleRateHz, config.AcquisitionSettings.Range,
                config.UsbDevice.AdBit, config.AcquisitionSettings.EnabledOneBasedChannels,
                config.AcquisitionSettings.TriggerMode, config.AcquisitionSettings.EffectiveTriggerSource);
            state.RawPreviewBuffer = new RealtimeRawChannelBuffer(Pseudo3dAcquisitionProfile.SampleRateHz * 2);
            var consumption = callbacks.ConsumeBlockStream!(config, state, member.Blocks.Reader.ReadAllAsync(), token);
            state.RunCoordinator.AttachConsumer(consumption);
            _ = consumption.ContinueWith(completed =>
            {
                Volatile.Write(ref member.ConsumerStopped, true);
                member.Blocks.Writer.TryComplete(completed.Exception?.GetBaseException());
                if (token.IsCancellationRequested && !completed.IsFaulted) return;
                var error = completed.Exception?.GetBaseException() ??
                    new InvalidOperationException("分时解调消费者提前退出，整组已停止。");
                RecordProcessingFailure(error);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        var start = member.NextSample;
        var rows = capture.Raw.GetLength(0);
        var block = capture.Block with
        {
            StartSampleIndex = start + capture.Block.StartSampleIndex,
            EndSampleIndex = start + capture.Block.EndSampleIndex
        };
        state.RawPreviewBuffer!.Append(capture.Raw, start, channelIndex: 0);
        if (config.PersistRawAcquisitionHdf5)
        {
            using var batch = RealtimeRawBatch<RealtimeRawPersistenceContext>.CopyFromRows(
                new(config.Pairing, config.ExcitationMetadata with { Execution = capture.Execution, ScanStatus = capture.CompletedStatus },
                    state.RawRingAcquisitionMetadata!), capture.Raw, checked((int)block.TimeDivision!.Round - 1),
                start, start + rows, capture.CaptureStartedAt, "pseudo3d-time-division", SlotBoundaries(capture, start, rows));
            try { await callbacks.PersistRawBatch(batch, config, state).ConfigureAwait(false); }
            catch
            {
                member.RawWriteFailed = true;
                throw;
            }
        }
        member.NextSample += rows;
        state.TotalRawSamples = member.NextSample;
        if (!Volatile.Read(ref member.ConsumerStopped))
        {
            try { await member.Blocks.Writer.WriteAsync(block, config.PersistAllDemodulatedBlocks ? CancellationToken.None : token).ConfigureAwait(false); }
            catch (ChannelClosedException) when (Volatile.Read(ref member.ConsumerStopped)) { }
            catch (OperationCanceledException) when (!config.PersistAllDemodulatedBlocks && token.IsCancellationRequested) { }
        }
        if (block.TimeDivision!.TimingUncertaintyMilliseconds > Pseudo3dTimingUncertaintyException.MaximumMilliseconds)
            callbacks.Diagnostic($"{config.SetLabel} 分时第 {block.TimeDivision.Round} 轮时序超限，跳过双层配对，按正常时隙继续激励。");
        callbacks.Diagnostic($"{config.SetLabel} tdm round={block.TimeDivision!.Round} slot={block.TimeDivision.Slot} high={block.IsHighQuality} " +
            $"midpoint={block.TimeDivision.SampleMidpoint:O} uncertainty_ms={block.TimeDivision.TimingUncertaintyMilliseconds:0.000} " +
            $"completed={capture.CompletedStatus.CompletedCycles}");
    }

    private static RawAcquisitionDiscontinuityEvent[] SlotBoundaries(Pseudo3dSlotCapture capture, long start, int rows)
    {
        var stamp = capture.Block.TimeDivision!;
        var endTime = capture.CaptureStartedAt + TimeSpan.FromSeconds((double)rows / Pseudo3dAcquisitionProfile.SampleRateHz);
        if (capture.FiniteScan is { } window)
        {
            var finite = new Pseudo3dFiniteScanProvenance(stamp, start, start + rows,
                start + capture.AnalysisStartRow, start + capture.AnalysisEndRow, window);
            return [new(start, start + rows, endTime, JsonSerializer.Serialize(finite))];
        }

        var provenance = JsonSerializer.Serialize(new
        {
            kind = "pseudo3d-time-division-excluded", stamp, rawStart = start, rawEnd = start + rows,
            analysisStart = start + capture.AnalysisStartRow, analysisEnd = start + capture.AnalysisEndRow,
            finiteScan = capture.FiniteScan
        });
        return new[]
        {
            new RawAcquisitionDiscontinuityEvent(start, start + capture.AnalysisStartRow,
                capture.CaptureStartedAt + TimeSpan.FromSeconds((double)capture.AnalysisStartRow / Pseudo3dAcquisitionProfile.SampleRateHz), provenance),
            new RawAcquisitionDiscontinuityEvent(start + capture.AnalysisEndRow, start + rows, endTime, provenance)
        }.Where(item => item.EndSampleIndex > item.StartSampleIndex).ToArray();
    }

    private sealed class Member(RealtimeImagingRunConfig config, RealtimeRunState state)
    {
        internal RealtimeImagingRunConfig Config { get; } = config;
        internal RealtimeRunState State { get; } = state;
        internal long NextSample;
        internal bool RawWriteFailed;
        internal bool SlotProcessingFailed;
        internal bool ConsumerStopped;
        internal Channel<RealtimeDemodulatedBlock> Blocks { get; } = Channel.CreateBounded<RealtimeDemodulatedBlock>(
            new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    }
}
