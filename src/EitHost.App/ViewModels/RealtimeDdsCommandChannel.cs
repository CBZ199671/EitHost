using System.IO;
using EitHost.Core.Hardware.Dds;

namespace EitHost.App.ViewModels;

// The realtime loop owns the port; manual excitation switches borrow that same client.
internal sealed class RealtimeDdsCommandChannel(DdsProtocolClient client)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private int closing;

    internal static async Task ConfirmStopAsync(string label, string port, Func<Task> stop,
        Action<string> diagnostic, CancellationToken cancellationToken = default)
    {
        try { await stop().ConfigureAwait(false); }
        catch (Exception first) when (first is TimeoutException or IOException and not DdsProtocolException &&
                                      !cancellationToken.IsCancellationRequested)
        {
            diagnostic($"{label} {port} 停止激励未收到确认，重试一次。{first.Message}");
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            try { await stop().ConfigureAwait(false); }
            catch (Exception second)
            {
                throw new AggregateException($"{label} {port} 关闭输出确认失败。", first, second);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException($"{label} {port} 关闭输出确认失败。{error.Message}", error);
        }
    }

    internal async Task<T> RunAsync<T>(Func<DdsProtocolClient, Task<T>> command, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref closing) != 0)
                throw new InvalidOperationException("实时采集正在停止，不能再切换激励。");
            return await command(client).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal async Task CloseAsync(Func<DdsProtocolClient, Task> stop, Action release)
    {
        if (Interlocked.Exchange(ref closing, 1) != 0) return;
        await gate.WaitAsync().ConfigureAwait(false);
        try { await stop(client).ConfigureAwait(false); }
        finally
        {
            try { release(); }
            finally { gate.Release(); }
        }
    }
}
