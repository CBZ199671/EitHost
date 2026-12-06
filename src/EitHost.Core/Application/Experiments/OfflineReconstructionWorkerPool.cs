using EitHost.Core.Storage.Catalog;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using EitHost.Core.Reconstruction;

namespace EitHost.Core.Application.Experiments;

internal sealed record OfflineReconstructionWorkItem(
    int SegmentNumber,
    int SequenceNumber,
    Func<RealtimeReconstructionRequest> CreateRequest);

internal sealed record OfflineReconstructionWorkerResult(
    int SequenceNumber,
    RealtimeReconstructionRequest Request,
    RealtimeReconstructionResult Result);

/// <summary>
/// Requests within a Kalman reset segment stay on one worker and in order. A bounded shared
/// result channel lets the host persist completed frames from any segment without holding an
/// entire segment in memory or making later workers wait for an earlier long segment.
/// </summary>
internal sealed class OfflineReconstructionWorkerPool : IAsyncDisposable
{
    private const int BufferedResults = 16;
    private const int SequenceBatchSize = 16;
    private readonly ConcurrentQueue<SegmentWork> pendingSegments;
    private readonly Channel<OfflineReconstructionWorkerResult> results;
    private readonly CancellationTokenSource stop;
    private readonly Task[] workers;
    private Exception? failure;

    private OfflineReconstructionWorkerPool(
        IReadOnlyList<OfflineReconstructionWorkItem> work,
        Func<IRealtimeReconstructionBackend?> backendFactory,
        CancellationToken cancellationToken,
        int? maxWorkers)
    {
        var segments = work.GroupBy(item => item.SegmentNumber)
            .Select(group => new SegmentWork(group.ToArray()))
            .ToArray();
        pendingSegments = new ConcurrentQueue<SegmentWork>(segments);
        results = Channel.CreateBounded<OfflineReconstructionWorkerResult>(
            new BoundedChannelOptions(BufferedResults)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workerCount = Math.Min(segments.Length, maxWorkers ?? Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
        var backends = new List<IRealtimeReconstructionBackend>();
        try
        {
            for (var index = 0; index < workerCount; index++)
            {
                backends.Add(backendFactory() ?? throw new InvalidOperationException(
                    "Offline backend factory returned null after the first worker."));
            }

            workers = backends.Select(worker => Task.Run(() => RunWorkerAsync(worker))).ToArray();
        }
        catch
        {
            stop.Dispose();
            foreach (var backend in backends)
            {
                backend.Dispose();
            }

            throw;
        }
    }

    public static OfflineReconstructionWorkerPool? Start(
        IReadOnlyList<OfflineReconstructionWorkItem> work,
        Func<IRealtimeReconstructionBackend?>? backendFactory,
        CancellationToken cancellationToken,
        int? maxWorkers = null)
    {
        if (maxWorkers is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWorkers));
        }

        if (work.Count == 0 || backendFactory is null)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        // A supplied backend may have no independent-worker implementation.
        var first = backendFactory();
        if (first is null)
        {
            return null;
        }

        try
        {
            return new OfflineReconstructionWorkerPool(work, CreateBackend, cancellationToken, maxWorkers);
        }
        catch
        {
            first?.Dispose();
            throw;
        }

        IRealtimeReconstructionBackend? CreateBackend()
        {
            if (first is not null)
            {
                var result = first;
                first = null;
                return result;
            }

            return backendFactory();
        }
    }

    public async ValueTask<OfflineReconstructionWorkerResult> ReadNextAsync()
    {
        try
        {
            return await results.Reader.ReadAsync(stop.Token).ConfigureAwait(false);
        }
        catch (Exception) when (Volatile.Read(ref failure) is { })
        {
            ExceptionDispatchInfo.Capture(Volatile.Read(ref failure)!).Throw();
            throw;
        }
    }

    public async Task WaitForCompletionAsync()
    {
        await Task.WhenAll(workers).ConfigureAwait(false);
        if (Volatile.Read(ref failure) is { } error)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
        }
    }

    private async Task RunWorkerAsync(IRealtimeReconstructionBackend backend)
    {
        try
        {
            while (pendingSegments.TryDequeue(out var segment))
            {
                for (var offset = 0; offset < segment.Items.Length;)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var count = Math.Min(SequenceBatchSize, segment.Items.Length - offset);
                    if (backend is IOfflineReconstructionSequenceBackend sequenceBackend)
                    {
                        var requests = new RealtimeReconstructionRequest[count];
                        for (var index = 0; index < count; index++)
                        {
                            requests[index] = segment.Items[offset + index].CreateRequest();
                        }

                        var batch = await sequenceBackend.ReconstructSequenceAsync(
                            requests, stop.Token).ConfigureAwait(false);
                        if (batch.Count != count)
                        {
                            throw new InvalidDataException(
                                $"Offline sequence worker returned {batch.Count}/{count} frames.");
                        }

                        for (var index = 0; index < count; index++)
                        {
                            await results.Writer.WriteAsync(
                                new OfflineReconstructionWorkerResult(
                                    segment.Items[offset + index].SequenceNumber,
                                    requests[index], batch[index]),
                                stop.Token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        var item = segment.Items[offset];
                        var request = item.CreateRequest();
                        var result = await backend.ReconstructAsync(request, stop.Token).ConfigureAwait(false);
                        await results.Writer.WriteAsync(
                            new OfflineReconstructionWorkerResult(item.SequenceNumber, request, result),
                            stop.Token).ConfigureAwait(false);
                        count = 1;
                    }

                    offset += count;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // User cancellation and another worker's failure both stop the pool.
        }
        catch (Exception ex)
        {
            if (Interlocked.CompareExchange(ref failure, ex, null) is null)
            {
                stop.Cancel();
            }
        }
        finally
        {
            try
            {
                await backend.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref failure, ex, null) is null)
                {
                    stop.Cancel();
                }
            }
        }
    }

    private sealed record SegmentWork(OfflineReconstructionWorkItem[] Items);
}
