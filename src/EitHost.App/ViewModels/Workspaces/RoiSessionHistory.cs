using System.Buffers;
using System.IO;
using EitHost.Core.Analysis;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace EitHost.App.ViewModels.Workspaces;

/// <summary>
/// The preview is bounded. Export retains older immutable points in one temporary
/// file per series. The producer never waits for compression, disk or a CSV reader.
/// Append, Capture and owner disposal are serialized by RealtimePreviewStateStore.Gate.
/// </summary>
internal sealed class RoiSessionHistory<T>(Action<string> report) : IDisposable where T : class
{
    internal const int PageSize = 256;
    private const int MaxPendingPages = 8;
    private static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    private readonly List<Task<Page>> pages = [];
    private readonly List<T> tail = new(PageSize);
    private SafeFileHandle? file;
    private Exception? failure;
    private int leases = 1;
    private int queued;
    private bool disposed;

    private readonly record struct Page(long Start, int Length, int GridWidth);

    internal void Append(T item)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref failure) is not null) return;
        tail.Add(item);
        if (tail.Count < PageSize) return;
        if (Volatile.Read(ref queued) >= MaxPendingPages)
        {
            Fail(new IOException("临时磁盘长时间未完成写入。"));
            return;
        }

        var items = tail.ToArray();
        tail.Clear();
        var prior = pages.LastOrDefault();
        Interlocked.Increment(ref queued);
        pages.Add(Task.Run(async () =>
        {
            try
            {
                var previous = prior is null ? default : await prior.ConfigureAwait(false);
                if (prior is not null && previous.Length == 0) return default;
                var offset = previous.Start + previous.Length;
                using var memory = new MemoryStream();
                var width = 0;
                using (var compressor = new BrotliStream(memory, CompressionLevel.Fastest, leaveOpen: true))
                using (var buffer = new BufferedStream(compressor, 32 * 1024))
                {
                    if (items is FixedRoiTemporalSample[] grid)
                        width = FixedRoiHistoryPage.Write(buffer, grid);
                    if (width == 0) JsonSerializer.Serialize(buffer, items, Json);
                }

                file ??= File.OpenHandle(Path.Combine(Path.GetTempPath(), $"EitHost.Roi.{Guid.NewGuid():N}.tmp"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, FileOptions.DeleteOnClose);
                var length = checked((int)memory.Length);
                RandomAccess.Write(file, memory.GetBuffer().AsSpan(0, length), offset);
                return new Page(offset, length, width);
            }
            catch (Exception error)
            {
                Fail(error);
                return default;
            }
            finally { Interlocked.Decrement(ref queued); }
        }));
    }

    private static T[] ReadPage(SafeFileHandle handle, Page page)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(page.Length);
        try
        {
            var remaining = bytes.AsSpan(0, page.Length);
            while (!remaining.IsEmpty)
            {
                var count = RandomAccess.Read(handle, remaining, page.Start + page.Length - remaining.Length);
                if (count == 0) throw new EndOfStreamException("ROI 临时记录不完整。");
                remaining = remaining[count..];
            }
            using var memory = new MemoryStream(bytes, 0, page.Length, writable: false);
            using var decompressor = new BrotliStream(memory, CompressionMode.Decompress);
            if (page.GridWidth > 0)
            {
                using var buffer = new BufferedStream(decompressor, 32 * 1024);
                return (T[])(object)FixedRoiHistoryPage.Read(buffer, PageSize, page.GridWidth);
            }
            var items = JsonSerializer.Deserialize<T[]>(decompressor, Json);
            if (items?.Length != PageSize) throw new InvalidDataException("ROI 临时记录帧数不符。");
            return items;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    private void Fail(Exception error)
    {
        if (Interlocked.CompareExchange(ref failure, error, null) is not null) return;
        try { report($"ROI 历史暂存失败，无法导出完整曲线。采集继续。{error.Message}"); }
        catch (Exception) { /* A detached UI must not interrupt acquisition. */ }
    }

    internal RoiHistorySnapshot<T> Capture(IEnumerable<T>? recent = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var pending = pages.ToArray();
        var buffered = recent is null ? tail.ToArray() : tail.Concat(recent).ToArray();
        var priorFailure = Volatile.Read(ref failure);
        Interlocked.Increment(ref leases);
        return new RoiHistorySnapshot<T>(Read, Release, checked(pending.Length * PageSize + buffered.Length));

        IEnumerable<T> Read()
        {
            if (priorFailure is not null) throw new IOException("ROI 历史暂存未完成，已取消导出。", priorFailure);
            foreach (var completed in pending)
            {
                var page = completed.GetAwaiter().GetResult();
                if (page.Length <= 0 || file is null)
                    throw new IOException("ROI 历史暂存未完成，已取消导出。", Volatile.Read(ref failure));
                foreach (var item in ReadPage(file, page)) yield return item;
            }
            foreach (var item in buffered) yield return item;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (pages.LastOrDefault() is { IsCompleted: false } last)
            _ = last.ContinueWith(_ => Release(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
        else Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref leases) == 0) file?.Dispose();
    }
}

internal sealed class RoiHistorySnapshot<T>(Func<IEnumerable<T>> read, Action release, int count) : IDisposable
{
    private int disposed;
    internal int Count { get; } = count;
    internal IEnumerable<T> Read()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        return read();
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) release();
    }
}
